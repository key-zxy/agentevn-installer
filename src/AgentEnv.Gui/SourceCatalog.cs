using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentEnv;

internal sealed record RoleCapabilities(Capability[] Common, Capability[] Domain, OptionalCapability[] Optional);

internal sealed record SourceCatalog(
    RoleDefinition[] Roles,
    string CommonVersion,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyDictionary<string, RoleCapabilities> Capabilities,
    IReadOnlySet<(string Client, string Skill)> InstalledSkills)
{
    internal static SourceCatalog Load(string source, string root, IReadOnlyDictionary<string, ClientAdapter> adapters, bool local = true)
    {
        var roles = PortableEngine.Discover(source);
        if (roles.Length == 0) throw new InvalidDataException("环境包没有带 env.json 的岗位目录。");
        var labels = PortableEngine.ReadInstallerCopy(source);
        var commonVersion = PortableEngine.CommonVersionOf(source, roles[0].Id);
        var capabilities = new Dictionary<string, RoleCapabilities>(StringComparer.Ordinal);
        var versions = new Dictionary<(string?, string?, string?, string?, string?), string?>();
        string? ReadVersion(CapabilityDependency dep)
        {
            var key = (dep.Detector, dep.InstalledVersionFile, dep.InstalledPathPointer, dep.RegistrationFile, dep.RegistrationKey);
            if (!versions.TryGetValue(key, out var version))
            {
                try { version = DependencyVersions.Read(root, dep); }
                catch (InvalidDataException) { version = null; }
                versions.Add(key, version);
            }
            return version;
        }
        Capability Assess(Capability card, bool optional = false) => AssessDependencies(card, local, optional, ReadVersion);
        foreach (var role in roles)
        {
            var (common, domain) = PortableEngine.Capabilities(source, role.Id);
            capabilities.Add(role.Id, new(common.Select(card => Assess(card)).ToArray(),
                domain.Select(card => Assess(card)).ToArray(),
                PortableEngine.OptionalCapabilities(source, role.Id)
                    .Select(option => option with { Card = Assess(option.Card, optional: true) }).ToArray()));
        }

        var installedSkills = new HashSet<(string Client, string Skill)>();
        var optionalSkills = capabilities.Values.SelectMany(role => role.Optional)
            .Where(option => option.Card.Kind == CapabilityKind.Skill).Select(option => option.Id)
            .Distinct(StringComparer.Ordinal).ToArray();
        foreach (var adapter in adapters.Values)
        foreach (var skill in optionalSkills)
            if (File.Exists(PortableEngine.Safe(root, $"{adapter.Skills}/{skill}/SKILL.md")))
                installedSkills.Add((adapter.Id, skill));
        return new(roles, commonVersion, labels, capabilities, installedSkills);
    }
    internal static Capability AssessDependencies(Capability card, bool local, bool optional,
        Func<CapabilityDependency, string?> readVersion)
    {
        if (card.Dependencies is not { Length: > 0 } declarations) return card;
        var resolved = declarations.Select(dep => dep.Detector is null ? dep :
            dep with { CurrentVersion = readVersion(dep) }).ToArray();
        var nodeChanges = resolved.Any(dep => dep.Detector == "node" && !DependencyVersions.CanReuse(dep));
        return card with { Dependencies = resolved.Select(dep =>
        {
            var current = dep.Detector == null ? (dep.Probe != null ? "自定义检测未运行" : "未配置检测") :
                dep.CurrentVersion ?? "未检测到";
            var badge = dep.Action switch
            {
                "manual" => "手动准备",
                "require" => "不会自动安装",
                _ when card.Kind != CapabilityKind.Tool => "不会自动安装",
                _ when !local => "远端不自动安装",
                "install-if-missing" when dep.Detector == null => "部署时确认",
                _ when !DependencyVersions.NeedsInstall(dep, nodeChanges) => "无需安装",
                _ when optional => "选中后将安装",
                _ => "将安装"
            };
            // If reusing the local runtime, show the requirement, not a package version we will not install.
            var target = badge == "无需安装" ? dep.Version ?? dep.CurrentVersion :
                dep.TargetVersion ?? dep.Version;
            return dep with { PreviewVersion = $"当前 {current} → 目标 {target ?? "未指定"}", PreviewBadge = badge };
        }).ToArray() };
    }
}
