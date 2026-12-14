using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentEnv;

internal enum McpTransport { Stdio, StreamableHttp }
internal sealed record McpServer(string Title, string? Description, McpTransport Transport,
    string? Command, string[] Args, string? Url, string? BearerTokenEnv, string[] RequiredEnv, string[]? ExpectedTools = null, CapabilityDependency[]? Dependencies = null)
{
    internal static McpServer Parse(string id, JsonObject obj, Func<string, string> expand)
    {
        var fields = new HashSet<string>(new[] { "title", "description", "transport", "command", "args", "url", "bearerTokenEnv", "requiredEnv", "expectedTools", "dependencies" }, StringComparer.Ordinal);
        if (obj.Any(p => !fields.Contains(p.Key)))
            throw new InvalidDataException($"{id} 的 MCP 清单含不支持的字段；不要将请求头或密码放入环境包。");
        var dependencies = CapabilityDependency.Read(obj, id);
        var title = (string?)obj["title"] ?? "";
        var description = (string?)obj["description"];
        var transport = (string?)obj["transport"] ?? "stdio";
        var required = Strings("requiredEnv");
        var expected = Strings("expectedTools");
        if (expected.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 256 || s.Any(char.IsControl)))
            throw new InvalidDataException($"{id} 包含无效的 expectedTools 名称。");
        var token = (string?)obj["bearerTokenEnv"];
        if (required.Any(s => !EnvName(s)) || (token != null && !EnvName(token)))
            throw new InvalidDataException($"{id} 的凭据引用必须是合法的环境变量名，不能填写凭据值。");
        if (transport == "stdio")
        {
            var command = (string?)obj["command"];
            if (string.IsNullOrWhiteSpace(command) || obj.ContainsKey("url") || obj.ContainsKey("bearerTokenEnv"))
                throw new InvalidDataException($"{id} 的 stdio 需要 command，不能同时设置线上 URL 或凭据。");
            return new(title, description, McpTransport.Stdio, expand(command), Strings("args").Select(expand).ToArray(), null, null, required, expected, dependencies);
        }
        if (transport != "http" && transport != "streamable-http")
            throw new InvalidDataException($"{id} 的 transport 只支持 stdio、http 或 streamable-http。");
        if (obj.ContainsKey("command") || obj.ContainsKey("args"))
            throw new InvalidDataException($"{id} 的在线 MCP 不应包含本地启动命令。");
        var url = (string?)obj["url"];
        if (url == null || url.Length > 2048 || url.IndexOfAny(new[]{ '\\', '{', '}', '?', '#' }) >= 0 ||
            url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https") ||
            string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0)
            throw new InvalidDataException($"{id} 需要无用户名、查询参数及片段的 HTTP(S) MCP 地址。");
        if (token != null && uri.Scheme != "https")
            throw new InvalidDataException($"{id} 使用 Bearer 凭据时必须使用 HTTPS。");
        return new(title, description, McpTransport.StreamableHttp, null, Array.Empty<string>(), url, token, required, expected, dependencies);

        string[] Strings(string name)
        {
            if (!obj.ContainsKey(name)) return Array.Empty<string>();
            if (obj[name] is not JsonArray array)
                throw new InvalidDataException($"{id} 的 {name} 必须是字符串数组。");
            return array.Select(v => v is JsonValue value && value.TryGetValue<string>(out var text)
                ? text : throw new InvalidDataException($"{id} 的 {name} 必须是字符串数组。")).ToArray();
        }
    }

    private static bool EnvName(string name) => Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]{0,127}$");
}