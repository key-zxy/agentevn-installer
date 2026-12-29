using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentEnv;

internal sealed record CapabilityChange(string Kind, string Id, string Action);

internal static partial class PortableEngine
{
    internal static CapabilityChange[] SummarizeChanges(IEnumerable<FileEdit> edits, IEnumerable<FileEdit> conflicts,
        InstallState previous, InstallState target, IEnumerable<CapabilityChange> registrations)
    {
        var changes = registrations.ToList();
        var ignore = conflicts.Select(x => x.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roots = new Dictionary<string, (string Kind, string Id)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in previous.Files.Keys.Concat(target.Files.Keys))
        {
            var folder = path[..(path.LastIndexOf('/') + 1)];
            if (path.StartsWith("agentenv/specs/") && path.EndsWith("/spec.md") && !path.Contains("/reference/"))
                roots[folder] = ("规范", folder["agentenv/specs/".Length..^1]);
            else if (path.StartsWith("agentenv/tools/") || path.StartsWith("agentenv/.deployment-state/remote-mcp/"))
            {
                var parts = path.Split('/');
                var tool = parts[1] == "tools";
                var index = tool ? 2 : 3;
                if (parts.Length > index + 1)
                    roots[string.Join("/", parts.Take(index + 1)) + "/"] = (tool ? "工具" : "MCP", parts[index]);
            }
            else if (path.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase))
                roots[folder] = ("技能", folder.TrimEnd('/').Split('/').Last());
        }
        var before = previous.Files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var after = target.Files.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remainingRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? Owner(string path)
        {
            for (var i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
            {
                var folder = path[..(i + 1)];
                if (roots.ContainsKey(folder)) return folder;
            }
            return null;
        }
        foreach (var file in before)
            if (Owner(file) is { } oldRoot) existingRoots.Add(oldRoot);
        foreach (var file in after)
            if (Owner(file) is { } newRoot) remainingRoots.Add(newRoot);
        foreach (var edit in edits)
        {
            var path = edit.Relative;
            if (ignore.Contains(path) || path == StatePath) continue;
            var action = edit.Before == null ? "新增" : edit.After == null ? "移除" : "更新";
            if (path == "agentenv/config.yaml") changes.Add(new("配置", "项目环境", action));
            else if (path == "agentenv/specs/index.html") changes.Add(new("规范", "规范索引", action));
            else if (previous.RuleFiles.ContainsKey(path) || target.RuleFiles.ContainsKey(path))
                changes.Add(new("规则", "团队指令", target.RuleFiles.ContainsKey(path)
                    ? previous.RuleFiles.ContainsKey(path) ? "更新" : "新增" : "移除"));
            else if (Owner(path) is { } folder)
            {
                var unit = roots[folder];
                if (action == "新增" && existingRoots.Contains(folder) ||
                    action == "移除" && remainingRoots.Contains(folder))
                    action = "更新";
                changes.Add(new(unit.Kind, unit.Id, action));
            }
        }
        return changes.GroupBy(x => (x.Kind, x.Id)).Select(group =>
            group.Select(x => x.Action).Distinct().Count() == 1 ? group.First() : group.First() with { Action = "更新" }).ToArray();
    }
}
