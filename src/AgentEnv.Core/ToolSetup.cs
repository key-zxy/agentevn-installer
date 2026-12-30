using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AgentEnv;

internal sealed record ToolSetupPlan(string Id, string Label, string Script, string[] Arguments,
    string[] Writes, string SetupId, string? FollowUp, string? Description = null, string Kind = "powershell",
    PythonRuntimePlan? PythonRuntime = null, string[]? RequiresFiles = null, string? Registry = null, string? VerifyScript = null,
    string[]? SkillTargets = null);
internal sealed record PythonRuntimePlan(string Version, string Url, string Sha256);
internal sealed record ToolSetupResult(string Id, bool Ok, string Message, string? FollowUp);
internal sealed record ToolSetupPromptOption(string Id, string Label);
internal sealed record ToolSetupPromptField(string Id, string Label, string? Placeholder = null, bool Secret = false, string? DefaultValue = null);
internal sealed record ToolSetupPrompt(string Type, string? Title = null, string? Url = null, string? Hint = null,
    string? InputPlaceholder = null, bool AutoOpen = true,
    ToolSetupPromptOption[]? Options = null, ToolSetupPromptField[]? Fields = null, string? SubmitLabel = null);

internal static partial class PortableEngine
{
    private static ToolSetupPlan[] DescribeToolSetups(Dictionary<string, byte[]> generated, IEnumerable<string> tools, IEnumerable<string> skillRoots)
    {
        var items = new List<ToolSetupPlan>();
        foreach (var id in tools.Order(StringComparer.Ordinal))
        {
            var prefix = $"agentenv/tools/{id}/";
            var files = generated.Where(x => x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(x => x.Key, x => Digest(x.Value), StringComparer.OrdinalIgnoreCase);
            var item = ParseSetup(id, generated[prefix + "tool.json"], files, skillRoots);
            if (item != null) items.Add(item);
        }
        return items.ToArray();
    }

    private static ToolSetupPlan? ParseSetup(string id, byte[] metadata, IDictionary<string, string> files, IEnumerable<string> skillRoots)
    {
        if (!RegexToolId(id)) throw new InvalidDataException("无效的 Tool ID。");
        if (JsonNode.Parse(Text(metadata)) is not JsonObject tool) throw new InvalidDataException($"无效的 Tool 清单：{id}。");
        if (!tool.ContainsKey("setup"))
        {
            _ = CapabilityDependency.Read(tool, id, allowProbe: true);
            return null;
        }
        if (tool["setup"] is not JsonObject setup ||
            setup.Any(k => k.Key is not ("kind" or "script" or "arguments" or "writes" or "label" or "followUp" or "description" or "runtime" or "requiresFiles" or "registry" or "verifyScript" or "exportsSkills")) ||
            (string?)setup["kind"] is not ("powershell" or "python" or "npm"))
            throw new InvalidDataException($"Tool {id} 的 setup 需要声明 powershell、python 或 npm 类型。");
        var kind = (string)setup["kind"]!;
        var dependencies = CapabilityDependency.Read(tool, id, hasSetup: true, allowProbe: true);
        var path = (string?)setup["script"] ?? "";
        bool Relative(string value) => value.Length is > 0 and < 260 &&
            value.Split('/').All(s => s.Length > 0 && s is not ("." or "..") &&
                s.All(c => !char.IsControl(c) && c is not ('\\' or ':' or '*' or '?' or '<' or '>' or '|' or '"')) &&
                !s.EndsWith('.') && !s.EndsWith(' '));
        var script = $"agentenv/tools/{id}/{path}";
        var extension = kind switch { "python" => ".py", "npm" => "package-lock.json", _ => ".ps1" };
        if (!Relative(path) || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || (kind == "npm" && path.Split('/').Last() != extension) || !files.ContainsKey(script))
            throw new InvalidDataException($"Tool {id} 的初始化脚本必须是随包部署的 {extension} 文件。");
        PythonRuntimePlan? python = null;
        if (setup.ContainsKey("runtime"))
        {
            if (kind != "python" || setup["runtime"] is not JsonObject runtime ||
                runtime.Any(k => k.Key is not ("version" or "url" or "sha256")) ||
                (string?)runtime["version"] is not { } version ||
                !Version.TryParse(version, out var v) || v.Major != 3 || v.Minor < 10 || v.Build < 0 || v.Revision != -1 ||
                (string?)runtime["url"] is not { } url ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                !uri.AbsolutePath.EndsWith($"/python-{version}-amd64.exe", StringComparison.Ordinal) ||
                (string?)runtime["sha256"] is not { } sha || sha.Length != 64 || !sha.All(Uri.IsHexDigit))
                throw new InvalidDataException($"Tool {id} 的 Python 安装包必须指定版本、HTTPS 地址和 SHA-256。");
            python = new(version, url, sha);
        }
        string[] Values(string key) => setup[key] is JsonArray array && array.Count <= 20
            ? array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length <= 300 && !s.Any(char.IsControl)
                ? s : throw new InvalidDataException($"Tool {id} 的 {key} 参数无效。")).ToArray()
            : throw new InvalidDataException($"Tool {id} 必须声明 {key} 数组。");
        var args = Values("arguments");
        var writes = Values("writes");
        var requires = setup.ContainsKey("requiresFiles") ? Values("requiresFiles") : Array.Empty<string>();
        if (requires.Any(x => !Relative(x))) throw new InvalidDataException($"Tool {id} 的 requiresFiles 必须是项目相对路径。");
        if (writes.Length == 0 || writes.Any(s => !Relative(s)))
            throw new InvalidDataException($"Tool {id} 必须声明预计写入的项目相对路径。");
        var registry = CapabilityDependency.Field(setup, "registry", id, 240);
        var verify = CapabilityDependency.Field(setup, "verifyScript", id, 240);
        if (kind == "npm")
        {
            var packageDir = script[..script.LastIndexOf('/')];
            if (args.Length != 0 || writes.Length != 1 || writes[0] != packageDir + "/node_modules" ||
                !files.ContainsKey(packageDir + "/package.json") ||
                dependencies.Count(d => d.Detector == "npm-lock" && d.InstalledVersionFile == script) != 1 ||
                registry == null || !Uri.TryCreate(registry, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                verify == null || !Relative(verify) || !verify.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                !files.ContainsKey(packageDir + "/" + verify))
                throw new InvalidDataException($"Tool {id} 的 npm 初始化必须声明锁文件、HTTPS 镜像、随包验收入口和唯一的 node_modules 写入目标。");
            verify = packageDir + "/" + verify;
        }
        else if (registry != null || verify != null)
            throw new InvalidDataException($"Tool {id} 仅 npm 初始化支持 registry 与 verifyScript。");
        var digest = Digest(JsonSerializer.SerializeToUtf8Bytes(files.OrderBy(x => x.Key, StringComparer.Ordinal), Json));
        string[]? targets = null;
        if (setup.ContainsKey("exportsSkills"))
        {
            if (kind != "python" || setup["exportsSkills"] is not JsonValue flag || !flag.TryGetValue<bool>(out var enabled) || !enabled)
                throw new InvalidDataException($"Tool {id} 仅 Python 初始化支持 exportsSkills: true。");
            targets = skillRoots.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            if (targets.Length == 0) throw new InvalidDataException("未选择技能目标。");
            writes = writes.Union(targets, StringComparer.OrdinalIgnoreCase).ToArray();
            digest = Digest(JsonSerializer.SerializeToUtf8Bytes(new { digest, targets }));
        }
        return new(id, (string?)setup["label"] ?? id, script, args, writes, digest, (string?)setup["followUp"], CapabilityDependency.Field(setup, "description", id, 480), kind, python, requires, registry, verify, targets);
    }

    internal const string PromptPrefix = "AGENTENV_PROMPT:";
    internal static bool IsInteractiveHost => Environment.GetEnvironmentVariable("AGENTENV_INTERACTIVE") == "1";
    private static readonly JsonSerializerOptions PromptJson = new(JsonSerializerDefaults.Web);

    internal static ToolSetupPrompt? TryParsePrompt(string? line)
    {
        if (string.IsNullOrEmpty(line) || !line.StartsWith(PromptPrefix, StringComparison.Ordinal)) return null;
        var payload = line[PromptPrefix.Length..].Trim();
        if (payload.Length is 0 or > 4096) return null;
        try
        {
            var prompt = JsonSerializer.Deserialize<ToolSetupPrompt>(payload, PromptJson);
            if (prompt == null) return null;
            if (string.Equals(prompt.Type, "clear", StringComparison.OrdinalIgnoreCase))
                return new("clear");
            if (string.Equals(prompt.Type, "choice", StringComparison.OrdinalIgnoreCase))
            {
                if (prompt.Options is not { Length: >= 1 and <= 6 } ||
                    prompt.Options.Any(o => string.IsNullOrWhiteSpace(o.Id) || o.Id.Length > 64 || o.Id.Any(char.IsControl) ||
                        string.IsNullOrWhiteSpace(o.Label) || o.Label.Length > 120))
                    return null;
                return prompt with { Type = "choice" };
            }
            if (string.Equals(prompt.Type, "form", StringComparison.OrdinalIgnoreCase))
            {
                if (prompt.Fields is not { Length: >= 1 and <= 8 } ||
                    prompt.Fields.Any(f => string.IsNullOrWhiteSpace(f.Id) || f.Id.Length > 64 || f.Id.Any(char.IsControl) ||
                        string.IsNullOrWhiteSpace(f.Label) || f.Label.Length > 120))
                    return null;
                return prompt with { Type = "form" };
            }
            if (string.Equals(prompt.Type, "browser_auth", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(prompt.Url) || prompt.Url.Length > 2048 || prompt.Url.Any(char.IsControl))
                    return null;
                if (!Uri.TryCreate(prompt.Url, UriKind.Absolute, out var uri)) return null;
                var allowed = uri.Scheme == Uri.UriSchemeHttps ||
                    (uri.Scheme == Uri.UriSchemeHttp && uri.Host is "localhost" or "127.0.0.1");
                if (!allowed) return null;
                return prompt with { Type = "browser_auth" };
            }
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static bool RegexToolId(string id) => System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-z0-9][a-z0-9_-]{0,63}$");

    internal static ToolSetupPlan GetToolSetup(string root, string id)
    {
        if (!RegexToolId(id)) throw new InvalidDataException("无效的 Tool ID。");
        var catalog = ClientAdapters.Load(root);
        var state = GetState(root, catalog);
        var prefix = $"agentenv/tools/{id}/";
        if (state.SetupTools == null || !state.SetupTools.TryGetValue(id, out var approved))
            throw new InvalidDataException("没有本地环境已部署的初始化记录。请先从可信本地环境部署；外部来源不会注册脚本。");
        // New receipts bind initialization to the current tool payload, not older local files
        // kept for manual recovery. Old receipts retain their original validation behavior.
        var names = state.SetupFiles != null && state.SetupFiles.TryGetValue(id, out var recorded)
            ? recorded : state.Files.Keys.Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in names)
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !state.Files.TryGetValue(path, out var hash) ||
                !files.TryAdd(path, hash))
                throw new InvalidDataException($"Tool {id} 的初始化文件记录已变更，请重新部署。");
        }
        foreach (var (path, hash) in files)
            if (Read(root, path) is not { } bytes || Digest(bytes) != hash)
                throw new InvalidDataException($"工具内容被保留、缺失或已变更：{path}。请检查后重新部署。");
        var declaration = Read(root, prefix + "tool.json") ?? throw new InvalidDataException("找不到工具清单。");
        var setup = ParseSetup(id, declaration, files, state.Tools.Select(client => catalog[client].Skills))
            ?? throw new InvalidDataException("工具没有声明初始化。");
        if (setup.SetupId != approved) throw new InvalidDataException("初始化内容已变化，请重新部署。");
        foreach (var path in setup.Writes) _ = Safe(root, path);
        return setup;
    }

    internal static async Task<ToolSetupResult> RunToolSetupAsync(string root, string id, string setupId)
    {
        var lockPath = Safe(root, "agentenv/.deployment-state/apply.lock");
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var setup = GetToolSetup(root, id);
        if (!string.Equals(setupId, setup.SetupId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("初始化计划已失效，请重新查看。");
        foreach (var path in setup.RequiresFiles ?? [])
            if (!File.Exists(Safe(root, path))) return new(id, false, $"初始化缺少项目文件：{path}。", null);
        var script = Safe(root, setup.Script);
        var metadata = JsonNode.Parse(File.ReadAllText(Safe(root, $"agentenv/tools/{id}/tool.json")))!.AsObject();
        var lockEvidence = CapabilityDependency.Read(metadata, id, hasSetup: true, allowProbe: true).Where(d => d.Detector == "npm-lock").ToArray();
        if (setup.Kind == "npm")
            return await NpmToolSetup.RunAsync(root, script, setup, lockEvidence.Single()).ConfigureAwait(false);
        if (setup.Kind == "python")
            return setup.SkillTargets is { } targets
                ? await RunSkillExportAsync(root, script, setup, targets).ConfigureAwait(false)
                : await PythonToolSetup.RunAsync(root, script, setup).ConfigureAwait(false);
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(executable))
            throw new InvalidDataException("此初始化动作需要 Windows PowerShell。");
        var result = await RunPowerShellAsync(root, script, setup, executable).ConfigureAwait(false);
        if (result.Ok && lockEvidence.Any(d => DependencyVersions.Read(root, d) is null))
            return new(id, false, "初始化进程已退出，但项目的 npm 依赖未通过锁文件检查。", null);
        return result;
    }

    internal static async Task<ToolSetupResult> RunPowerShellAsync(string root, string script, ToolSetupPlan setup, string executable)
    {
        var id = setup.Id;
        var host = $"PowerShell（{executable}），脚本 {setup.Script}";
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Only parameter names enter the command. Paths and values are data, never PowerShell source.
        var marker = "AgentEnv-" + Guid.NewGuid().ToString("N");
        info.Environment["AGENTENV_SETUP_SCRIPT"] = script;
        var command = "& $env:AGENTENV_SETUP_SCRIPT";
        for (var i = 0; i < setup.Arguments.Length; i++)
        {
            var value = setup.Arguments[i];
            if (System.Text.RegularExpressions.Regex.IsMatch(value, @"^-[a-zA-Z_][a-zA-Z0-9_-]*$"))
                command += " " + value;
            else
            {
                info.Environment[$"AGENTENV_ARG_{i}"] = value;
                command += $" $env:AGENTENV_ARG_{i}";
            }
        }
        command += "; if (!$?) { if ($LASTEXITCODE) { exit $LASTEXITCODE }; exit 1 }; " +
            $"[Console]::WriteLine('{marker}')";
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command })
            info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return new(id, false, $"{host} 启动失败。", null);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new(id, false, $"{host} 启动失败：{ex.Message}", null);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var stdout = ReadSetupErrorAsync(process.StandardOutput, timeout.Token);
        // Run only trusted scripts, and surface bounded diagnostics without mixing them into the JSON protocol.
        var stderr = ReadSetupErrorAsync(process.StandardError, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var detail = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0 || !output.EndsWith(marker, StringComparison.Ordinal))
            {
                var reason = process.ExitCode == 0
                    ? "未收到脚本完成标记，无法确认脚本已执行。请检查 Windows PowerShell 5.1 能否运行脚本及系统执行策略。"
                    : "脚本执行失败。";
                return new(id, false, $"{host}，退出码 {process.ExitCode}。{reason}" +
                    (detail.Length == 0 ? "没有错误输出。" : $"错误输出：{detail}"), null);
            }
            return new(id, true, "初始化完成。", setup.FollowUp);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            return new(id, false, $"{host} 初始化超过 8 分钟。请检查网络或运行依赖后重试。", null);
        }
    }

    internal static async Task<string> ReadSetupErrorAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[512];
        var tail = new System.Text.StringBuilder();
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            tail.Append(buffer, 0, n);
            if (tail.Length > 1600) tail.Remove(0, tail.Length - 1600);
        }
        return tail.ToString().Trim();
    }
}
