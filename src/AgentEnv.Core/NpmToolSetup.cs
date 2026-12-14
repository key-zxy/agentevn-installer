using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AgentEnv;

internal static class NpmToolSetup
{
    internal static async Task<ToolSetupResult> RunAsync(string root, string packageLock, ToolSetupPlan setup,
        CapabilityDependency evidence)
    {
        ToolSetupResult Fail(string text) => new(setup.Id, false, text, null);
        if (!OperatingSystem.IsWindows()) return Fail("此安装器的 npm 初始化仅支持 Windows。");
        var package = Path.GetDirectoryName(packageLock)!;
        var user = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var packageJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(package, "package.json")));
        var engines = (packageJson as System.Text.Json.Nodes.JsonObject)?["engines"] as System.Text.Json.Nodes.JsonObject;
        var nodeRequirement = engines?["node"]?.ToString();
        Version? minimum = null;
        if (nodeRequirement != null && (!nodeRequirement.StartsWith(">=", StringComparison.Ordinal) ||
            !Version.TryParse(nodeRequirement[2..].Trim(), out minimum)))
            return Fail("目前 npm 初始化只支持简单的 Node.js 最低版本声明（例如 >=22.20.0）。");

        string? node = null, npm = null;
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(s => s.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Concat(new[] { Path.Combine(program, "nodejs"), Path.Combine(user, "Programs", "nodejs", "v22.20.0") });
        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (dir.StartsWith(@"\\", StringComparison.Ordinal) ||
                dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            var full = Path.GetFullPath(dir);
            var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (full.Equals(project, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var executable = Path.Combine(full, "node.exe");
            var cli = Path.Combine(full, "node_modules", "npm", "bin", "npm-cli.js");
            if (!File.Exists(executable) || !File.Exists(cli)) continue;
            var productVersion = FileVersionInfo.GetVersionInfo(executable).ProductVersion;
            var match = System.Text.RegularExpressions.Regex.Match(productVersion ?? "", @"\d+\.\d+\.\d+");
            if (!match.Success || !Version.TryParse(match.Value, out var version) || minimum != null && version < minimum) continue;
            node = executable;
            npm = cli;
            break;
        }
        if (node == null || npm == null) return Fail("未找到符合要求且包含 npm 的 Node.js。请先通过公司允许的方式安装 Node.js " +
            (nodeRequirement ?? "") + "，重开部署器后重试。");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        async Task<(int Code, string Detail, string Output)> Run(params string[] args)
        {
            var info = new ProcessStartInfo(node) { WorkingDirectory = package, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            // An ambient Node preload must not change which program runs.
            info.Environment.Remove("NODE_OPTIONS");
            info.Environment.Remove("NODE_PATH");
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 Node.js。");
            var stdout = PortableEngine.ReadSetupErrorAsync(process.StandardOutput, timeout.Token);
            var stderr = PortableEngine.ReadSetupErrorAsync(process.StandardError, timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return (process.ExitCode, await stderr.ConfigureAwait(false), await stdout.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                throw;
            }
        }

        try
        {
            var ready = DependencyVersions.Read(root, evidence) != null;
            if (!ready)
            {
                // Only this install uses the project-local cache. Leave the user's npm config alone.
                const string cacheRelative = "agentenv/workspace/npm-cache";
                string cache;
                try
                {
                    cache = PortableEngine.Safe(root, cacheRelative);
                    Directory.CreateDirectory(cache);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Fail($"不能使用项目的 npm 缓存 {cacheRelative}。{ex.Message}");
                }
                var install = await Run(npm, "ci", "--omit=dev", "--ignore-scripts", "--no-audit", "--no-fund",
                    "--cache=" + cache, "--registry=" + setup.Registry).ConfigureAwait(false);
                if (install.Code != 0) return Fail($"npm 依赖安装失败（npm 退出码 {install.Code}）。{install.Detail}");
            }
            if (DependencyVersions.Read(root, evidence) is not { } installed)
                return Fail("npm 没有生成符合锁文件的依赖；未标记为安装完成。");
            var verify = await Run(PortableEngine.Safe(root, setup.VerifyScript!), "--version").ConfigureAwait(false);
            if (verify.Code != 0) return Fail($"依赖已写入，但 CLI 验收失败（退出码 {verify.Code}）。{verify.Detail}");
            if (!string.Equals(verify.Output, installed, StringComparison.Ordinal))
                return Fail($"CLI 未返回预期版本 {installed}；未标记为安装完成。");
            return new(setup.Id, true, ready ? $"已复用通过检查的 npm 依赖（{installed}）。" :
                $"npm 依赖已安装并通过 CLI 验收（{installed}）。", setup.FollowUp);
        }
        catch (OperationCanceledException) { return Fail("npm 初始化超过 8 分钟。请检查镜像连通性后重试。"); }
        catch (System.ComponentModel.Win32Exception ex) { return Fail($"无法启动 Node.js。{ex.Message}"); }
    }
}
