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
    internal static SourceCatalog Load(string source, string root, IReadOnlyDictionary<string, ClientAdapter> adapters)
    {
        var roles = PortableEngine.Discover(source);
        if (roles.Length == 0) throw new InvalidDataException("环境包没有带 env.json 的岗位目录。");
        var labels = PortableEngine.ReadInstallerCopy(source);
        var commonVersion = PortableEngine.CommonVersionOf(source, roles[0].Id);
        var capabilities = new Dictionary<string, RoleCapabilities>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            var (common, domain) = PortableEngine.Capabilities(source, role.Id);
            capabilities.Add(role.Id, new(common, domain, PortableEngine.OptionalCapabilities(source, role.Id)));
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
}
