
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

internal sealed record RoleDefinition(string Id, string Label, string Directory, string Version);
internal sealed record OptionalCapability(string Id, Capability Card);
internal enum CapabilityKind { Spec, Skill, Mcp, Tool }
internal sealed record Capability(CapabilityKind Kind, string Title, string Description, string? OriginalName = null, string Badge = "必装",
    CapabilityDependency[]? Dependencies = null, string? SetupDescription = null)
{
    public string? DependencySummary => Dependencies is { Length: > 0 }
        ? "依赖环境\n" + string.Join("\n", Dependencies.Select(x => x.Display)) : null;

    public string? SetupSummary => SetupDescription is null ? null :
        "初始化说明（仅可信本地环境，需确认） · " + SetupDescription;
}
internal sealed record DeploymentPlan(string Root, string Role, string[] Tools, string[] Skills)
{
    internal IReadOnlyDictionary<string, ClientAdapter>? AdapterCatalog { get; init; }
    internal IReadOnlyDictionary<string, ClientAdapter> Clients => AdapterCatalog ?? ClientAdapters.Load(Root);
    internal string? EnvironmentSource { get; init; }
    internal string[] OptionalTools { get; init; } = Array.Empty<string>();
    internal string[] OptionalMcp { get; init; } = Array.Empty<string>();
    internal string[] OverrideMcp { get; init; } = Array.Empty<string>();
    internal string SourceRoot => EnvironmentSource ?? Root;
    internal PortableTransaction? Checked { get; set; }
}
internal sealed record DeploymentResult(int ExitCode, string? Status);
internal sealed record FileEdit(string Relative, byte[]? Before, byte[]? After);
internal sealed record OnlineRegistration(string Id, string Url, string? CredentialName, string[] Clients);
internal sealed record McpOverride(string Key, string Path, string Id);
internal sealed record ManualIssue(string Path, string? Item, string Reason, string Help);
internal sealed record SkillDuplicateConflict(string Name, string Root, string[] Paths, bool LegacyPath = false);
internal sealed record SkillDeploySummary(int Added, int Updated, int Cleaned, int SkippedModified, int DuplicateConflicts,
    SkillDuplicateConflict[]? Duplicates = null);
internal sealed record InventoryItem(CapabilityKind Kind, string Id, string Title, string Action, CapabilityDependency[] Dependencies);
internal sealed record PortableTransaction(string Root, IReadOnlyList<FileEdit> Edits, IReadOnlyList<FileEdit> Conflicts)
{
    internal IReadOnlyList<OnlineRegistration> OnlineMcp { get; init; } = Array.Empty<OnlineRegistration>();
    internal IReadOnlyList<ManualIssue> Manual { get; init; } = Array.Empty<ManualIssue>();
    internal IReadOnlyList<string> Recoveries { get; init; } = Array.Empty<string>();
    internal IReadOnlyList<FileEdit> Watch { get; init; } = Array.Empty<FileEdit>();
    internal IReadOnlyList<McpOverride> McpOverrides { get; init; } = Array.Empty<McpOverride>();
    internal IReadOnlyList<FileEdit> McpBackups { get; init; } = Array.Empty<FileEdit>();
    internal InventoryItem[] Inventory { get; init; } = [];
    internal CapabilityChange[] CapabilityChanges { get; init; } = [];
    internal ToolSetupPlan[] ToolSetups { get; init; } = Array.Empty<ToolSetupPlan>();
    internal SkillDeploySummary? SkillSummary { get; init; }
    internal IReadOnlySet<string> ProtectedFiles { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlySet<string> SelectedSkillRoots { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlySet<string> AllSkillRoots { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyDictionary<string, ClientAdapter>? Catalog { get; init; }
    internal string[] SelectedClients { get; init; } = Array.Empty<string>();
    internal InstallState? Baseline { get; init; }
    internal int SafeFileCount => Edits.Count(x => x.Relative != PortableEngine.StatePath) - Conflicts.Count;
}
internal sealed class InstallState
{
    public Dictionary<string, string> SetupTools { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string[]> SetupFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Role { get; set; } = "";
    public string Version { get; set; } = "";
    public string CommonVersion { get; set; } = "";
    public bool Incomplete { get; set; }
    public Dictionary<string,string> RuleFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> RoleVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> AdapterKeys { get; set; } = new(StringComparer.Ordinal);
    public string[] Tools { get; set; } = Array.Empty<string>();
    public string[] Optional { get; set; } = Array.Empty<string>();
    public string[] OptionalTools { get; set; } = Array.Empty<string>();
    public string[] OptionalMcp { get; set; } = Array.Empty<string>();
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Dictionary<string, string>> Mcp { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
