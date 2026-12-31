using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgentEnv;

// The WPF front end never applies filesystem transactions itself.
internal static class CliBridge
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<(WirePreview Preview, string[] Log)> PreviewAsync(DeploymentPlan plan)
    {
        using var response = await InvokeAsync("plan", BuildPlanArguments(plan, "--details")).ConfigureAwait(false);
        return (Read<WirePreview>(response, "preview"), Read<string[]>(response, "log"));
    }

    internal static async Task<WireApply> ApplyAsync(DeploymentPlan plan, string previewId, IEnumerable<string> paths)
    {
        var args = BuildPlanArguments(plan, "--plan-id", previewId);
        foreach (string path in paths) args.AddRange(new[] { "--override", path });
        using var response = await InvokeAsync("apply", args).ConfigureAwait(false);
        return Read<WireApply>(response, "result");
    }

    internal static async Task<EnvironmentReport> DoctorAsync(string root, string? source, string? role, string[] clients)
    {
        var args = new List<string> { "--root", root };
        if (source != null) args.AddRange(new[] { "--source", source });
        if (role != null) args.AddRange(new[] { "--role", role });
        foreach (var client in clients) args.AddRange(new[] { "--client", client });
        using var response = await InvokeAsync("doctor", args).ConfigureAwait(false);
        return Read<EnvironmentReport>(response, "report");
    }

    internal static async Task<McpHealthReport> CheckMcpAsync(DeploymentPlan plan)
    {
        var args = new List<string> { "--root", plan.Root, "--role", plan.Role };
        if (plan.EnvironmentSource != null) args.AddRange(new[] { "--source", plan.EnvironmentSource });
        if (plan.OptionalMcp.Length == 0) args.Add("--no-optional-mcp");
        else foreach (var id in plan.OptionalMcp) args.AddRange(new[] { "--mcp", id });
        using var doc = await InvokeAsync("mcp-check", args).ConfigureAwait(false);
        return Read<McpHealthReport>(doc, "report");
    }

    internal static Task<ToolSetupResult> SetupToolAsync(string root, ToolSetupPlan step) =>
        SetupToolAsync(root, step, onPrompt: null, bindInput: null, CancellationToken.None);

    internal static async Task<ToolSetupResult> SetupToolAsync(
        string root, ToolSetupPlan step,
        Action<ToolSetupPrompt>? onPrompt,
        Action<Action<string>?>? bindInput,
        CancellationToken token)
    {
        var worker = Worker.Value;
        var info = new ProcessStartInfo(worker)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = App.OriginDirectory
        };
        info.Environment["AGENTENV_INTERACTIVE"] = "1";
        foreach (var arg in new[] { "setup-tool", "--json", "--root", root, "--tool", step.Id, "--setup-id", step.SetupId })
            info.ArgumentList.Add(arg);

        using var proc = Process.Start(info) ?? throw new Win32Exception("无法启动安装核心。");
        var stdinLock = new object();
        bindInput?.Invoke(text =>
        {
            lock (stdinLock)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.StandardInput.WriteLine(text);
                        proc.StandardInput.Flush();
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            }
        });
        using var cancelReg = token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        });
        try
        {
            var outputTask = proc.StandardOutput.ReadToEndAsync();
            var stderrLines = new List<string>();
            var errorTask = Task.Run(async () =>
            {
                while (true)
                {
                    var line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (PortableEngine.TryParsePrompt(line) is { } prompt)
                        onPrompt?.Invoke(prompt);
                    else if (!string.IsNullOrWhiteSpace(line))
                        stderrLines.Add(line);
                }
            });
            await proc.WaitForExitAsync().ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return new(step.Id, false, "已取消并跳过。", null);

            var text = await outputTask.ConfigureAwait(false);
            var stderr = string.Join(Environment.NewLine, stderrLines);
            using var doc = ParseResponse("setup-tool", proc.ExitCode, text, stderr);
            return Read<ToolSetupResult>(doc, "outcome");
        }
        finally
        {
            bindInput?.Invoke(null);
        }
    }

    internal static async Task<ToolProbePlan> DescribeToolProbesAsync(DeploymentPlan plan, string tool)
    {
        using var doc = await InvokeAsync("check-tool", new() { "--root", plan.Root, "--role", plan.Role, "--tool", tool }).ConfigureAwait(false);
        return Read<ToolProbePlan>(doc, "probes");
    }

    internal static async Task<ToolProbeResult[]> RunToolProbesAsync(DeploymentPlan plan, ToolProbePlan probe)
    {
        using var doc = await InvokeAsync("check-tool", new() { "--root", plan.Root, "--role", plan.Role,
            "--tool", probe.Tool, "--probe-id", probe.ProbeId }).ConfigureAwait(false);
        return Read<ToolProbeResult[]>(doc, "results");
    }

    internal static PortableTransaction ToUiTransaction(WirePreview preview)
    {
        var conflicts = preview.ConflictDetails ?? Array.Empty<FileEdit>();
        var edits = new List<FileEdit>(preview.Changes.Length);
        foreach (var change in preview.Changes)
        {
            // Nonconflicting bytes are not needed to review the list of changes.
            edits.Add(new FileEdit(change.Path,
                change.Action == "create" ? null : Array.Empty<byte>(),
                change.Action == "remove" ? null : Array.Empty<byte>()));
        }
        return new(preview.Root, edits, conflicts)
        {
            OnlineMcp = preview.OnlineMcp, McpOverrides = preview.McpOverrides, ToolSetups = preview.ToolSetups, Manual = preview.Manual, Recoveries = preview.Recoveries, Inventory = preview.Inventory ?? [], CapabilityChanges = preview.CapabilityChanges ?? [], SkillSummary = preview.SkillSummary
        };
    }

    private static List<string> BuildPlanArguments(DeploymentPlan plan, params string[] tail)
    {
        var args = new List<string> { "--root", plan.Root, "--role", plan.Role };
        foreach (var tool in plan.Tools) args.AddRange(new[] { "--client", tool });
        void AddSelection(string option, string clear, string[] selected)
        {
            if (selected.Length == 0) args.Add(clear);
            else foreach (var item in selected) args.AddRange(new[] { option, item });
        }
        AddSelection("--skill", "--no-optional-skills", plan.Skills);
        AddSelection("--tool", "--no-optional-tools", plan.OptionalTools);
        AddSelection("--mcp", "--no-optional-mcp", plan.OptionalMcp);
        if (plan.EnvironmentSource != null) args.AddRange(new[] { "--source", plan.EnvironmentSource });
        foreach (var key in plan.OverrideMcp) args.AddRange(new[] { "--override-mcp", key });
        args.AddRange(tail);
        return args;
    }

    private static T Read<T>(JsonDocument doc, string field) =>
        doc.RootElement.TryGetProperty(field, out var element) && element.Deserialize<T>(Json) is { } value
            ? value : throw new InvalidDataException("无法读取安装核心的结构化结果。");

    private static readonly Lazy<string> Worker = new(ExtractWorker);
    private static Action? _cleanupWorker;

    internal static void CleanupWorker() => _cleanupWorker?.Invoke();

    private static string ExtractWorker()
    {
        using var embedded = typeof(CliBridge).Assembly.GetManifestResourceStream("AgentEnv.EmbeddedWorker.exe")
            ?? throw new FileNotFoundException("此构建没有内置 CLI。请用 build.ps1 生成可运行的安装器。");

        var installerDirectory = App.OriginDirectory;
        var relative = $"workspace/.agentenv-worker-{Guid.NewGuid():N}";
        var workerOwned = false;
        var outputOwned = false;
        void Clean()
        {
            if (!workerOwned) return;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    var folder = PortableEngine.Safe(installerDirectory, relative);
                    if (!Directory.Exists(folder)) return;
                    if (outputOwned) File.Delete(PortableEngine.Safe(installerDirectory, relative + "/agentenv.exe"));
                    Directory.Delete(folder); // Non-recursive: never remove other workspace contents.
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 4) System.Threading.Thread.Sleep(40 * (attempt + 1));
                }
            }
        }
        try
        {
            var workspace = PortableEngine.Safe(installerDirectory, "workspace");
            Directory.CreateDirectory(workspace);
            var folder = PortableEngine.Safe(installerDirectory, relative);
            if (Directory.Exists(folder) || File.Exists(folder))
                throw new IOException("安装器工作子目录已存在，请重新打开安装器再试。");
            Directory.CreateDirectory(folder);
            workerOwned = true;
            var executable = PortableEngine.Safe(installerDirectory, relative + "/agentenv.exe");
            using (var output = new FileStream(executable, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                outputOwned = true;
                embedded.CopyTo(output);
            }
            _cleanupWorker = Clean;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupWorker();
            return executable;
        }
        catch (UnauthorizedAccessException ex)
        {
            Clean();
            throw new UnauthorizedAccessException($"无法写入安装器同级的 workspace：{ex.Message}。请确认该项目允许当前用户写入，或联系管理员。", ex);
        }
        catch { Clean(); throw; }
    }

    private static async Task<JsonDocument> InvokeAsync(string command, List<string> args)
    {
        var worker = Worker.Value;
        var info = new ProcessStartInfo(worker)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = App.OriginDirectory
        };
        info.ArgumentList.Add(command);
        info.ArgumentList.Add("--json");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var proc = Process.Start(info) ?? throw new Win32Exception("无法启动安装核心。");
        var output = proc.StandardOutput.ReadToEndAsync();
        var error = proc.StandardError.ReadToEndAsync();
        // Do not terminate an in-flight apply from the UI: the CLI owns the rollback boundary.
        await proc.WaitForExitAsync().ConfigureAwait(false);
        var text = await output.ConfigureAwait(false);
        var stderr = await error.ConfigureAwait(false);
        return ParseResponse(command, proc.ExitCode, text, stderr);
    }

    private static JsonDocument ParseResponse(string command, int exitCode, string text, string stderr)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException ex)
        {
            throw new InvalidDataException(string.IsNullOrWhiteSpace(stderr) ? "安装核心未返回有效结果。" : stderr.Trim(), ex);
        }
        if (!doc.RootElement.TryGetProperty("protocolVersion", out var version) ||
            !version.TryGetInt32(out var revision) || revision != 1)
        {
            doc.Dispose();
            throw new InvalidDataException("安装器的内置 CLI 协议版本不匹配，请重新构建或替换安装器。");
        }
        if (exitCode != 0 && !(command == "apply" && exitCode == 2) &&
            !(command == "mcp-check" && exitCode == 1 && doc.RootElement.TryGetProperty("report", out _)) &&
            !(command == "setup-tool" && exitCode == 1 && doc.RootElement.TryGetProperty("outcome", out _)))
        {
            var message = doc.RootElement.TryGetProperty("error", out var failure)
                ? failure.GetString() : $"安装核心退出码：{exitCode}。";
            doc.Dispose();
            throw new InvalidOperationException(message);
        }
        return doc;
    }
}