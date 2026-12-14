using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AgentEnv;

internal sealed record ToolSetupPlan(string Id, string Label, string Script, string[] Arguments,
    string[] Writes, string SetupId, string? FollowUp, string? Description = null);
internal sealed record ToolSetupResult(string Id, bool Ok, string Message, string? FollowUp);

internal static partial class PortableEngine
{
    private static ToolSetupPlan[] DescribeToolSetups(Dictionary<string, byte[]> generated, IEnumerable<string> tools)
    {
        var items = new List<ToolSetupPlan>();
        foreach (var id in tools.Order(StringComparer.Ordinal))
        {
            var prefix = $"agentenv/tools/{id}/";
            var files = generated.Where(x => x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(x => x.Key, x => Digest(x.Value), StringComparer.OrdinalIgnoreCase);
            var item = ParseSetup(id, generated[prefix + "tool.json"], files);
            if (item != null) items.Add(item);
        }
        return items.ToArray();
    }

    private static ToolSetupPlan? ParseSetup(string id, byte[] metadata, IDictionary<string, string> files)
    {
        if (!RegexToolId(id)) throw new InvalidDataException("无效的 Tool ID。");
        if (JsonNode.Parse(Text(metadata)) is not JsonObject tool) throw new InvalidDataException($"无效的 Tool 清单：{id}。");
        if (!tool.ContainsKey("setup"))
        {
            _ = CapabilityDependency.Read(tool, id, allowProbe: true);
            return null;
        }
        if (tool["setup"] is not JsonObject setup ||
            setup.Any(k => k.Key is not ("kind" or "script" or "arguments" or "writes" or "label" or "followUp" or "description")) ||
            (string?)setup["kind"] != "powershell")
            throw new InvalidDataException($"Tool {id} 的 setup 需要明确声明 powershell 类型。");
        _ = CapabilityDependency.Read(tool, id, hasSetup: true, allowProbe: true);
        var path = (string?)setup["script"] ?? "";
        bool Relative(string value) => value.Length is > 0 and < 260 &&
            value.Split('/').All(s => s.Length > 0 && s is not ("." or "..") &&
                s.All(c => !char.IsControl(c) && c is not ('\\' or ':' or '*' or '?' or '<' or '>' or '|' or '"')) &&
                !s.EndsWith('.') && !s.EndsWith(' '));
        var script = $"agentenv/tools/{id}/{path}";
        if (!Relative(path) || !path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || !files.ContainsKey(script))
            throw new InvalidDataException($"Tool {id} 的初始化脚本必须是随包部署的 .ps1 文件。");
        string[] Values(string key) => setup[key] is JsonArray array && array.Count <= 20
            ? array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length <= 300 && !s.Any(char.IsControl)
                ? s : throw new InvalidDataException($"Tool {id} 的 {key} 参数无效。")).ToArray()
            : throw new InvalidDataException($"Tool {id} 必须声明 {key} 数组。");
        var args = Values("arguments");
        var writes = Values("writes");
        if (writes.Length == 0 || writes.Any(s => !Relative(s)))
            throw new InvalidDataException($"Tool {id} 必须声明预计写入的项目相对路径。");
        var digest = Digest(JsonSerializer.SerializeToUtf8Bytes(files.OrderBy(x => x.Key, StringComparer.Ordinal), Json));
        return new(id, (string?)setup["label"] ?? id, script, args, writes, digest, (string?)setup["followUp"], CapabilityDependency.Field(setup, "description", id, 480));
    }

    private static bool RegexToolId(string id) => System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-z0-9][a-z0-9_-]{0,63}$");

    internal static ToolSetupPlan GetToolSetup(string root, string id)
    {
        if (!RegexToolId(id)) throw new InvalidDataException("无效的 Tool ID。");
        var state = GetState(root);
        var prefix = $"agentenv/tools/{id}/";
        if (state.SetupTools == null || !state.SetupTools.TryGetValue(id, out var approved))
            throw new InvalidDataException("没有本地环境已部署的初始化记录。请先从可信本地环境部署；外部来源不会注册脚本。");
        var files = state.Files.Where(k => k.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, hash) in files)
            if (Read(root, path) is not { } bytes || Digest(bytes) != hash)
                throw new InvalidDataException($"工具内容被保留、缺失或已变更：{path}。请检查后重新部署。");
        var declaration = Read(root, prefix + "tool.json") ?? throw new InvalidDataException("找不到工具清单。");
        var setup = ParseSetup(id, declaration, files) ?? throw new InvalidDataException("工具没有声明初始化。");
        if (setup.SetupId != approved) throw new InvalidDataException("初始化内容已变化，请重新部署。");
        foreach (var path in setup.Writes) _ = Safe(root, path);
        return setup;
    }

    internal static async Task<ToolSetupResult> RunToolSetupAsync(string root, string id, string setupId)
    {
        var lockPath = Safe(root, "agentenv/.deployment-state/apply.lock");
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var setup = GetToolSetup(root, id);
        if (!string.Equals(setupId, setup.SetupId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("初始化计划已失效，请重新查看。");
        var script = Safe(root, setup.Script);
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(executable))
            throw new InvalidDataException("此初始化动作需要 Windows PowerShell。");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", script }.Concat(setup.Arguments))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动工具初始化。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        // Run only trusted scripts, and surface bounded diagnostics without mixing them into the JSON protocol.
        var stderr = TailAsync(process.StandardError, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await stdout.ConfigureAwait(false);
            var detail = await stderr.ConfigureAwait(false);
            return process.ExitCode == 0 ? new(id, true, "初始化完成。", setup.FollowUp)
                : new(id, false, $"初始化退出码 {process.ExitCode}。{detail}", null);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            return new(id, false, "初始化超过 8 分钟。请检查网络或运行依赖后重试。", null);
        }
    }

    private static async Task<string> TailAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[512];
        var tail = new System.Text.StringBuilder();
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            tail.Append(buffer, 0, n);
            if (tail.Length > 1600) tail.Remove(0, tail.Length - 1600);
        }
        return tail.ToString().Trim();
    }
}
