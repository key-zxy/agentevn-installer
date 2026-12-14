using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AgentEnv;

internal sealed record McpHealthRow(string Id, string Transport, bool Ok, int ToolCount, string Detail);
internal sealed record McpHealthReport(McpHealthRow[] Servers);

internal static partial class PortableEngine
{
    internal static async Task<McpHealthReport> CheckMcpAsync(string root, string? source, string role, string[] optional)
    {
        var servers = ServerSpecs(source ?? root, role, source != null ? root : null, optional);
        using var gate = new SemaphoreSlim(4);
        return new(await Task.WhenAll(servers.Select(async entry =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { return await McpHealth.ProbeAsync(root, entry.Key, entry.Value).ConfigureAwait(false); }
            finally { gate.Release(); }
        })).ConfigureAwait(false));
    }
}

internal static class McpHealth
{
    private const string Protocol = "2025-11-25";
    private static readonly HashSet<string> Versions = new() { Protocol, "2025-06-18", "2025-03-26", "2024-11-05" };
    private sealed class CheckFailed(string message) : Exception(message);

    internal static async Task<McpHealthRow> ProbeAsync(string root, string id, McpServer server)
    {
        string transport = server.Transport == McpTransport.Stdio ? "stdio" : "streamable-http";
        McpHealthRow Fail(string detail) => new(id, transport, false, 0, detail);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var missing = server.RequiredEnv.Concat(server.BearerTokenEnv is { } env ? [env] : Array.Empty<string>())
                .Where(e => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(e))).Distinct().ToArray();
            if (missing.Length != 0) return Fail("缺少环境变量：" + string.Join("、", missing));
            var count = server.Transport == McpTransport.Stdio
                ? await Stdio(root, server, timeout.Token).ConfigureAwait(false)
                : await Http(server, timeout.Token).ConfigureAwait(false);
            return new(id, transport, true, count, "握手与工具列表检查通过。");
        }
        catch (CheckFailed ex) { return Fail(ex.Message); }
        catch (OperationCanceledException) { return Fail("检查超时（15 秒）。"); }
        catch (System.ComponentModel.Win32Exception ex) { return Fail("无法启动本地命令，请检查运行时和 PATH。系统错误码：" + ex.NativeErrorCode); }
        catch (HttpRequestException) { return Fail("连接失败，请检查网络、HTTPS 证书或服务地址。"); }
        catch (IOException) { return Fail("连接中断，请检查启动参数、运行时依赖或服务日志。"); }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException or NotSupportedException)
        { return Fail("启动参数无效，或服务返回了不符合 MCP 协议的响应。"); }
    }

    private static async Task<int> Conversation(Func<JsonObject, int?, string?, Task<JsonObject?>> send, string[]? expected)
    {
        var first = await send(Request("initialize", 1, new JsonObject
        {
            ["protocolVersion"] = Protocol, ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "AgentEnv", ["version"] = "1" }
        }), 1, null).ConfigureAwait(false);
        var version = first?["protocolVersion"]?.GetValue<string>();
        if (version == null || !Versions.Contains(version)) throw new CheckFailed("未协商到支持的 MCP 协议版本。");
        await send(Request("notifications/initialized", null, null), null, version).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (int page = 0; page < 32; page++)
        {
            var result = await send(Request("tools/list", page + 2, cursor == null ? null :
                new JsonObject { ["cursor"] = cursor }), page + 2, version).ConfigureAwait(false);
            if (result?["tools"] is not JsonArray tools) throw new CheckFailed("服务未返回有效的工具列表。");
            foreach (var tool in tools)
            {
                if (tool?["name"]?.GetValue<string>() is not { Length: > 0 } name)
                    throw new CheckFailed("工具列表包含缺少名称的条目。");
                names.Add(name);
            }
            cursor = result["nextCursor"]?.GetValue<string>();
            if (string.IsNullOrEmpty(cursor))
            {
                var missing = (expected ?? Array.Empty<string>()).Where(name => !names.Contains(name)).ToArray();
                if (missing.Length != 0) throw new CheckFailed("缺少声明的工具：" + string.Join("、", missing));
                return names.Count;
            }
        }
        throw new CheckFailed("工具列表分页未在限制内结束。");
    }

    private static JsonObject Request(string method, int? id, JsonObject? parameters)
    {
        var value = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (id.HasValue) value["id"] = id.Value;
        if (parameters != null) value["params"] = parameters;
        return value;
    }

    private static JsonObject? ReadResult(string text, int id, out bool matched)
    {
        matched = false;
        if (text.Length > 1_000_000) throw new CheckFailed("MCP 响应超过大小限制。");
        if (JsonNode.Parse(text) is not JsonObject obj || obj["id"] is not JsonValue key ||
            !key.TryGetValue<int>(out var value) || value != id || obj.ContainsKey("method")) return null;
        matched = true;
        if (obj["jsonrpc"]?.GetValue<string>() != "2.0")
            throw new CheckFailed("响应缺少有效的 JSON-RPC 版本。");
        if (obj["error"] is JsonObject err)
        {
            var code = err["code"] is JsonValue n && n.TryGetValue<int>(out var c) ? $"（{c}）" : "";
            throw new CheckFailed($"服务返回 MCP 协议错误{code}。");
        }
        return obj["result"] as JsonObject ?? throw new CheckFailed("服务未返回有效的 MCP 响应。");
    }

    private static async Task<int> Stdio(string root, McpServer server, CancellationToken ct)
    {
        var info = new ProcessStartInfo(server.Command!)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in server.Args) info.ArgumentList.Add(arg);
        using var proc = Process.Start(info) ?? throw new CheckFailed("无法启动 MCP 进程。");
        var drain = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            return await Conversation(async (message, id, _) =>
            {
                await proc.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                if (id == null) return null;
                for (int i = 0; i < 1000; i++)
                {
                    var line = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) throw new CheckFailed("进程在返回结果前退出，请检查运行时、依赖或启动参数。");
                    if (line.Length == 0) continue;
                    var result = ReadResult(line, id.Value, out var matched);
                    if (matched) return result;
                }
                throw new CheckFailed("收到过多与本次检查无关的 MCP 消息。");
            }, server.ExpectedTools).ConfigureAwait(false);
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            try { await drain.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException) { }
        }
    }

    private static async Task<int> Http(McpServer server, CancellationToken ct)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        string? session = null;
        var token = server.BearerTokenEnv is { } variable ? Environment.GetEnvironmentVariable(variable) : null;
        return await Conversation(async (message, id, version) =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, server.Url);
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.Accept.ParseAdd("text/event-stream");
            if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (session != null) req.Headers.Add("Mcp-Session-Id", session);
            if (version != null) req.Headers.Add("MCP-Protocol-Version", version);
            req.Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                throw new CheckFailed(res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? $"认证未通过（HTTP {(int)res.StatusCode}）。" : $"服务返回 HTTP {(int)res.StatusCode}。");
            if (id == null) return null;
            if (id == 1 && res.Headers.TryGetValues("Mcp-Session-Id", out var values))
            {
                var ids = values.ToArray();
                if (ids.Length != 1 || ids[0].Length is 0 or > 1024 || ids[0].Any(c => c < 33 || c > 126))
                    throw new CheckFailed("服务返回了无效的 MCP 会话 ID。");
                session = ids[0];
            }
            var type = res.Content.Headers.ContentType?.MediaType;
            if (type == "application/json")
            {
                await res.Content.LoadIntoBufferAsync(1_000_000, ct).ConfigureAwait(false);
                var result = ReadResult(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false), id.Value, out var matched);
                return matched ? result : throw new CheckFailed("MCP 响应 ID 不匹配。");
            }
            if (type != "text/event-stream") throw new CheckFailed("服务未按 Streamable HTTP 返回 JSON 或 SSE。");
            using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
            var data = new StringBuilder();
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.Length + data.Length > 1_000_000) throw new CheckFailed("SSE 响应超过大小限制。");
                if (line.StartsWith("data:", StringComparison.Ordinal)) data.AppendLine(line[5..].TrimStart(' '));
                else if (line.Length == 0 && data.Length != 0)
                {
                    var result = ReadResult(data.ToString(), id.Value, out var matched);
                    if (matched) return result;
                    data.Clear();
                }
            }
            throw new CheckFailed("事件流在收到 MCP 响应前关闭。");
        }, server.ExpectedTools).ConfigureAwait(false);
    }
}
