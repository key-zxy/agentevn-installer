using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentEnv;

internal static partial class PortableEngine
{
    private const int MaxSkillScanDepth = 16;

    private static string? MatchSkillRoot(string path, IEnumerable<string> roots)
    {
        string? matched = null;
        foreach (var root in roots)
        {
            if (root.Length == 0) continue;
            if (path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase) &&
                (matched == null || root.Length > matched.Length))
                matched = root;
        }
        return matched;
    }

    private static string? SkillFolderOwner(string path, IReadOnlySet<string> skillDocFolders, IEnumerable<string> allSkillRoots)
    {
        for (var i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
        {
            var folder = path[..(i + 1)];
            if (skillDocFolders.Contains(folder)) return folder;
        }
        var root = MatchSkillRoot(path, allSkillRoots);
        if (root == null) return null;
        var rest = path[(root.Length + 1)..];
        var slash = rest.IndexOf('/');
        return slash > 0 ? $"{root}/{rest[..slash]}/" : null;
    }

    private static HashSet<string> SkillDocFolders(IEnumerable<string> paths, IEnumerable<string> allSkillRoots)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (!path.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase)) continue;
            if (MatchSkillRoot(path, allSkillRoots) == null) continue;
            folders.Add(path[..(path.LastIndexOf('/') + 1)]);
        }
        return folders;
    }

    private static string SkillIdFromFolder(string folder) =>
        folder.TrimEnd('/').Split('/').Last();

    private static string ExtractSkillName(string relativePath, byte[] bytes)
    {
        var text = Text(bytes);
        var body = Regex.Match(text, @"(?s)\A---\s*\r?\n(?<body>.*?)\r?\n---").Groups["body"].Value;
        var name = Regex.Match(body, @"(?m)^name:[ \t]*(?<n>[^\r\n]+)$").Groups["n"].Value.Trim().Trim('"', '\'');
        if (name.Length > 0) return name;
        var slash = relativePath.LastIndexOf('/');
        var parent = slash > 0 ? relativePath[..slash] : relativePath;
        var parentSlash = parent.LastIndexOf('/');
        return parentSlash >= 0 ? parent[(parentSlash + 1)..] : parent;
    }

    private static void PlanHistoricalRemovals(
        string root,
        InstallState previous,
        IReadOnlyDictionary<string, byte[]> generated,
        IReadOnlyDictionary<string, ClientAdapter> catalog,
        string[] effective,
        string targetRole,
        IReadOnlyDictionary<string, string> optionalSkills,
        IReadOnlyDictionary<string, string> chosenSkills,
        List<FileEdit> removalEdits,
        HashSet<string> protectedFiles,
        HashSet<string> preservedFiles,
        List<ManualIssue> manual,
        out HashSet<string> selectedActiveRoots,
        out HashSet<string> allSkillRoots)
    {
        var allActiveRoots = catalog.Values
            .Select(a => a.Skills)
            .Where(d => d.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedActive = effective
            .Select(id => catalog[id].Skills)
            .Where(d => d.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unselectedActiveRoots = allActiveRoots
            .Where(d => !selectedActive.Contains(d))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedLegacyRoots = effective
            .SelectMany(id => catalog[id].LegacySkillRoots)
            .Where(d => d.Length > 0 && !allActiveRoots.Contains(d))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unselectedLegacyRoots = catalog.Values
            .SelectMany(a => a.LegacySkillRoots)
            .Where(d => d.Length > 0 && !allActiveRoots.Contains(d) && !selectedLegacyRoots.Contains(d))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allRoots = allActiveRoots
            .Concat(selectedLegacyRoots)
            .Concat(unselectedLegacyRoots)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        selectedActiveRoots = selectedActive;
        allSkillRoots = allRoots;

        bool PreserveExistingConfig(string path) =>
            path.Equals("agentenv/config.yaml", StringComparison.OrdinalIgnoreCase);

        bool ShouldPreserve(string path)
        {
            if (PreserveExistingConfig(path)) return true;
            if (MatchSkillRoot(path, unselectedActiveRoots) != null) return true;
            if (MatchSkillRoot(path, unselectedLegacyRoots) != null) return true;
            if (previous.Role == targetRole && MatchSkillRoot(path, selectedActive) is { } activeRoot)
            {
                var rest = path[(activeRoot.Length + 1)..];
                var slash = rest.IndexOf('/');
                var topSkill = slash > 0 ? rest[..slash] : rest;
                if (optionalSkills.ContainsKey(topSkill) && !chosenSkills.ContainsKey(topSkill))
                    return Read(root, path) != null;
            }
            return false;
        }

        var prevSkillFolders = SkillDocFolders(previous.Files.Keys, allRoots);
        var candidates = new List<(string Path, string ExpectedDigest, byte[] Bytes, string? SkillFolder)>();

        foreach (var old in previous.Files.Where(x => !generated.ContainsKey(x.Key))
                     .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (ShouldPreserve(old.Key))
            {
                preservedFiles.Add(old.Key);
                continue;
            }
            var before = Read(root, old.Key);
            if (before == null) continue;
            var owner = MatchSkillRoot(old.Key, allRoots) != null
                ? SkillFolderOwner(old.Key, prevSkillFolders, allRoots)
                : null;
            candidates.Add((old.Key, old.Value, before, owner));
        }

        var whollyRemovedSkillFolders = candidates
            .Select(c => c.SkillFolder)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(folder => !generated.Keys.Any(k => k.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var protectedSkillFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modifiedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in candidates)
        {
            if (Digest(item.Bytes) == item.ExpectedDigest) continue;
            modifiedPaths.Add(item.Path);
            protectedFiles.Add(item.Path);
            if (item.SkillFolder != null && whollyRemovedSkillFolders.Contains(item.SkillFolder))
                protectedSkillFolders.Add(item.SkillFolder);
            manual.Add(new(item.Path, null, "新环境不再包含此文件，但本机已有修改，不会自动删除。",
                "先迁移或归档本地修改，再手动处理旧文件并重新检查。"));
        }

        foreach (var item in candidates)
        {
            if (modifiedPaths.Contains(item.Path)) continue;
            if (item.SkillFolder != null && protectedSkillFolders.Contains(item.SkillFolder))
            {
                protectedFiles.Add(item.Path);
                continue;
            }
            removalEdits.Add(new(item.Path, item.Bytes, null));
        }
    }

    private static IEnumerable<(string Relative, byte[] Bytes)> EnumerateDiskSkillDocs(string root, string skillRoot)
    {
        var fullRoot = Safe(root, skillRoot);
        if (!Directory.Exists(fullRoot)) yield break;
        if (File.GetAttributes(fullRoot).HasFlag(FileAttributes.ReparsePoint)) yield break;

        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((fullRoot, 0));
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            if (depth > MaxSkillScanDepth) continue;
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (name is ".git" or ".svn" or "__pycache__") continue;
                FileAttributes attrs;
                try { attrs = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (attrs.HasFlag(FileAttributes.Directory))
                {
                    if (depth < MaxSkillScanDepth) stack.Push((entry, depth + 1));
                }
                else if (name.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
                {
                    var relative = Rel(root, entry);
                    byte[] bytes;
                    try { bytes = File.ReadAllBytes(entry); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                    yield return (relative, bytes);
                }
            }
        }
    }

    internal static SkillDuplicateConflict[] DetectDuplicateSkills(
        string root,
        IReadOnlyDictionary<string, ClientAdapter> catalog,
        IEnumerable<string> clients,
        IReadOnlyDictionary<string, byte[]>? plannedGenerated = null,
        IReadOnlySet<string>? plannedDeletions = null,
        IReadOnlySet<string>? keptConflicts = null)
    {
        var selected = clients.Where(catalog.ContainsKey)
            .Select(id => catalog[id])
            .DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selected.Length == 0) return Array.Empty<SkillDuplicateConflict>();

        var allActiveRoots = catalog.Values
            .Select(a => a.Skills)
            .Where(d => d.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> ResolveDocs(string skillRoot)
        {
            if (cache.TryGetValue(skillRoot, out var cached)) return cached;
            var docs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rel, bytes) in EnumerateDiskSkillDocs(root, skillRoot))
            {
                if (plannedDeletions?.Contains(rel) == true) continue;
                docs[rel] = ExtractSkillName(rel, bytes);
            }
            if (plannedGenerated != null)
            {
                var prefix = skillRoot + "/";
                foreach (var (path, bytes) in plannedGenerated)
                {
                    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        !path.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (keptConflicts?.Contains(path) == true && docs.ContainsKey(path))
                        continue;
                    docs[path] = ExtractSkillName(path, bytes);
                }
            }
            cache[skillRoot] = docs;
            return docs;
        }

        var conflicts = new List<SkillDuplicateConflict>();
        var checkedActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedLegacyPairs = new HashSet<(string Active, string Legacy)>();

        foreach (var adapter in selected)
        {
            if (adapter.Skills.Length > 0 && checkedActive.Add(adapter.Skills))
            {
                var activeDocs = ResolveDocs(adapter.Skills);
                foreach (var group in activeDocs.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                             .Where(g => g.Count() > 1)
                             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var paths = group.Select(kv => kv.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                    conflicts.Add(new(group.Key, adapter.Skills, paths, LegacyPath: false));
                }
            }

            foreach (var legacyRoot in adapter.LegacySkillRoots)
            {
                if (legacyRoot.Length == 0 || allActiveRoots.Contains(legacyRoot)) continue;
                if (!checkedLegacyPairs.Add((adapter.Skills.ToLowerInvariant(), legacyRoot.ToLowerInvariant()))) continue;
                var legacyDocs = ResolveDocs(legacyRoot);
                if (legacyDocs.Count == 0) continue;
                var activeDocs = adapter.Skills.Length > 0 ? ResolveDocs(adapter.Skills) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var activeByName = activeDocs.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToArray(), StringComparer.OrdinalIgnoreCase);

                foreach (var group in legacyDocs.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var hasActive = activeByName.TryGetValue(group.Key, out var activePaths);
                    if (!hasActive && group.Count() <= 1) continue;
                    var paths = (hasActive ? activePaths! : Array.Empty<string>())
                        .Concat(group.Select(kv => kv.Key))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Order(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    conflicts.Add(new(group.Key, legacyRoot, paths, LegacyPath: true));
                }
            }
        }

        return conflicts.ToArray();
    }

    private static ManualIssue DuplicateSkillToManualIssue(SkillDuplicateConflict conflict)
    {
        var list = string.Join("、", conflict.Paths);
        var primary = conflict.LegacyPath
            ? conflict.Paths.FirstOrDefault(p => p.StartsWith(conflict.Root + "/", StringComparison.OrdinalIgnoreCase)) ?? conflict.Paths[0]
            : conflict.Paths[^1];
        if (conflict.LegacyPath)
            return new(primary, conflict.Name,
                $"旧客户端路径 {conflict.Root} 中存在未受托管的同名技能「{conflict.Name}」（{list}），因缺少历史哈希记录未自动删除。",
                "如不再使用旧客户端路径，请手动备份并删除该旧版技能目录后重新检查。");
        return new(primary, conflict.Name,
            $"检测到同名技能冲突：技能「{conflict.Name}」在 {conflict.Root} 中存在多份定义（{list}）。",
            "请确认保留最新版，手动清理其余旧版或重复技能目录，避免客户端误调用旧版规则。");
    }

    internal static SkillDeploySummary SummarizeSkillDeployment(
        InstallState previous,
        InstallState targetState,
        IEnumerable<FileEdit> appliedEdits,
        IReadOnlySet<string> protectedFiles,
        IReadOnlySet<string> keptConflicts,
        IReadOnlySet<string> selectedSkillRoots,
        IReadOnlySet<string> allSkillRoots,
        SkillDuplicateConflict[] duplicates)
    {
        var applied = appliedEdits.Where(e => e.Relative != StatePath).ToArray();
        var prevDocFolders = SkillDocFolders(previous.Files.Keys, allSkillRoots);
        var targetDocFolders = SkillDocFolders(targetState.Files.Keys, allSkillRoots);
        var combinedDocFolders = prevDocFolders.Concat(targetDocFolders).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var prevSkillIds = prevDocFolders.Select(SkillIdFromFolder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeSkillFoldersById = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in targetDocFolders)
        {
            if (MatchSkillRoot(folder + "SKILL.md", selectedSkillRoots) == null) continue;
            var id = SkillIdFromFolder(folder);
            if (!activeSkillFoldersById.TryGetValue(id, out var set))
                activeSkillFoldersById[id] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(folder);
        }

        var touchedActiveSkillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deletedSkillFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var edit in applied)
        {
            if (MatchSkillRoot(edit.Relative, allSkillRoots) == null) continue;
            if (edit.After == null)
            {
                if (SkillFolderOwner(edit.Relative, prevDocFolders, allSkillRoots) is { } oldFolder)
                {
                    deletedSkillFolders.Add(oldFolder);
                    if (targetDocFolders.Contains(oldFolder) &&
                        MatchSkillRoot(oldFolder + "SKILL.md", selectedSkillRoots) != null)
                        touchedActiveSkillIds.Add(SkillIdFromFolder(oldFolder));
                }
            }
            else if (SkillFolderOwner(edit.Relative, targetDocFolders, allSkillRoots) is { } newFolder &&
                     MatchSkillRoot(newFolder + "SKILL.md", selectedSkillRoots) != null)
            {
                touchedActiveSkillIds.Add(SkillIdFromFolder(newFolder));
            }
        }

        int added = 0, updated = 0;
        foreach (var id in touchedActiveSkillIds)
        {
            if (prevSkillIds.Contains(id)) updated++;
            else added++;
        }

        var cleaned = deletedSkillFolders.Count(folder =>
            !targetState.Files.Keys.Any(k => k.StartsWith(folder, StringComparison.OrdinalIgnoreCase)));

        var skippedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in protectedFiles.Concat(keptConflicts))
        {
            if (MatchSkillRoot(path, allSkillRoots) == null) continue;
            var owner = SkillFolderOwner(path, combinedDocFolders, allSkillRoots);
            if (owner != null) skippedFolders.Add(owner);
        }

        return new(added, updated, cleaned, skippedFolders.Count, duplicates.Length,
            duplicates.Length > 0 ? duplicates : null);
    }

    internal static SkillDeploySummary SummarizeAppliedSkills(PortableTransaction plan, IReadOnlyCollection<string>? approved)
    {
        if (plan.Baseline is not { } previous)
            return plan.SkillSummary ?? new(0, 0, 0, 0, 0);
        var consent = new HashSet<string>(approved ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var kept = plan.Conflicts.Where(c => !consent.Contains(c.Relative))
            .Select(c => c.Relative)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resolved = ResolveEdits(plan, consent);
        InstallState? targetState = null;
        var stateEdit = resolved.FirstOrDefault(e => e.Relative == StatePath)
            ?? plan.Edits.FirstOrDefault(e => e.Relative == StatePath);
        if (stateEdit?.After is { } stateBytes)
            targetState = JsonSerializer.Deserialize<InstallState>(stateBytes);
        targetState ??= previous;

        var duplicates = plan.Catalog != null && plan.SelectedClients.Length > 0
            ? DetectDuplicateSkills(plan.Root, plan.Catalog, plan.SelectedClients)
            : plan.SkillSummary?.Duplicates ?? Array.Empty<SkillDuplicateConflict>();

        return SummarizeSkillDeployment(
            previous,
            targetState,
            resolved,
            plan.ProtectedFiles,
            kept,
            plan.SelectedSkillRoots,
            plan.AllSkillRoots,
            duplicates);
    }
}
