using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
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
            OnlineMcp = preview.OnlineMcp, Manual = preview.Manual, Recoveries = preview.Recoveries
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
        args.AddRange(tail);
        return args;
    }

    private static T Read<T>(JsonDocument doc, string field) =>
        doc.RootElement.TryGetProperty(field, out var element) && element.Deserialize<T>(Json) is { } value
            ? value : throw new InvalidDataException("无法读取安装核心的结构化结果。");

    private static readonly Lazy<string> Worker = new(ExtractWorker);

    private static string ExtractWorker()
    {
        using var embedded = typeof(CliBridge).Assembly.GetManifestResourceStream("AgentEnv.EmbeddedWorker.exe")
            ?? throw new FileNotFoundException("此构建没有内置 CLI。请用 build.ps1 生成可运行的安装器。");

        var folder = Directory.CreateTempSubdirectory("agentenv-worker-").FullName;
        var executable = Path.Combine(folder, "agentenv.exe");
        void Clean()
        {
            try { File.Delete(executable); Directory.Delete(folder); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try
        {
            using var output = new FileStream(executable, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            embedded.CopyTo(output);
        }
        catch { Clean(); throw; }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Clean();
        return executable;
    }

    private static async Task<JsonDocument> InvokeAsync(string command, List<string> args)
    {
        var worker = Worker.Value;
        var info = new ProcessStartInfo(worker)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory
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
        if (proc.ExitCode != 0 && !(command == "apply" && proc.ExitCode == 2))
        {
            var message = doc.RootElement.TryGetProperty("error", out var failure)
                ? failure.GetString() : $"安装核心退出码：{proc.ExitCode}。";
            doc.Dispose();
            throw new InvalidOperationException(message);
        }
        return doc;
    }
}