using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AgentEnv;

internal static class PythonToolSetup
{
    internal static async Task<ToolSetupResult> RunAsync(string root, string script, ToolSetupPlan setup, string? skillOutput = null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        try
        {
            if (!OperatingSystem.IsWindows()) throw new InvalidDataException("此 Python 初始化入口需要 Windows。");
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local)) throw new InvalidDataException("无法定位 Windows 用户目录。");
            var python = await FindAsync(local, setup.PythonRuntime, root, limit.Token).ConfigureAwait(false);
            if (python is null)
            {
                if (setup.PythonRuntime is not { } runtime)
                    throw new InvalidDataException("找不到 Python 3.10+ 和 pip。请先安装受支持的 Python。");
                python = await InstallAsync(root, local, runtime, limit.Token).ConfigureAwait(false);
            }
            var (code, error) = await ExecuteAsync(python,
                new[] { "-I", "-B", "-X", "utf8", "-u", script }.Concat(setup.Arguments), root, limit.Token, interactive: true, skillOutput: skillOutput).ConfigureAwait(false);
            if (code == 0) return new(setup.Id, true, "初始化完成。", setup.FollowUp);
            var detail = string.IsNullOrWhiteSpace(error)
                ? $"Python 初始化失败（退出码 {code}）。"
                : $"{error.Trim()}（退出码 {code}）";
            return new(setup.Id, false, detail, null);
        }
        catch (OperationCanceledException)
        {
            return new(setup.Id, false, "Python 初始化超过 8 分钟。请检查网络或系统安装状态后重试。", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or HttpRequestException)
        {
            return new(setup.Id, false, ex.Message, null);
        }
    }

    private static string RuntimeDir(string local, string version) =>
        Path.Combine(local, "AgentEnv", "runtimes", "Python", version);

    private static IEnumerable<string> PythonCandidates(string local, PythonRuntimePlan? runtime)
    {
        if (!OperatingSystem.IsWindows()) yield break;
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = raw.Trim().Trim('"');
            if (Path.IsPathFullyQualified(dir))
            {
                yield return Path.Combine(dir, "python.exe");
                yield return Path.Combine(dir, "python3.exe");
            }
        }
        var programPath = Path.Combine(local, "Programs", "Python");
        var dirs = Directory.Exists(programPath) ? Directory.GetDirectories(programPath, "Python*") : [];
        foreach (var path in dirs.OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
            yield return Path.Combine(path, "python.exe");
        if (runtime is not null) yield return Path.Combine(RuntimeDir(local, runtime.Version), "python.exe");
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var core = hive.OpenSubKey(@"SOFTWARE\Python\PythonCore");
            if (core is null) continue;
            foreach (var version in core.GetSubKeyNames().OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
            {
                using var install = core.OpenSubKey(version + @"\InstallPath");
                if (install?.GetValue("ExecutablePath") is string executable && Path.IsPathFullyQualified(executable))
                    yield return executable;
                else if (install?.GetValue(null) is string path && Path.IsPathFullyQualified(path))
                    yield return Path.Combine(path, "python.exe");
            }
        }
    }

    private static async Task<string?> FindAsync(string local, PythonRuntimePlan? runtime, string root, CancellationToken token)
    {
        foreach (var file in PythonCandidates(local, runtime).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(file) || file.StartsWith(@"\\", StringComparison.Ordinal) ||
                file.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) ||
                file.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            if (await HasPipAsync(file, root, token).ConfigureAwait(false)) return file;
        }
        return null;
    }

    private static async Task<bool> HasPipAsync(string executable, string root, CancellationToken token) =>
        (await ExecuteAsync(executable, ["-I", "-B", "-c",
            "import sys,importlib.util; sys.exit(0 if sys.version_info >= (3,10) and importlib.util.find_spec('pip') else 1)"],
            root, token).ConfigureAwait(false)).Code == 0;

    private static async Task<string> InstallAsync(string root, string local, PythonRuntimePlan runtime, CancellationToken token)
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new InvalidDataException("自动安装 Python 仅支持 Windows x64。请先准备可用的 Python 3.10+ 和 pip。");
        var projectStage = $"agentenv/workspace/.agentenv-python-{Guid.NewGuid():N}";
        var folder = PortableEngine.Safe(root, projectStage);
        Directory.CreateDirectory(folder);
        var installer = PortableEngine.Safe(root, projectStage + "/python-installer.exe");
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
            using var response = await http.GetAsync(runtime.Url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            const int max = 90_000_000;
            if (response.Content.Headers.ContentLength is > max) throw new InvalidDataException("Python 安装包超出大小限制。");
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int n, total = 0;
                while ((n = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
                {
                    if ((total += n) > max) throw new InvalidDataException("Python 安装包超出大小限制。");
                    await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                }
            }
            using (var input = File.OpenRead(installer))
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(input)), runtime.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Python 安装包校验失败，没有运行。");
            var target = PortableEngine.Safe(local, $"AgentEnv/runtimes/Python/{runtime.Version}");
            var (code, error) = await ExecuteAsync(installer, ["/quiet", "InstallAllUsers=0", "Include_launcher=0",
                "PrependPath=0", "Shortcuts=0", "Include_pip=1", "Include_test=0", $"TargetDir={target}"],
                root, token).ConfigureAwait(false);
            if (code != 0) throw new IOException($"Python 用户级安装退出码 {code}。{error}");
            var exe = Path.Combine(target, "python.exe");
            if (!File.Exists(exe) || !await HasPipAsync(exe, root, token).ConfigureAwait(false))
                throw new IOException("Python 安装后未找到可用的 Python 和 pip。");
            return exe;
        }
        finally
        {
            try
            {
                File.Delete(PortableEngine.Safe(root, projectStage + "/python-installer.exe"));
                Directory.Delete(PortableEngine.Safe(root, projectStage));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<(int Code, string Error)> ExecuteAsync(string file, IEnumerable<string> args, string root, CancellationToken token, bool interactive = false, string? skillOutput = null)
    {
        var forwardIo = interactive && PortableEngine.IsInteractiveHost;
        var info = new ProcessStartInfo(file) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = forwardIo,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8 };
        info.Environment.Remove("PYTHONPATH");
        info.Environment.Remove("PYTHONHOME");
        if (skillOutput != null) info.Environment["AGENTENV_SKILLS_OUTPUT"] = skillOutput;
        else info.Environment.Remove("AGENTENV_SKILLS_OUTPUT");
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        if (forwardIo) info.Environment["PYTHONUNBUFFERED"] = "1";
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException($"无法启动 {Path.GetFileName(file)}。");
        var output = forwardIo
            ? ForwardPromptsAsync(process.StandardOutput, token)
            : process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
        var error = PortableEngine.ReadSetupErrorAsync(process.StandardError, token);
        if (forwardIo && Console.IsInputRedirected)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!process.HasExited)
                    {
                        var line = await Console.In.ReadLineAsync().ConfigureAwait(false);
                        if (line == null) break;
                        await process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                        await process.StandardInput.FlushAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            });
        }
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await output.ConfigureAwait(false);
            return (process.ExitCode, await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    private static async Task ForwardPromptsAsync(StreamReader reader, CancellationToken token)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line == null) break;
            if (PortableEngine.TryParsePrompt(line) != null)
            {
                Console.Error.WriteLine(line);
                Console.Error.Flush();
            }
        }
    }
}
