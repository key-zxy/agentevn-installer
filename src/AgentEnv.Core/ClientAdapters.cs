using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentEnv;

internal enum McpShape { None, JsonStdio, OpenCodeJson, CodexToml, JsonHttp, OpenCodeV2Json }
internal sealed record ClientAdapter(string Id, string Label, string Skills, string Mcp, McpShape Shape, string Rules,
    string? AlternateMcpPath, bool BuiltIn, string? Logo, IMcpClientCodec? Codec, bool Preferred, int Order,
    string[]? LegacySkills = null)
{
    internal string[] LegacySkillRoots => LegacySkills ?? Array.Empty<string>();
    internal string Key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join("\n", Skills, Mcp, Shape.ToString(), Rules, AlternateMcpPath ?? ""))));

}

/// <summary>Local declarative clients only. The package source and the set of project paths that
/// the deployer may manage must never be controlled by the same SMB download.</summary>
internal static class ClientAdapters
{
    private const int MaxManifestBytes = 24 * 1024;
    private const int MaxCustom = 48;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private sealed record Descriptor(int Schema, string Id, string Label, string SkillsDir,
                string? McpPath, string? McpFormat, string? RulesPath, string? AlternateMcpPath,
        string? Codec, int? Order, bool? Preferred, string[]? LegacySkillsDirs = null);
    private static readonly Lazy<IReadOnlyDictionary<string, ClientAdapter>> BuiltInEntries = new(() =>
    {
        const string prefix = "AgentEnv.Clients.";
        var assembly = typeof(ClientAdapters).Assembly;
        var list = new List<ClientAdapter>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith("adapter.json", StringComparison.Ordinal)))
        {
            var relative = resource[prefix.Length..].Replace('\\', '/');
            var segments = relative.Split('/');
            if (segments.Length != 2 || segments[1] != "adapter.json")
                throw new InvalidDataException("内置适配必须位于 clients/<id>/adapter.json。");
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var descriptor = JsonSerializer.Deserialize<Descriptor>(stream, Json)
                ?? throw new InvalidDataException($"无法读取内置模块清单：{segments[0]}");
            if (segments[0] != descriptor.Id) throw new InvalidDataException("内置模块 ID 必须和目录名一致。");
            list.Add(Make(descriptor, true, resource[..^"adapter.json".Length] + "icon.png"));
        }
        if (list.Count(a => a.Preferred) > 1) throw new InvalidDataException("内置模块最多指定一个默认客户端。");
        var result = new Dictionary<string, ClientAdapter>(StringComparer.Ordinal);
        foreach (var adapter in list.OrderBy(a => a.Order).ThenBy(a => a.Id, StringComparer.Ordinal))
            AddAdapter(result, adapter);
        return result;
    });
    internal static IReadOnlyDictionary<string, ClientAdapter> BuiltIns => BuiltInEntries.Value;

    internal static IReadOnlyDictionary<string, ClientAdapter> Load(string root)
    {
        var paths = new[] { "agentenv/agent-adapters", "agent-adapters" }
            .Select(p => PortableEngine.Safe(root, p)).Where(Directory.Exists).ToArray();
        if (paths.Length == 0) return BuiltIns;
        if (paths.Length > 1) throw new InvalidDataException("发现两套本地 Agent 清单，请只保留一处 agent-adapters。");
        var adapters = new Dictionary<string, ClientAdapter>(BuiltIns, StringComparer.Ordinal);
        var directories = Directory.EnumerateDirectories(paths[0]).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        if (directories.Length > MaxCustom) throw new InvalidDataException("本地 Agent 清单目录超过 48 个。");
        foreach (var folder in directories)
        {
            var rel = Path.GetRelativePath(root, folder).Replace('\\','/');
            var manifest = PortableEngine.Safe(root, rel + "/adapter.json");
            if (!File.Exists(manifest)) continue;
            var folderId = Path.GetFileName(folder);
            try
            {
                using var stream = File.OpenRead(manifest);
                if (stream.Length > MaxManifestBytes) throw new InvalidDataException("adapter.json 过大。");
                var d = JsonSerializer.Deserialize<Descriptor>(stream, Json) ?? throw new InvalidDataException("清单没有 JSON 对象。");
                if (folderId != d.Id) throw new InvalidDataException("目录名与 id 必须一致。");
                var logo = PortableEngine.Safe(root, rel + "/icon.png");
                var adapter = Make(d, false, File.Exists(logo) ? logo : null);
                AddAdapter(adapters, adapter);
            }
            catch (JsonException) { throw new InvalidDataException($"本地 Agent 清单 {folderId}/adapter.json 格式或字段不正确。"); }
            catch (InvalidDataException ex) { throw new InvalidDataException($"本地 Agent 清单 {folderId}：{ex.Message}"); }
        }
        return adapters;
    }

    private static void AddAdapter(Dictionary<string, ClientAdapter> adapters, ClientAdapter adapter)
    {
        if (adapters.ContainsKey(adapter.Id)) throw new InvalidDataException("不能覆盖已有客户端 ID。");
        foreach (var existing in adapters.Values)
            foreach (var path in new[] { adapter.Mcp, adapter.Rules, adapter.AlternateMcpPath ?? "" }.Where(p => p.Length > 0))
                if (new[] { existing.Mcp, existing.Rules, existing.AlternateMcpPath ?? "" }.Contains(path, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException($"目标路径已被 {existing.Id} 使用：{path}");
        adapters.Add(adapter.Id, adapter);
    }

    private static ClientAdapter Make(Descriptor d, bool builtIn, string? logo)
    {
        if (d.Schema != 1 || !Regex.IsMatch(d.Id ?? "", @"^[a-z0-9][a-z0-9_-]{0,47}$") ||
            string.IsNullOrWhiteSpace(d.Label) || d.Label.Length > 45 || d.Label.Any(char.IsControl))
            throw new InvalidDataException("schema、id 或显示名称不合法。");
        var shape = d.McpFormat switch
        {
            null => McpShape.None, "json-stdio" => McpShape.JsonStdio, "open-code-json" => McpShape.OpenCodeJson,
            "codex-toml" => McpShape.CodexToml, "json-http" => McpShape.JsonHttp, "open-code-v2-json" => McpShape.OpenCodeV2Json, _ => throw new InvalidDataException("不支持此 MCP 格式。")
        };
        if ((shape == McpShape.None) != string.IsNullOrEmpty(d.McpPath))
            throw new InvalidDataException("mcpPath 和 mcpFormat 必须同时填写或同时省略。");

        if (!builtIn)
        {
            if (d.Codec != null || d.Order != null || d.Preferred != null || d.LegacySkillsDirs != null)
                throw new InvalidDataException("外部清单只能使用框架内置的声明式格式，不能加载或指定编译期模块。");
            const string Prefix = @"\.[a-z0-9][a-z0-9_-]{0,47}";
            static bool InNamespace(string path, string tail) =>
                Regex.IsMatch(path, "^" + Prefix + "/" + tail + "$", RegexOptions.CultureInvariant) &&
                path.Split('/')[0] is not (".git" or ".svn" or ".github" or ".deployment-state");
            if (!InNamespace(d.SkillsDir ?? "", "skills") ||
                (d.McpPath != null && !InNamespace(d.McpPath, shape == McpShape.CodexToml ? "config[.]toml" : "mcp[.]json")) ||
                (d.RulesPath != null && !InNamespace(d.RulesPath, @"(?:AGENTS|CLAUDE|GEMINI|RULES)[.]md")) ||
                (d.AlternateMcpPath != null && (shape == McpShape.CodexToml || shape == McpShape.None ||
                    !InNamespace(d.AlternateMcpPath, "mcp[.]jsonc") || d.AlternateMcpPath != d.McpPath + "c")))
                throw new InvalidDataException("路径必须是允许的项目级 Agent 配置位置，不能指向项目外或业务目录。");
        }
        var legacySkills = (d.LegacySkillsDirs ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var legacy in legacySkills)
        {
            if (legacy.Equals(d.SkillsDir, StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(legacy, @"^\.[a-z0-9][a-z0-9_-]{0,47}/skills$", RegexOptions.CultureInvariant))
                throw new InvalidDataException($"内置模块历史技能目录无效：{legacy}");
        }
        return new(d.Id!, d.Label, d.SkillsDir!, d.McpPath ?? "", shape, d.RulesPath ?? "",
                        d.AlternateMcpPath, builtIn, logo, McpCodecs.Resolve(shape, d.Codec),
            d.Preferred ?? false, d.Order ?? int.MaxValue, legacySkills);
    }
}