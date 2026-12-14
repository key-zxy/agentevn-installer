using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AgentEnv;

internal sealed record ProbeDeclaration(string Runner, string Entry, int TimeoutMs)
{
    internal static ProbeDeclaration Read(JsonNode? value, string id)
    {
        if (value is not JsonObject obj || obj.Any(p => p.Key is not ("runner" or "entry" or "timeoutMs")))
            throw new InvalidDataException($"{id} 的 probe 只接受 runner、entry、timeoutMs。");
        var runner = CapabilityDependency.Field(obj, "runner", id, 12);
        var entry = CapabilityDependency.Field(obj, "entry", id, 160);
        var extension = runner switch { "python" => ".py", "node" => ".cjs", _ => null };
        if (extension == null || entry == null || !entry.StartsWith("checks/", StringComparison.Ordinal) ||
            !entry.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
            entry.Split('/').Any(p => !Regex.IsMatch(p, @"\A[a-zA-Z0-9_-][a-zA-Z0-9_.-]*\z") || p.EndsWith('.')))
            throw new InvalidDataException($"{id} 的 probe 必须指向工具 checks/ 下的 Python .py 或 Node .cjs 脚本。");
        var timeout = 5000;
        if (obj.ContainsKey("timeoutMs") &&
            (obj["timeoutMs"] is not JsonValue number || !number.TryGetValue(out timeout) || timeout is < 250 or > 8000))
            throw new InvalidDataException($"{id} 的 probe.timeoutMs 必须是 250–8000 的整数。");
        return new(runner!, entry, timeout);
    }
}

internal sealed record ToolProbeEntry(string Name, string? Requirement, string Runner, string Path, int TimeoutMs);
internal sealed record ToolProbePlan(string Tool, string ProbeId, ToolProbeEntry[] Entries);
internal sealed record ToolProbeResult(string Name, string Status, string? Version, bool? Satisfies, string? Detail);

