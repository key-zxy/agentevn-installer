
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
    internal static string? FindRoot(string origin)
    {
        for (DirectoryInfo? dir = new(origin); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName,"env-common","env.json")))
                return string.Equals(dir.Name,"agentenv",StringComparison.OrdinalIgnoreCase) && dir.Parent != null
                    ? dir.Parent.FullName : dir.FullName;
            if (File.Exists(Path.Combine(dir.FullName,"agentenv","env-common","env.json")))
                return dir.FullName;
            // Do not accidentally install into an enclosing checkout when the nearer one has no bundle.
            if (Directory.Exists(Path.Combine(dir.FullName,"agentenv")) ||
                Directory.Exists(Path.Combine(dir.FullName,".svn")) ||
                Directory.Exists(Path.Combine(dir.FullName,".git")) ||
                File.Exists(Path.Combine(dir.FullName,".git"))) break;
        }
        return null;
    }

    private static string EnvPath(string root, string name)
    {
        var beside = File.Exists(Safe(root,"env-common/env.json"));
        var nested = File.Exists(Safe(root,"agentenv/env-common/env.json"));
        if (beside && nested) throw new InvalidDataException("同一目录下同时发现两份环境包，请只保留一套来源。");
        if (!beside && !nested) throw new InvalidDataException("找不到 env-common/env.json。");
        return Safe(root,nested ? $"agentenv/{name}" : name);
    }

    internal static string? FindInstallerLogo(string root)
    {
        var logo = EnvPath(root,"env-common/installer-logo.png");
        return File.Exists(logo) ? logo : null;
    }

    internal static IReadOnlyDictionary<string,string> ReadInstallerCopy(string root)
    {
        var file = EnvPath(root,"env-common/installer.json");
        var labels = new Dictionary<string,string>(StringComparer.Ordinal);
        if (!File.Exists(file)) return labels;
        var document = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ??
            throw new InvalidDataException("env-common/installer.json 必须是 JSON 对象。");
        foreach (var item in document)
        {
            if (item.Value is not JsonValue value || !value.TryGetValue<string>(out var text) ||
                string.IsNullOrWhiteSpace(text) || text.Length > 320)
                throw new InvalidDataException($"安装器文案字段 {item.Key} 必须是 1–320 字符的文本。");
            labels.Add(item.Key,text);
        }
        return labels;
    }

    internal static RoleDefinition[] Discover(string root)
    {
        var roles = Directory.EnumerateDirectories(Path.GetDirectoryName(EnvPath(root,"env-common"))!, "env-*")
            .Where(d => !string.Equals(Path.GetFileName(d), "env-common", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(Path.Combine(d, "env.json")))
            .Select(d => ReadRole(root, Path.GetFileName(d)))
            .OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
        if (roles.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            throw new InvalidDataException($"岗位 ID 重复：{duplicate.Key}。");
        return roles;
    }

    private static void ValidId(string id)
    {
        if (!Regex.IsMatch(id, @"^[a-z0-9][a-z0-9_-]{0,63}$"))
            throw new InvalidDataException($"无效标识：{id}");
    }

    private static RoleDefinition ReadRole(string root, string folder)
    {
        if (!folder.StartsWith("env-", StringComparison.Ordinal)) throw new InvalidDataException("岗位目录必须以 env- 开头。");
        var folderId = folder[4..];
        ValidId(folderId);
        var dir = EnvPath(root,folder);
        var data = JsonNode.Parse(File.ReadAllText(EnvPath(root,$"{folder}/env.json")))?.AsObject()
            ?? throw new InvalidDataException($"{folder}/env.json 不是有效对象。");
        var id = (string?)data["id"] ?? "";
        ValidId(id);
        // The directory label may change. Keep the manifest id as the deployment-state key.
        if ((int?)data["schema"] != 1 || (id == "common") != (folderId == "common") ||
            string.IsNullOrWhiteSpace((string?)data["label"]))
            throw new InvalidDataException($"{folder}/env.json 的 schema/id/label 无效。");
        var version = (string?)data["version"];
        if (version == null || !Regex.IsMatch(version, @"^[0-9]+\.[0-9]+\.[0-9]+$") || !System.Version.TryParse(version,out _))
            throw new InvalidDataException($"{folder}/env.json 的 version 必须是三段数字。");
        return new(id, (string)data["label"]!, dir, version);
    }

    private static RoleDefinition[] Layers(string root, string role)
    {
        ValidId(role);
        if (role == "common") throw new InvalidDataException("公共层不是岗位。");
        var selected = Discover(root).SingleOrDefault(candidate => candidate.Id == role)
            ?? throw new InvalidDataException($"找不到岗位：{role}。");
        return new[] { ReadRole(root, "env-common"), selected };
    }

    private static Dictionary<string, string> Units(string root, string role, string directory, string marker)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in Layers(root, role))
        {
            var path = Safe(root, Rel(root, Path.Combine(layer.Directory, directory)));
            if (!Directory.Exists(path)) continue;
            foreach (var child in Directory.EnumerateDirectories(path))
            {
                var id = Path.GetFileName(child);
                if (!File.Exists(Safe(root, Rel(root, Path.Combine(child, marker))))) continue;
                ValidId(id);
                if (!result.TryAdd(id, Safe(root, Rel(root, child))))
                    throw new InvalidDataException($"{directory} 里有重复的名称：{id}");
            }
        }
        return result;
    }

    // Specs use their path relative to the specs root as the capability identity.
    private static IEnumerable<(string Id, string Directory)> SpecDirectories(string root, string start, bool validate, string prefix = "", int depth = 0)
    {
        if (depth >= 32) throw new InvalidDataException("Spec nesting exceeds 32 levels.");
        foreach (var candidate in Directory.EnumerateDirectories(start))
        {
            var name = Path.GetFileName(candidate);
            if (name is ".git" or ".svn" or "__pycache__" ||
                (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) continue;
            var child = Safe(root, Rel(root, candidate));
            var id = prefix.Length == 0 ? name : $"{prefix}/{name}";
            var marker = Path.Combine(child, "spec.md");
            if (File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0)
            {
                _ = Safe(root, Rel(root, marker));
                if (validate)
                    foreach (var part in id.Split('/')) ValidId(part);
                yield return (id, child);
            }
            else
                foreach (var nested in SpecDirectories(root, child, validate, id, depth + 1)) yield return nested;
        }
    }

    private static Dictionary<string, string> SpecUnits(string root, string role)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in Layers(root, role))
        {
            var path = Safe(root, Rel(root, Path.Combine(layer.Directory, "specs")));
            if (!Directory.Exists(path)) continue;
            foreach (var (id, directory) in SpecDirectories(root, path, true))
                if (!result.TryAdd(id, directory))
                    throw new InvalidDataException($"Duplicate Spec capability path: {id}");
        }
        foreach (var id in result.Keys)
            for (var slash = id.IndexOf('/'); slash >= 0; slash = id.IndexOf('/', slash + 1))
                if (result.ContainsKey(id[..slash]))
                    throw new InvalidDataException($"Spec capability cannot also contain another capability: {id}");
        return result;
    }


    internal static Dictionary<string, string> Optional(string root, string role) => Units(root, role, "optional-skills", "SKILL.md");

    internal static Dictionary<string, string> OptionalToolUnits(string root, string role) =>
        Units(root, role, "optional-tools", "tool.json");

    internal static Dictionary<string, string> OptionalMcpUnits(string root, string role) =>
        Units(root, role, "optional-mcp", "mcp.json");

    internal static OptionalCapability[] OptionalCapabilities(string root, string role)
    {
        var tools = OptionalToolUnits(root, role);
        var mcp = OptionalMcpUnits(root, role);
        var skills = Optional(root, role);
        CheckDistinct(RequiredToolUnits(root, role), tools, "Tool");
        CheckDistinct(Units(root, role, "mcp", "mcp.json"), mcp, "MCP");
        CheckDistinct(Units(root, role, "skills", "SKILL.md"), skills, "Skill");
        return skills.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new OptionalCapability(kv.Key, DescribeSkill(root, kv.Key, kv.Value)))
            .Concat(tools.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new OptionalCapability(kv.Key, DescribeTool(root, kv.Key, kv.Value))))
            .Concat(mcp.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new OptionalCapability(kv.Key, DescribeMcp(kv.Key, ParseServer(root, kv.Key, kv.Value, null)))))
            .ToArray();
    }

    private static void CheckDistinct(IDictionary<string, string> required, IDictionary<string, string> optional, string type)
    {
        var duplicate = required.Keys.FirstOrDefault(optional.ContainsKey);
        if (duplicate != null) throw new InvalidDataException($"{type} 的必装与可选项重名：{duplicate}。");
    }

    private static Dictionary<string, string> RequiredToolUnits(string root, string role) =>
        Units(root, role, "tools", "tool.json");

    private static Capability DescribeMcp(string id, McpServer server) =>
        new(CapabilityKind.Mcp, string.IsNullOrWhiteSpace(server.Title) ? "MCP 工具服务" : server.Title,
            server.Description ?? "仅注册到所选客户端，部署时不启动或连接服务。", id,
            server.Transport == McpTransport.Stdio ? "本地 · stdio" : "在线 · HTTP", server.Dependencies);

    internal static Capability DescribeSkill(string root, string id, string directory)
    {
        var text = File.ReadAllText(Path.Combine(directory, "SKILL.md"));
        var body = Regex.Match(text, @"(?s)\A---\s*\r?\n(?<body>.*?)\r?\n---").Groups["body"].Value;
        var desc = Regex.Match(body, @"(?m)^description:[ \t]*(?<d>.+)$").Groups["d"].Value.Trim().Trim('"', '\'');
        var title = Regex.Match(text, @"(?m)^#\s+(?<t>.+)$").Groups["t"].Value.Trim();
        var originalName = Regex.Match(body, @"(?m)^name:[ \t]*(?<n>[^\r\n]+)$").Groups["n"].Value.Trim().Trim('"', '\'');
        var metadataPath = Safe(root, Rel(root, Path.Combine(directory, "skill.json")));
        var dependencies = File.Exists(metadataPath)
            ? CapabilityDependency.Read(JsonNode.Parse(File.ReadAllText(metadataPath)) as JsonObject
                ?? throw new InvalidDataException($"{id} 的 skill.json 必须是对象。"), id) : null;
        return new(CapabilityKind.Skill, title.Length == 0 ? (originalName.Length == 0 ? id : originalName) : title,
            desc.Length == 0 ? "查看 SKILL.md 了解能力与边界。" : desc, originalName.Length == 0 ? id : originalName, Dependencies: dependencies);
    }

    internal static (Capability[] Common, Capability[] Domain) Capabilities(string root, string role)
    {
        var layers = Layers(root, role);
        bool InCommon(string dir) => dir.StartsWith(layers[0].Directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var common = new List<Capability>();
        var domain = new List<Capability>();
        var specs = SpecUnits(root, role);
        var sharedSpecs = specs.Count(x => InCommon(x.Value));
        var roleSpecs = specs.Count - sharedSpecs;
        if (sharedSpecs > 0) common.Add(new(CapabilityKind.Spec, "团队公共规范", $"包含 {sharedSpecs} 项各岗位共用的项目规范。"));
        if (roleSpecs > 0) domain.Add(new(CapabilityKind.Spec, "岗位专属规范", $"包含 {roleSpecs} 项所选岗位的工作规范。"));
        foreach (var kv in Units(root, role, "skills", "SKILL.md").OrderBy(x => x.Key, StringComparer.Ordinal))
            (InCommon(kv.Value) ? common : domain).Add(DescribeSkill(root, kv.Key, kv.Value));
        var servers = Units(root, role, "mcp", "mcp.json");
        foreach (var kv in ServerSpecs(root, role).OrderBy(x => x.Key, StringComparer.Ordinal))
            (InCommon(servers[kv.Key]) ? common : domain).Add(DescribeMcp(kv.Key, kv.Value));
        foreach (var kv in RequiredToolUnits(root, role).OrderBy(x => x.Key, StringComparer.Ordinal))
            (InCommon(kv.Value) ? common : domain).Add(DescribeTool(root, kv.Key, kv.Value));
        return (common.ToArray(), domain.ToArray());
    }

    private static Capability DescribeTool(string root, string id, string directory)
    {
        var prefix = Rel(root, directory) + "/";
        var info = JsonNode.Parse(File.ReadAllText(Safe(root, prefix + "tool.json")))?.AsObject()
            ?? throw new InvalidDataException($"工具说明无效：{prefix}tool.json");
        var title = info["title"]?.ToString();
        var description = info["description"]?.ToString() ?? "项目工具，使用前请查看目录内的说明。";
        var entry = info["entry"]?.ToString();
        var badge = string.IsNullOrWhiteSpace(entry) ? "查看说明" :
            File.Exists(Safe(root, prefix + entry)) ? "项目自带" : "入口未找到";
        var setup = info["setup"] as JsonObject;
        var hasSetup = setup?["kind"]?.ToString() is "powershell" or "python" or "npm";
        return new(CapabilityKind.Tool, string.IsNullOrWhiteSpace(title) ? id : title, description, id, badge,
            CapabilityDependency.Read(info, id, hasSetup, allowProbe: true),
            hasSetup ? CapabilityDependency.Field(setup!, "description", id, 480) : null);
    }

    private static string PromptPath(string root, RoleDefinition layer, string name) =>
        Rel(root, Path.Combine(layer.Directory, "prompt", name));

    private static byte[]? ConfigTemplate(string root, RoleDefinition[] layers) =>
        Read(root, PromptPath(root, layers[0], "config.yaml")) ??
        Read(root, PromptPath(root, layers[1], "config.yaml"));

    internal static string VersionOf(string root, string role) => Layers(root, role)[1].Version;
    internal static string CommonVersionOf(string root, string role) => Layers(root, role)[0].Version;

    internal static bool IsInstalled(DeploymentPlan plan, string id) =>
        plan.Tools.Any(t => plan.Clients.TryGetValue(t, out var a) &&
           File.Exists(Safe(plan.Root, $"{a.Skills}/{id}/SKILL.md")));

    private static Dictionary<string, McpServer> ServerSpecs(string root, string role, string? destination = null, IReadOnlyCollection<string>? selectedOptional = null)
    {
        var units = Units(root, role, "mcp", "mcp.json");
        var optional = OptionalMcpUnits(root, role);
        CheckDistinct(units, optional, "MCP");
        foreach (var id in (selectedOptional ?? Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!optional.TryGetValue(id, out var directory))
                throw new InvalidDataException($"找不到可选 MCP：{id}。");
            units.Add(id, directory);
        }
        return units.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => ParseServer(root, kv.Key, kv.Value, destination), StringComparer.OrdinalIgnoreCase);
    }

    private static McpServer ParseServer(string root, string id, string dir, string? destination)
    {
            var obj = JsonNode.Parse(File.ReadAllText(Safe(root, Rel(root, Path.Combine(dir, "mcp.json")))))?.AsObject()
                ?? throw new InvalidDataException($"MCP 描述文件错误：{id}");
            var capability = destination == null ? dir : Safe(destination, $"agentenv/.deployment-state/remote-mcp/{id}");
            string Expand(string value) => value.Replace("${projectRoot}", destination ?? root, StringComparison.Ordinal)
                .Replace("${capabilityRoot}", capability, StringComparison.Ordinal);
            return McpServer.Parse(id, obj, Expand);
    }
}
