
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
    internal static void VerifyApply(PortableTransaction plan, IReadOnlyCollection<string>? approved)
    {
        var consent = new HashSet<string>(approved ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (!consent.IsSubsetOf(plan.Conflicts.Select(x => x.Relative)))
            throw new IOException("覆盖选择已失效，请重新检查。");
        foreach (var edit in plan.Edits.Concat(plan.Watch))
            if (!Same(Read(plan.Root, edit.Relative), edit.Before))
                throw new IOException($"检查后文件已变化，请重新预演：{edit.Relative}");
    }

    private static FileEdit[] ResolveEdits(PortableTransaction plan, IReadOnlySet<string> approved)
    {
        var kept = plan.Conflicts.Where(c => !approved.Contains(c.Relative)).Select(c => c.Relative)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var applicable = plan.Edits.Where(e => !kept.Contains(e.Relative)).ToArray();
        for (var i = 0; i < applicable.Length; i++)
        {
            if (applicable[i] is not { Relative: StatePath, After: { } nextBytes } receipt ||
                plan.Baseline is not { } before) continue;
            var next = JsonSerializer.Deserialize<InstallState>(nextBytes)!;
            next.Incomplete = kept.Count > 0 || plan.Manual.Count > 0;
            if (next.Incomplete)
            {
                next.RoleVersions = new(before.RoleVersions, StringComparer.OrdinalIgnoreCase);
                if (before.Role.Length != 0 && before.Version.Length != 0)
                    next.RoleVersions.TryAdd(before.Role, before.Version);
                next.Version = InstalledRoleVersion(before, next.Role);
                next.CommonVersion = InstalledCommonVersion(before);
                next.Optional = before.Role == next.Role ? before.Optional : Array.Empty<string>();
                next.OptionalTools = before.Role == next.Role ? before.OptionalTools : Array.Empty<string>();
                next.OptionalMcp = before.Role == next.Role ? before.OptionalMcp : Array.Empty<string>();
                foreach (var path in kept)
                {
                    if (before.Files.TryGetValue(path, out var digest)) next.Files[path] = digest;
                    else next.Files.Remove(path);
                    if (before.RuleFiles.TryGetValue(path, out var rules)) next.RuleFiles[path] = rules;
                    else next.RuleFiles.Remove(path);
                }
            }
            applicable[i] = receipt with { After = JsonSerializer.SerializeToUtf8Bytes(next, Json) };
        }
        return applicable.Where(e => !Same(e.Before, e.After)).ToArray();
    }

    internal static void Apply(PortableTransaction plan, Action<string> progress, IReadOnlyCollection<string>? approved = null)
    {
        var lockPath = Safe(plan.Root, "agentenv/.deployment-state/apply.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        VerifyApply(plan,approved);
        var consent = new HashSet<string>(approved ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var applicable = ResolveEdits(plan, consent);
        var overrides = plan.Conflicts.Where(x => consent.Contains(x.Relative)).Concat(plan.McpBackups)
            .DistinctBy(x => x.Relative, StringComparer.OrdinalIgnoreCase).ToArray();
        // These local work directories are never projected from another user's checkout.
        Directory.CreateDirectory(Safe(plan.Root,"agentenv/specs"));
        Directory.CreateDirectory(Safe(plan.Root,"agentenv/tools"));
        Directory.CreateDirectory(Safe(plan.Root,"agentenv/workspace"));
        if (overrides.Length != 0)
        {
            var backupRoot = $"agentenv/.deployment-state/override-backups/{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
            foreach (var conflict in overrides)
            {
                var backup = Safe(plan.Root, $"{backupRoot}/{conflict.Relative}");
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                using var stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(conflict.Before ?? throw new IOException("找不到覆盖前的文件内容。"));
            }
            progress($"覆盖前备份：{backupRoot}");
        }
        var done = new List<FileEdit>();
        try
        {
            foreach (var edit in applicable)
            {
                if (!Same(Read(plan.Root, edit.Relative), edit.Before))
                    throw new IOException($"部署期间文件已变化，请重新检查：{edit.Relative}");
                Put(plan.Root, edit.Relative, edit.After);
                done.Add(edit);
                progress(edit.Relative);
            }
        }
        catch (Exception original)
        {
            var skipped = new List<string>();
            var failures = new List<string>();
            foreach (var edit in done.AsEnumerable().Reverse())
            {
                try
                {
                    var current = Read(plan.Root, edit.Relative);
                    if (Same(current, edit.Before)) continue; // Already restored.
                    if (!Same(current, edit.After))
                    {
                        skipped.Add(edit.Relative);
                        continue;
                    }

                    Put(plan.Root, edit.Relative, edit.Before);
                }
                catch (Exception rollbackError)
                {
                    failures.Add($"{edit.Relative}：{rollbackError.Message}");
                }
            }

            if (skipped.Count == 0 && failures.Count == 0) throw;
            var report = new List<string> { $"部署失败：{original.Message}", "回滚未完全完成，请检查以下文件后重新预演。" };
            if (skipped.Count > 0) report.Add($"外部修改已保留：{string.Join("、", skipped)}");
            if (failures.Count > 0) report.Add($"未能恢复：{string.Join("；", failures)}");
            throw new IOException(string.Join(Environment.NewLine, report), original);
        }
    }

    private static void Put(string root, string relative, byte[]? bytes)
    {
        var path = Safe(root, relative);
        if (bytes == null)
        {
            File.Delete(path);
            PruneEmptyDirectories(root, Path.GetDirectoryName(path));
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".env-" + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temp, bytes); File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }

    private static void PruneEmptyDirectories(string root, string? directory)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            rootFull,
            Path.Combine(rootFull, "agentenv"),
            Path.Combine(rootFull, "agentenv", "specs"),
            Path.Combine(rootFull, "agentenv", "tools"),
            Path.Combine(rootFull, "agentenv", "workspace"),
            Path.Combine(rootFull, "agentenv", ".deployment-state")
        };
        var current = directory == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        while (!string.IsNullOrEmpty(current) &&
               current.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
               !keep.Contains(current))
        {
            try
            {
                if (!Directory.Exists(current)) break;
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) break;
                if (Directory.EnumerateFileSystemEntries(current).Any()) break;
                Directory.Delete(current, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }
            current = Path.GetDirectoryName(current);
        }
    }
}