internal static partial class PortableEngine
{
    private sealed record ProbeInput(ToolProbeEntry Entry, byte[] Program);
    private sealed record ProbePayload(ToolProbePlan Plan, ProbeInput[] Inputs);
    private static ProbePayload GetProbePayload(string root, string role, string tool)
    {
        if (SharedEnvironment.IsNetworkPath(root))
            throw new InvalidDataException("自定义探针仅支持可信本地项目，不允许共享目录。");
        for (DirectoryInfo? current = new DirectoryInfo(root); current != null; current = current.Parent)
            if (current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("自定义探针不允许通过目录联接或符号链接访问项目。");
        if (!RegexToolId(tool)) throw new InvalidDataException("无效的工具 ID。");
        var required = RequiredToolUnits(root, role);
        var optional = OptionalToolUnits(root, role);
        CheckDistinct(required, optional, "Tool");
        if (!required.TryGetValue(tool, out var directory) && !optional.TryGetValue(tool, out directory))
            throw new InvalidDataException($"岗位没有工具：{tool}。");
        var prefix = Rel(root, directory) + "/";
        var metadata = ReadProbeBytes(Safe(root, prefix + "tool.json"));
        var model = JsonNode.Parse(Text(metadata)) as JsonObject ?? throw new InvalidDataException("工具清单无效。");
        var dependencies = CapabilityDependency.Read(model, tool, model["setup"] != null, allowProbe: true);
        var inputs = dependencies.Where(d => d.Probe != null).Select(d =>
        {
            var spec = d.Probe!;
            var path = prefix + spec.Entry;
            return new ProbeInput(new(d.Name, d.Version, spec.Runner, path, spec.TimeoutMs),
                ReadProbeBytes(Safe(root, path)));
        }).ToArray();
        var id = Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            root, role, tool, manifest = Digest(metadata),
            files = inputs.Select(item => new { item.Entry.Path, sha256 = Digest(item.Program) })
        }, Json));
        return new(new(tool, id, inputs.Select(i => i.Entry).ToArray()), inputs);
    }

    private static byte[] ReadProbeBytes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > 128 * 1024) throw new InvalidDataException("探针脚本和工具清单必须小于 128 KiB。");
        var result = new byte[(int)file.Length];
        file.ReadExactly(result);
        return result;
    }

    internal static ToolProbePlan DescribeToolProbes(string root, string role, string tool) =>
        GetProbePayload(root, role, tool).Plan;

    internal static async Task<ToolProbeResult[]> RunToolProbesAsync(string root, string role, string tool, string approved)
    {
        var payload = GetProbePayload(root, role, tool);
        if (!string.Equals(approved, payload.Plan.ProbeId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("探针脚本或工具配置已变化，请重新查看确认。");
        using var slots = new SemaphoreSlim(4);
        return await Task.WhenAll(payload.Inputs.Select(async input =>
        {
            await slots.WaitAsync().ConfigureAwait(false);
            try { return await RunProbeAsync(root, input).ConfigureAwait(false); }
            finally { slots.Release(); }
        })).ConfigureAwait(false);
    }

    private static string? ProbeRuntime(string root, string runner)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var executable = runner == "python" ? "python.exe" : "node.exe";
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var extras = runner == "python" ? new[] { Path.Combine(local, "Programs", "Python", "Python313") } :
            new[] { Path.Combine(program, "nodejs") };
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Concat(extras))
        {
            var dir = raw.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir) || SharedEnvironment.IsNetworkPath(dir) ||
                dir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(p => p.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase))) continue;
            var full = Path.GetFullPath(Path.Combine(dir, executable));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                return full;
        }
        return null;
    }

    private static async Task<ToolProbeResult> RunProbeAsync(string root, ProbeInput input)
    {
        var entry = input.Entry;
        ToolProbeResult Unknown(string message) => new(entry.Name, "unknown", null, null, message);
        try
        {
            var executable = ProbeRuntime(root, entry.Runner);
            if (executable == null) return Unknown("找不到已安装的解释器；检测不会安装解释器。");
            var info = new ProcessStartInfo(executable)
            {
                WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false, true)
            };
            info.Environment.Remove("NODE_OPTIONS");
            info.Environment.Remove("NODE_PATH");
            info.Environment["AGENTENV_PROJECT_ROOT"] = root;
            info.Environment["AGENTENV_PROBE_PATH"] = Safe(root, entry.Path);
            if (entry.Runner == "python")
            {
                info.Environment["PYTHONIOENCODING"] = "utf-8";
                info.ArgumentList.Add("-I");
                info.ArgumentList.Add("-B");
                info.ArgumentList.Add("-X");
                info.ArgumentList.Add("utf8");
            }
            else info.ArgumentList.Add("--input-type=commonjs");
            info.ArgumentList.Add("-");
            using var process = Process.Start(info) ?? throw new InvalidOperationException("探针启动失败。");
            using var timeout = new CancellationTokenSource(entry.TimeoutMs);
            try
            {
                var stdout = ReadProbeOutputAsync(process.StandardOutput, timeout.Token);
                var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                var stdin = Feed();
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr, stdin).ConfigureAwait(false);
                if (process.ExitCode != 0) return Unknown($"探针退出码 {process.ExitCode}，无法检测。");
                if (await stdout.ConfigureAwait(false) is not { } output)
                    return Unknown("探针输出超过 8192 字符。");
                if (JsonNode.Parse(output) is not JsonObject result || result.Any(p => p.Key is not ("status" or "version" or "detail")))
                    return Unknown("探针须输出一个符合协议的 JSON 对象。");
                var status = CapabilityDependency.Field(result, "status", entry.Name, 12);
                var version = CapabilityDependency.Field(result, "version", entry.Name, 80);
                var detail = CapabilityDependency.Field(result, "detail", entry.Name, 240);
                if (status is not ("installed" or "missing" or "unknown") ||
                    (status != "installed" && version != null) ||
                    (version != null && !Regex.IsMatch(version, @"\A[0-9A-Za-z][0-9A-Za-z.+_-]{0,79}\z")))
                    return Unknown("探针返回了无效的状态或版本。");
                return new(entry.Name, status, version, status switch
                {
                    "missing" => false,
                    "installed" => MeetsRequirement(version, entry.Requirement),
                    _ => null
                }, detail);

                async Task Feed()
                {
                    try { await process.StandardInput.BaseStream.WriteAsync(input.Program, timeout.Token).ConfigureAwait(false); }
                    finally { process.StandardInput.Close(); }
                }
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                return Unknown("探针超时，无法检测。");
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException
            or Win32Exception or ArgumentException or InvalidOperationException)
        {
            return Unknown("探针无法运行，或未返回有效的 UTF-8 JSON。");
        }
    }

    private static bool? MeetsRequirement(string? version, string? requirement)
    {
        if (requirement == null) return true;
        if (version == null) return null;
        if (!requirement.StartsWith(">=", StringComparison.Ordinal))
            return string.Equals(version, requirement, StringComparison.OrdinalIgnoreCase);
        static Version? Numeric(string value)
        {
            if (!Version.TryParse(value, out var v)) return null;
            return new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }
        return Numeric(version) is { } actual && Numeric(requirement[2..].Trim()) is { } min ? actual >= min : null;
    }

    private static async Task<string?> ReadProbeOutputAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var chunk = new char[1024];
        var excessive = false;
        int size;
        while ((size = await reader.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (!excessive && text.Length + size <= 8192) text.Append(chunk, 0, size);
            else excessive = true;
        }
        return excessive ? null : text.ToString();
    }
}
