using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace AgentEnv;

internal sealed record CapabilityDependency(string Name, string? Version, string Action, string? Detail, ProbeDeclaration? Probe = null)
{
    public string Identity => Version is null ? Name : $"{Name} {Version}";
    public string BadgeLabel => Action switch
    {
        "install-if-missing" => "缺少时安装",
        "install" => "初始化时安装",
        "manual" => "手动准备",
        _ => "仅列要求"
    };

    internal string Display => (Action switch
    {
        "install-if-missing" => "确认初始化后，缺少时安装",
        "install" => "确认初始化后安装",
        "manual" => "使用前手动准备",
        _ => "仅要求，不自动安装"
    }) + " · " + Name + (Version is null ? "" : " " + Version) + (Detail is null ? "" : "（" + Detail + "）");

    internal static CapabilityDependency[] Read(JsonObject manifest, string id, bool hasSetup = false, bool allowProbe = false)
    {
        if (!manifest.ContainsKey("dependencies")) return [];
        if (manifest["dependencies"] is not JsonArray list || list.Count > 20)
            throw new InvalidDataException($"{id} 的 dependencies 必须是最多 20 项的数组。");
        return list.Select(node =>
        {
            if (node is not JsonObject entry || entry.Any(x => x.Key is not ("name" or "version" or "action" or "detail" or "probe")))
                throw new InvalidDataException($"{id} 的依赖包含未知字段。");
            var name = Field(entry, "name", id, 100) ?? throw new InvalidDataException($"{id} 的依赖缺少 name。");
            var action = Field(entry, "action", id, 32);
            if (action is not ("install-if-missing" or "install" or "manual" or "require"))
                throw new InvalidDataException($"{id} 的依赖 action 无效。");
            if (!hasSetup && (action is "install-if-missing" or "install"))
                throw new InvalidDataException($"{id} 的依赖标为安装，但没有可执行的工具初始化。");
            ProbeDeclaration? probe = null;
            if (entry.ContainsKey("probe"))
            {
                if (!allowProbe) throw new InvalidDataException($"{id} 的自定义探针只能声明在 tool.json。");
                probe = ProbeDeclaration.Read(entry["probe"], id);
            }
            return new CapabilityDependency(name, Field(entry, "version", id, 80), action, Field(entry, "detail", id, 240), probe);
        }).ToArray();
    }

    internal static string? Field(JsonObject obj, string key, string id, int max)
    {
        if (!obj.ContainsKey(key)) return null;
        if (obj[key] is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s) ||
            s.Length > max || s.Any(char.IsControl))
            throw new InvalidDataException($"{id} 的 {key} 必须是非空的短文本。");
        return s.Trim();
    }
}
