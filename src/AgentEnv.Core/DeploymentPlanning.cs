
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
    private static byte[]? AddRoleContext(byte[]? config, byte[] roleContext)
    {
        var ctx = Text(roleContext).Trim();
        if (ctx.Length == 0) return config;
        var template = Text(config)
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        const string contextKey = @"(?m)^context[ \t]*:";
        const string contextBlock = @"(?m)^context[ \t]*:[ \t]*[|>][+-]?[ \t]*(?:#[^\n]*)?(?:\n|\z)(?<body>(?:[ ]+[^\n]*(?:\n|\z)|\n)*)";
        var match = Regex.Match(template, contextBlock);
        var lines = ctx.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (Regex.Matches(template, contextKey).Count > 1 ||
            (!match.Success && Regex.IsMatch(template, contextKey)))
            throw new InvalidDataException("公共 config.yaml 的 context 必须使用单一 YAML 块（例如 context: |），才能追加岗位说明。");
        if (!match.Success)
            return Utf8.GetBytes((template.TrimEnd().Length == 0 ? "" : template.TrimEnd() + "\n\n") + "context: |\n" +
                string.Join("\n", lines.Select(line => "  " + line)) + "\n");
        var start = match.Groups["body"].Index;
        var body = match.Groups["body"].Value.TrimEnd();
        var indent = body.Split('\n').Where(line => line.Trim().Length != 0)
            .Select(line => line.TakeWhile(ch => ch == ' ').Count()).DefaultIfEmpty(2).Min();
        var appendix = string.Join("\n", lines.Select(line => new string(' ', indent) + line));
        var header = template[..start].TrimEnd('\n');
        var suffix = template[(match.Index + match.Length)..];
        return Utf8.GetBytes(header + "\n" + (body.Length == 0 ? "" : body + "\n\n") +
            appendix + "\n" + (suffix.Length == 0 ? "" : "\n" + suffix));
    }

    private static void CopyTree(string root, string from, string into, Dictionary<string, byte[]> target, bool toolPayload = false,
        string toolRelative = "", HashSet<string>? payloadDirectories = null)
    {
        foreach (var item in Directory.EnumerateFileSystemEntries(Safe(root, Rel(root, from))))
        {
            var relative = Rel(root, item);
            var name = Path.GetFileName(item);
            if (name is ".svn" or ".git" or "__pycache__") continue;
            var toolPath = toolRelative + name;
            if (toolPayload && (name.ToLowerInvariant() is "runtime" or "node_modules" or ".venv" or ".env" or
                ".npmrc" or ".credentials" or ".deployment-state" or "obj" ||
                name.ToLowerInvariant() is ("bin" or "dist") && !(payloadDirectories?.Contains(toolPath) == true && Directory.Exists(item)))) continue;
            var path = Safe(root, relative);
            var dest = $"{into}/{Path.GetFileName(path)}";
            if (Directory.Exists(path)) CopyTree(root, path, dest, target, toolPayload, toolPath + "/", payloadDirectories);
            else if (!target.TryAdd(dest, File.ReadAllBytes(path))) throw new InvalidDataException($"生成路径冲突：{dest}");
        }
    }

    internal static PortableTransaction Preview(DeploymentPlan plan, Action<string> log)
    {
        var source = plan.SourceRoot;
        var roles = Layers(source, plan.Role);
        var catalog = plan.Clients;
        var previous = GetState(plan.Root, catalog);
        var sharedTemplate = ConfigTemplate(source, roles);
        var framework = roles[1].Version;
        var commonVersion = roles[0].Version;
        var oldRole = InstalledRoleVersion(previous,plan.Role);
        var oldCommon = InstalledCommonVersion(previous);
        if (IsUpgrade(framework, oldRole))
            throw new IOException($"「{roles[1].Label}」已部署过 {oldRole}，不会降级到 {framework}。");
        if (IsUpgrade(commonVersion, oldCommon))
            throw new IOException($"公共环境已部署 {oldCommon}，不会降级到 {commonVersion}。");
        if (plan.Tools.Length == 0 || plan.Tools.Any(t => !catalog.ContainsKey(t)))
            throw new InvalidDataException("请选择受支持的客户端。");
        var effective = plan.Tools.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var generated = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var specs = SpecUnits(source, plan.Role);
        foreach (var capability in specs)
            CopyTree(source, capability.Value, $"agentenv/specs/{capability.Key}", generated);
        // Optional shared entry page for the whole specification library.
        // It is a managed asset, not a capability or a role-specific document.
        var specIndexSource = Rel(source, Path.Combine(roles[0].Directory, "specs", "index.html"));
        if (Read(source, specIndexSource) is { } specIndex)
            generated["agentenv/specs/index.html"] = specIndex;
        var tools = RequiredToolUnits(source, plan.Role);
        var optionalTools = OptionalToolUnits(source, plan.Role);
        CheckDistinct(tools, optionalTools, "Tool");
        foreach (var id in plan.OptionalTools.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!optionalTools.TryGetValue(id, out var folder)) throw new InvalidDataException($"找不到可选工具：{id}。");
            tools.Add(id, folder);
        }
        foreach (var tool in tools.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var metadata = JsonNode.Parse(File.ReadAllText(Safe(source, Rel(source, Path.Combine(tool.Value, "tool.json")))));
            var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (metadata is JsonObject obj && obj.ContainsKey("payloadDirectories"))
            {
                if (obj["payloadDirectories"] is not JsonArray paths || paths.Count > 20)
                    throw new InvalidDataException($"{tool.Key} 的 payloadDirectories 必须是最多 20 项的数组。");
                foreach (var value in paths)
                {
                    if (value is not JsonValue item || !item.TryGetValue<string>(out var rel) ||
                        rel.Length > 240 || !rel.Split('/').Last().Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                            !rel.Split('/').Last().Equals("dist", StringComparison.OrdinalIgnoreCase) ||
                        !Directory.Exists(Safe(source, Rel(source, tool.Value) + "/" + rel)) || !included.Add(rel))
                        throw new InvalidDataException($"{tool.Key} 的 payloadDirectories 只接受工具内实际存在的 bin/dist 相对目录。");
                    _ = Safe(tool.Value, rel);
                }
            }
            CopyTree(source, tool.Value, $"agentenv/tools/{tool.Key}", generated, toolPayload: true, payloadDirectories: included);
        }
        var setups = plan.EnvironmentSource == null
            ? DescribeToolSetups(generated, tools.Keys, effective.Select(id => catalog[id].Skills))
            : Array.Empty<ToolSetupPlan>();
        var config = sharedTemplate;
        var contextPath = PromptPath(source, roles[1], "context.txt");
        var roleContext = Read(source, contextPath);
        if (roleContext != null) config = AddRoleContext(config, roleContext);
        if (config != null) generated.Add("agentenv/config.yaml", config);
        var opt = Optional(source, plan.Role);
        var chosen = new Dictionary<string, string>(Units(source, plan.Role, "skills", "SKILL.md"), StringComparer.OrdinalIgnoreCase);
        CheckDistinct(chosen, opt, "Skill");
        foreach (var id in plan.Skills.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!opt.TryGetValue(id, out var directory) || !chosen.TryAdd(id, directory))
                throw new InvalidDataException($"可选技能不存在或名称冲突：{id}");
        }
        foreach (var prefix in effective.Select(t => catalog[t].Skills).Distinct())
            foreach (var item in chosen)
                CopyTree(source, item.Value, $"{prefix}/{item.Key}", generated);

        var edits = new List<FileEdit>();
        var conflicts = new List<FileEdit>();
        var manual = new List<ManualIssue>();
        var recoveries = new List<string>();
        var watch = new List<FileEdit>();
        var selectedMcp = plan.OverrideMcp.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mcpOverrides = new List<McpOverride>();
        var registrations = new List<CapabilityChange>();
        var mcpBackups = new List<FileEdit>();
        var mcp = ServerSpecs(source, plan.Role, plan.EnvironmentSource == null ? null : plan.Root, plan.OptionalMcp);
        if (plan.EnvironmentSource != null)
        {
            var units = Units(source, plan.Role, "mcp", "mcp.json");
            foreach (var item in OptionalMcpUnits(source, plan.Role)) units.Add(item.Key, item.Value);
            foreach (var id in mcp.Where(pair => pair.Value.Transport == McpTransport.Stdio).Select(pair => pair.Key))
                CopyTree(source, units[id], $"agentenv/.deployment-state/remote-mcp/{id}", generated);
        }
        var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preservedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removalEdits = new List<FileEdit>();
        const string specHelp = "先把该规范合并到对应环境源目录，再重新检查。";
        foreach (var item in generated.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var before = Read(plan.Root, item.Key);
            if (Same(before, item.Value)) continue;
            var edit = new FileEdit(item.Key, before, item.Value);
            if (before != null && (!previous.Files.TryGetValue(item.Key, out var digest) || Digest(before) != digest))
                conflicts.Add(edit);
            edits.Add(edit);
        }
        var specDir = Safe(plan.Root, "agentenv/specs");
        if (Directory.Exists(specDir))
        {
            foreach (var (id, _) in SpecDirectories(plan.Root, specDir, false))
            {
                var marker = $"agentenv/specs/{id}/spec.md";
                if (!generated.ContainsKey(marker) && !previous.Files.ContainsKey(marker) && Read(plan.Root, marker) != null)
                    manual.Add(new(marker, null, "额外的本地规范未受部署器管理，原样保留。", specHelp));
            }
        }
        PlanHistoricalRemovals(
            plan.Root, previous, generated, catalog, effective, plan.Role, opt, chosen,
            removalEdits, protectedFiles, preservedFiles, manual,
            out var selectedActiveRoots, out var allSkillRoots);

        var rules = Normalize(string.Join("\n\n", roles.SelectMany(role => new[] { "agents.common.md", "agents.role.md" }
            .Select(name => Read(source, PromptPath(source, role, name)))
            .OfType<byte[]>().Select(b => Text(b).Trim()))).Trim());
        var state = new InstallState { Role = plan.Role, Version = framework, CommonVersion = commonVersion,
            AdapterKeys = effective.Where(id => !catalog[id].BuiltIn).ToDictionary(id => id, id => catalog[id].Key, StringComparer.Ordinal),
            Tools = effective, Optional = plan.Skills, OptionalTools = plan.OptionalTools, OptionalMcp = plan.OptionalMcp, RoleVersions = new(previous.RoleVersions,StringComparer.OrdinalIgnoreCase),
            SetupTools = setups.ToDictionary(x => x.Id, x => x.SetupId, StringComparer.OrdinalIgnoreCase),
            SetupFiles = setups.ToDictionary(x => x.Id, x => generated.Keys.Where(path =>
                path.StartsWith($"agentenv/tools/{x.Id}/", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).ToArray(), StringComparer.OrdinalIgnoreCase),
            RuleFiles = new(previous.RuleFiles, StringComparer.OrdinalIgnoreCase) };
        // Keep ownership evidence for clients that are outside this deployment.
        foreach (var pair in previous.Mcp)
            if (!effective.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) state.Mcp[pair.Key] = pair.Value;
        foreach (var pair in previous.AdapterKeys)
            state.AdapterKeys.TryAdd(pair.Key, pair.Value);
        foreach (var rule in new[] { "AGENTS.md" }.Concat(effective.Select(t => catalog[t].Rules)).Where(s => s.Length > 0).Distinct())
        {
            var before = Read(plan.Root, rule);
            if (rules.Length == 0 && before == null) continue;
            try
            {
                var original = Text(before);
                var currentBody = MarkedBody(original, RuleBegin, RuleEnd);
                if (currentBody != null && Normalize(currentBody) == rules)
                {
                    if (!previous.RuleFiles.ContainsKey(rule)) recoveries.Add($"{rule} · 恢复规则托管记录");
                    watch.Add(new(rule, before, before));
                    if (rules.Length > 0) state.RuleFiles[rule] = RuleDigest(rules);
                    continue;
                }
                var after = Utf8.GetBytes(ReplaceBlock(original, RuleBegin, RuleEnd, rules));
                if (Same(before, after)) continue;
                var edit = new FileEdit(rule, before, after);
                if (currentBody != null && (!previous.RuleFiles.TryGetValue(rule, out var digest) || digest != RuleDigest(currentBody)))
                    conflicts.Add(edit);
                edits.Add(edit);
                if (rules.Length == 0) state.RuleFiles.Remove(rule);
                else state.RuleFiles[rule] = RuleDigest(rules);
            }
            catch (InvalidDataException)
            {
                manual.Add(new(rule, null, "托管标记不完整，未改动此文件。", "修复标记或迁移规则后重新检查。"));
            }
        }


        if (previous.Role.Length != 0 && previous.Version.Length != 0 && !state.RoleVersions.ContainsKey(previous.Role))
            state.RoleVersions[previous.Role] = previous.Version;
        if (framework.Length != 0) state.RoleVersions[plan.Role] = framework;
        foreach (var kv in generated) state.Files[kv.Key] = Digest(kv.Value);
        foreach (var item in previous.Files.Where(kv => !state.Files.ContainsKey(kv.Key) &&
            (protectedFiles.Contains(kv.Key) || preservedFiles.Contains(kv.Key))))
            state.Files[item.Key] = item.Value;
        foreach (var tool in effective)
            PrepareClientMcp(plan.Root, catalog[tool], mcp, previous, state, edits, manual, recoveries, watch,
                 selectedMcp, mcpOverrides, mcpBackups, registrations);
        if (!selectedMcp.IsSubsetOf(mcpOverrides.Select(item => item.Key)))
            throw new InvalidDataException("所选 MCP 替换不存在或已不安全，请取消选择并重新检查。");

        // Apply historical deletions only after all new/updated files, rules, and MCP configs are written.
        edits.AddRange(removalEdits);

        var plannedDeletions = removalEdits.Select(e => e.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var defaultKeptConflicts = conflicts.Select(e => e.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var duplicateSkills = DetectDuplicateSkills(plan.Root, catalog, effective, generated, plannedDeletions, defaultKeptConflicts);
        foreach (var dup in duplicateSkills)
            manual.Add(DuplicateSkillToManualIssue(dup));
        var skillSummary = SummarizeSkillDeployment(
            previous, state,
            edits.Where(e => !defaultKeptConflicts.Contains(e.Relative)),
            protectedFiles, defaultKeptConflicts, selectedActiveRoots, allSkillRoots, duplicateSkills);

        foreach (var edit in edits) log($"{(edit.After == null ? "移除" : edit.Before == null ? "新增" : "更新")}  {edit.Relative}");
        log($"{roles[1].Label} · {chosen.Count} 项技能 · {mcp.Count} 个 MCP · {tools.Count} 个本地工具副本；不会启动工具或安装运行依赖。");
        log($"技能汇总：新增 {skillSummary.Added} · 更新 {skillSummary.Updated} · 清理历史版本 {skillSummary.Cleaned} · 本地修改已跳过 {skillSummary.SkippedModified} · 同名技能冲突 {skillSummary.DuplicateConflicts}");
        var stateBefore = Read(plan.Root, StatePath);
        var stateAfter = JsonSerializer.SerializeToUtf8Bytes(state, Json);
        // Keep a snapshot even when the full-target receipt would otherwise be unchanged.
        edits.Add(new(StatePath, stateBefore, stateAfter));
        foreach (var issue in manual) log($"需手工处理：{issue.Path} {issue.Item} · {issue.Reason}");
        InventoryItem Item(string id, Capability card, string action) =>
            new(card.Kind, id, card.Title, action, (card.Dependencies ?? []).Select(dep =>
                card.Kind == CapabilityKind.Tool && setups.Any(step => step.Id == id)
                    ? dep with { CurrentVersion = DependencyVersions.Read(plan.Root, dep) } : dep).ToArray());
        return new(plan.Root, edits, conflicts)
        {
            Manual = manual, Recoveries = recoveries, Watch = watch, Baseline = previous,
            CapabilityChanges = SummarizeChanges(edits, conflicts, previous, state, registrations),
            SkillSummary = skillSummary,
            ProtectedFiles = protectedFiles,
            SelectedSkillRoots = selectedActiveRoots,
            AllSkillRoots = allSkillRoots,
            Catalog = catalog,
            SelectedClients = effective,
            McpOverrides = mcpOverrides, McpBackups = mcpBackups, ToolSetups = setups,
            Inventory = specs.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x => new InventoryItem(CapabilityKind.Spec, x.Key, x.Key, "同步项目规范", []))
                .Concat(chosen.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(x => Item(x.Key, DescribeSkill(source, x.Key, x.Value), "同步到所选客户端")))
                .Concat(mcp.Select(x => Item(x.Key, DescribeMcp(x.Key, x.Value),
                    x.Value.Transport == McpTransport.Stdio ? "注册本地 MCP" : "注册在线 MCP")))
                .Concat(tools.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(x => Item(x.Key, DescribeTool(source, x.Key, x.Value), "部署项目工具文件"))).ToArray(),
            OnlineMcp = mcp.Where(pair => pair.Value.Transport == McpTransport.StreamableHttp)
                .Select(pair => new OnlineRegistration(pair.Key, pair.Value.Url!, pair.Value.BearerTokenEnv,
                    effective.Select(id => catalog[id]).Where(adapter => adapter.Shape != McpShape.None &&
                        !manual.Any(issue => issue.Path.Equals(adapter.Mcp, StringComparison.OrdinalIgnoreCase) &&
                            (issue.Item == null || issue.Item.Equals(pair.Key, StringComparison.OrdinalIgnoreCase))))
                    .Select(adapter => adapter.Label).ToArray())).ToArray()
        };
    }

    private static string ReplaceBlock(string original, string begin, string end, string body)
    {
        var countBegin = Regex.Matches(original, Regex.Escape(begin)).Count;
        var countEnd = Regex.Matches(original, Regex.Escape(end)).Count;
        if (countBegin != countEnd || countBegin > 1) throw new InvalidDataException($"托管块不完整：{begin}");
        var block = body.Length == 0 ? "" : $"{begin}\n{body}\n{end}\n";
        if (body.Contains(begin, StringComparison.Ordinal) || body.Contains(end, StringComparison.Ordinal))
            throw new InvalidDataException("输入包含保留的部署标记。");
        if (countBegin == 0) return block.Length == 0 ? original : original.Length == 0 ? block : original.TrimEnd() + "\n\n" + block;
        var pattern = Regex.Escape(begin) + @"[\s\S]*?" + Regex.Escape(end) + @"(?:\r?\n)?";
        if (!Regex.IsMatch(original, pattern)) throw new InvalidDataException("托管块顺序无效。");
        return Regex.Replace(original, pattern, _ => block);
    }


    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
    private static string RuleDigest(string body) => Digest(Utf8.GetBytes(Normalize(body)));

    private static string? MarkedBody(string original, string begin, string end)
    {
        var begins = Regex.Matches(original, Regex.Escape(begin)).Count;
        var ends = Regex.Matches(original, Regex.Escape(end)).Count;
        if (begins == 0 && ends == 0) return null;
        var bounds = @"(?m)^" + Regex.Escape(begin) + @"\r?\n(?:(?<body>[\s\S]*?)\r?\n)?" + Regex.Escape(end) + @"(?=\r?$)";
        var match = Regex.Match(original, bounds);
        if (begins != 1 || ends != 1 || !match.Success)
            throw new InvalidDataException($"托管块不完整：{begin}");
        return match.Groups["body"].Value;
    }
}
