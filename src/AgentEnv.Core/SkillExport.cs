using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace AgentEnv;

internal static partial class PortableEngine
{
    // Called under apply.lock. Only the installer resolves destinations from the approved selection.
    private static async Task<ToolSetupResult> RunSkillExportAsync(string root, string script, ToolSetupPlan setup, string[] targets)
    {
        var work = Safe(root, $"agentenv/workspace/skill-export-{Guid.NewGuid():N}");
        var output = Path.Combine(work, "output");
        Directory.CreateDirectory(output);
        try
        {
            var result = await PythonToolSetup.RunAsync(root, script, setup, output).ConfigureAwait(false);
            if (!result.Ok) return result;
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            CopyTree(root, output, "skills", files);
            var skills = files.GroupBy(pair => pair.Key.Split('/')[1], StringComparer.OrdinalIgnoreCase).ToArray();
            if (skills.Length == 0 || skills.Any(g => !RegexToolId(g.Key) || g.Any(f => !f.Key.StartsWith($"skills/{g.Key}/", StringComparison.Ordinal)) ||
                !files.TryGetValue($"skills/{g.Key}/SKILL.md", out var entry) || entry.Length == 0))
                return new(setup.Id, false, "技能输出为空或缺少有效的 <id>/SKILL.md。", null);

            int added = 0, kept = 0;
            foreach (var target in targets)
            foreach (var skill in skills)
            {
                var dest = Safe(root, $"{target}/{skill.Key}");
                if (Directory.Exists(dest) || File.Exists(dest)) { kept++; continue; }
                // Publish a complete skill at once. Never merge into an existing user directory.
                var stage = Path.Combine(work, Guid.NewGuid().ToString("N"));
                var prefix = $"skills/{skill.Key}/";
                foreach (var (name, bytes) in skill)
                {
                    var path = Safe(stage, name[prefix.Length..]);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, bytes);
                }
                Directory.CreateDirectory(Safe(root, target));
                Directory.Move(stage, dest);
                added++;
            }
            return result with { Message = $"初始化完成。新增技能 {added} 个，保留同名项 {kept} 个。" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(setup.Id, false, $"技能分发失败，已完成的技能会保留，可重试。{ex.Message}", null);
        }
        finally { Directory.Delete(work, recursive: true); }
    }
}
