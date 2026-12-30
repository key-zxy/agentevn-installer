
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentEnv;

internal static partial class PortableEngine
{
    internal const string StatePath = "agentenv/.deployment-state/portable.json";
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private const string RuleBegin = "<!-- BEGIN AGENTENV ENVIRONMENT -->";
    private const string RuleEnd = "<!-- END AGENTENV ENVIRONMENT -->";
    private const string McpBegin = "# BEGIN AGENTENV ENVIRONMENT MCP";
    private const string McpEnd = "# END AGENTENV ENVIRONMENT MCP";
    internal static InstallState GetState(string root, IReadOnlyDictionary<string, ClientAdapter>? catalog = null)
    {
        catalog ??= ClientAdapters.Load(root);
        var file = Safe(root, StatePath);
        if (!File.Exists(file)) return new();
        var value = JsonSerializer.Deserialize<InstallState>(File.ReadAllBytes(file)) ??
            throw new InvalidDataException("无法解析本地部署记录。");
        if (value.Files == null || value.RuleFiles == null || value.Mcp == null || value.Tools == null || value.Optional == null || value.OptionalTools == null || value.OptionalMcp == null || value.RoleVersions == null ||
            value.AdapterKeys == null)
            throw new InvalidDataException("本地部署记录包含无法验证的路径；如移走了本地 Agent 清单，请先恢复原清单。");
        // Old WorkBuddy releases targeted CodeBuddy. Relinquish ownership without touching its files.
        foreach (var path in value.Files.Keys.ToArray())
        {
            if (AllowedOwnedPath(path, catalog)) continue;
            if (!path.StartsWith(".codebuddy/skills/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("本地部署记录包含无法验证的路径；如移走了本地 Agent 清单，请先恢复原清单。");
            value.Files.Remove(path);
        }
        foreach (var id in value.Tools.Union(value.AdapterKeys.Keys))
        {
            if (!catalog.TryGetValue(id, out var adapter))
                throw new InvalidDataException($"找不到已部署的 Agent 适配清单：{id}。请恢复原清单。");
            if (value.AdapterKeys.TryGetValue(id, out var key) && key != adapter.Key)
                throw new InvalidDataException($"已部署的 Agent 适配路径或格式发生变化：{id}。请先恢复原清单，再单独迁移客户端配置。");
        }
        return value;
    }

    private static bool AllowedOwnedPath(string path, IReadOnlyDictionary<string, ClientAdapter> catalog)
    {
        if (path.Equals("agentenv/config.yaml", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("agentenv/specs/index.html", StringComparison.OrdinalIgnoreCase)) return true;
        return Regex.IsMatch(path, @"^agentenv/(?:specs|tools|[.]deployment-state/remote-mcp)/[a-z0-9_-]+/.+", RegexOptions.IgnoreCase) ||
            catalog.Values.Any(a => path.StartsWith(a.Skills + "/", StringComparison.OrdinalIgnoreCase));
    }

    internal static string InstalledRoleVersion(InstallState state, string role) =>
        state.RoleVersions.TryGetValue(role,out var version) ? version : state.Role == role ? state.Version : "";

    internal static string InstalledCommonVersion(InstallState state) =>
        state.CommonVersion.Length != 0 ? state.CommonVersion : state.RoleVersions.Count == 0 ? state.Version : "";

    internal static bool IsUpgrade(string before, string after) =>
        Version.TryParse(before, out var v) && Version.TryParse(after, out var next) && next > v;

    private static string Rel(string root, string file) => Path.GetRelativePath(root, file).Replace('\\','/');

    internal static string Safe(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\\') ||
            relative.Split('/').Any(p => p.Length == 0 || p is "." or ".." || p.Contains(':') || p.EndsWith('.') || p.EndsWith(' ')))
            throw new InvalidDataException($"无效的相对路径：{relative}");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var path = parent;
        foreach (var part in relative.Split('/'))
        {
            path = Path.Combine(path, part);
            if ((File.Exists(path) || Directory.Exists(path)) &&
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"不能通过目录联接或符号链接部署：{relative}");
        }
        if (!Path.GetFullPath(path).StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("部署路径越界。");
        return path;
    }

    private static byte[]? Read(string root, string path)
    {
        var resolved = Safe(root, path);
        return File.Exists(resolved) ? File.ReadAllBytes(resolved) : null;
    }

    private static string Digest(byte[] content) => Convert.ToHexString(SHA256.HashData(content));
    private static bool Same(byte[]? a, byte[]? b) => a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);
    private static string Text(byte[]? bytes) => bytes == null ? "" : Utf8.GetString(bytes).TrimStart('\uFEFF');


}
