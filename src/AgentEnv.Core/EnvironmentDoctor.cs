using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentEnv;

internal enum Health { Missing, Changed, Update, Attention, Unknown, Good }
internal sealed record HealthRow(Health Status, string Name, string Detail);
internal sealed record EnvironmentReport(string Scope, IReadOnlyList<HealthRow> Rows);

internal static partial class PortableEngine
{
    // No commands, credential contents, deployment state writes or network refreshes.
    internal static EnvironmentReport Diagnose(string root, string? source, string? selectedRole,
        string[] selectedClients, bool shared, IReadOnlyDictionary<string, ClientAdapter>? catalog = null)
    {
        var rows = new List<HealthRow>();
        catalog ??= ClientAdapters.Load(root);
        var state = GetState(root, catalog);
        var installed = state.Role.Length != 0;
        var role = installed ? state.Role : selectedRole;
        var clients = installed ? state.Tools : selectedClients;
        var scope = installed ? $"已部署岗位：{state.Role} · 本地项目" : $"未发现部署记录 · 按当前岗位 {role ?? "未选择"} 核对";
        if (shared) scope += " · 仅比较已读取的网盘快照，不检查网盘最新版本";
        else if (source != null) scope += " · 与随附环境对照";

        void Add(Health status, string name, string detail) => rows.Add(new(status, name, detail));

        if (!installed) Add(Health.Unknown, "部署记录", "没有上次部署的基准。可以检查缺少哪些内容，但不能判定是否被本机修改。");
        else if (state.Incomplete) Add(Health.Attention, "部署记录", "上次只部署了部分内容；版本号是最近一次完整部署的版本。");

        var monitored = new Dictionary<string, HealthRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in state.Files)
        {
            try
            {
                // Stream large files rather than loading them into memory just to hash them.
                var path = Safe(root, file.Key);
                using var stream = File.OpenRead(path);
                var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
                monitored[file.Key] = digest.Equals(file.Value, StringComparison.OrdinalIgnoreCase)
                    ? new(Health.Good, file.Key, "与上次部署记录一致。") : new(Health.Changed, file.Key, "与上次部署记录不同。");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            { monitored[file.Key] = new(Health.Missing, file.Key, "上次部署的文件在本机找不到。"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { monitored[file.Key] = new(Health.Unknown, file.Key, "无法安全读取，未核对。"); }
        }
        foreach (var rule in state.RuleFiles.Where(kv => kv.Key == "AGENTS.md" || catalog.Values.Any(a => a.Rules.Length > 0 && a.Rules == kv.Key)))
        {
            try
            {
                var data = Read(root, rule.Key);
                var body = data == null ? null : MarkedBody(Text(data), RuleBegin, RuleEnd);
                monitored[rule.Key] = body == null ? new(Health.Missing, rule.Key, "找不到部署器写入的规则块。") :
                    RuleDigest(body) == rule.Value ? new(Health.Good, rule.Key, "托管规则与上次部署一致。") :
                    new(Health.Changed, rule.Key, "只核对托管部分；其中有本地改动。");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { monitored[rule.Key] = new(Health.Unknown, rule.Key, "规则块或文件无法安全读取。"); }
        }

        Dictionary<string, McpServer>? expected = null;
        if (source != null && role != null)
        {
            try
            {
                if (!Discover(source).Any(r => r.Id == role))
                    Add(Health.Unknown, "环境来源", "当前来源没有已部署岗位的环境包。只能核对本机记录。");
                else
                {
                    var optionalTools = state.Role == role ? state.OptionalTools.Where(OptionalToolUnits(source, role).ContainsKey).ToArray() : Array.Empty<string>();
                    var optionalMcp = state.Role == role ? state.OptionalMcp.Where(OptionalMcpUnits(source, role).ContainsKey).ToArray() : Array.Empty<string>();
                    expected = ServerSpecs(source, role, shared ? root : null, optionalMcp);
                    var targetRole = VersionOf(source, role);
                    var targetCommon = CommonVersionOf(source, role);
                    if (IsUpgrade(state.Version, targetRole))
                        Add(Health.Update, "岗位环境版本", $"{state.Version} → {targetRole}");
                    if (IsUpgrade(state.CommonVersion, targetCommon))
                        Add(Health.Update, "公共环境版本", $"{state.CommonVersion} → {targetCommon}");

                    if (clients.Length > 0)
                    {
                        // Reuse the pure planner for comparisons. It does not launch the workflow CLI.
                        var optional = Optional(source, role);
                        var plan = new DeploymentPlan(root, role, clients, state.Optional.Where(optional.ContainsKey).ToArray())
                            { EnvironmentSource = shared ? source : null, AdapterCatalog = catalog,
                                OptionalTools = optionalTools, OptionalMcp = optionalMcp };
                        var diff = Preview(plan, _ => {});
                        var configs = clients.Where(catalog.ContainsKey).Select(c => catalog[c].Mcp)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var conflicts = diff.Conflicts.Select(e => e.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var edit in diff.Edits.Where(e => e.Relative != StatePath && !configs.Contains(e.Relative)))
                        {
                            if (monitored.TryGetValue(edit.Relative, out var saved) &&
                                saved.Status is Health.Changed or Health.Unknown) continue;
                            // Official init is deliberately not run for a health check. Ignore its single
                            // injected scope line when asking whether the package's template has changed.
                            if (edit.Relative == "agentenv/config.yaml" && edit.Before != null && edit.After != null &&
                                !conflicts.Contains(edit.Relative) && WithoutOfficialScope(edit.Before) == WithoutOfficialScope(edit.After))
                                continue;
                            var status = conflicts.Contains(edit.Relative) ? (installed ? Health.Changed : Health.Unknown) :
                                edit.After == null ? Health.Attention : edit.Before == null ? Health.Missing : Health.Update;
                            monitored[edit.Relative] = new(status, edit.Relative, status switch
                            {
                                Health.Changed => "本机内容与环境包冲突，部署时复核 Diff。",
                                Health.Unknown => "本机内容与环境包不同，但没有托管基准。",
                                Health.Missing => "当前环境需要此文件，本机尚未生成。",
                                Health.Attention => "当前环境已不包含此文件，部署预览会列出移除计划。",
                                _ => "与当前环境包不同，可在部署预览核对更新（版本号可能相同）。"
                            });
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
            { Add(Health.Unknown, "环境包对照", "当前环境包无法完整对照。可能是来源不可用、岗位不匹配或目标版本更旧；本机检查仍继续。"); }
        }
        else Add(Health.Unknown, "环境包对照", "没有可用的环境来源，不能判断更新。可以仍然查看本机的检查结果。");
        rows.AddRange(monitored.Values);

        foreach (var duplicate in DetectDuplicateSkills(root, catalog, clients))
        {
            var paths = string.Join("、", duplicate.Paths);
            Add(Health.Attention, $"{duplicate.Root} · 同名技能 {duplicate.Name}",
                duplicate.LegacyPath
                    ? $"旧客户端路径存在同名技能残留：{paths}。请核对并清理旧版。"
                    : $"检测到多份同名技能定义：{paths}。请保留最新版并移除其余旧版。");
        }

        foreach (var client in clients.Where(catalog.ContainsKey).Select(id => catalog[id]).Where(a => a.Shape != McpShape.None))
            InspectRegistration(root, client, expected, state, Add);

        if (expected != null && clients.Any(id => catalog.TryGetValue(id, out var c) && c.Shape != McpShape.None))
        {
            foreach (var (id, definition) in expected)
                CheckMcpRuntime(id, definition, Add);
        }
        else if (state.Mcp.Count > 0)
            Add(Health.Unknown, "MCP 运行前检查", "没有匹配的环境描述，无法静态检查所需依赖。");

        return new(scope, rows.OrderBy(r => r.Status).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static string WithoutOfficialScope(byte[] data) =>
        Regex.Replace(Normalize(Text(data)), @"(?m)^skillsScope:[ \t]*project[ \t]*$", "").TrimEnd();

    private static void InspectRegistration(string root, ClientAdapter adapter, Dictionary<string, McpServer>? expected,
        InstallState state, Action<Health, string, string> add)
    {
        var client = adapter.Id;
        var path = adapter.Mcp;
        var description = client + " · " + path;
        var saved = state.Mcp.GetValueOrDefault(client) ?? new();
        var names = new HashSet<string>(expected?.Keys.AsEnumerable() ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        names.UnionWith(saved.Keys.Where(k => k != "@body"));
        if (names.Count == 0 && !saved.ContainsKey("@body")) return;
        try
        {
            var original = Read(root, path);
            if (adapter.AlternateMcpPath is { } alternate && Read(root, alternate) != null)
            {
                add(Health.Unknown, description, $"发现 {alternate}；无法可靠判断实际生效的文件。");
                return;
            }
            if (adapter.Codec is ManagedTableMcpFormat table)
            {
                var body = MarkedBody(Text(original), McpBegin, McpEnd);
                saved.TryGetValue("@body", out var oldBody);
                var current = body == null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : InspectMcpTables(body, table.Table);
                var oldIds = oldBody == null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : InspectMcpTables(oldBody, table.Table);
                names.UnionWith(oldIds);
                var outside = body == null ? Text(original) : ReplaceBlock(Text(original), McpBegin, McpEnd, "");
                var manual = InspectMcpTables(outside, table.Table);
                var canCompare = TrySplitManagedMcpTables(body ?? "", table.Table, out var currentEntries)
                    & TrySplitManagedMcpTables(oldBody ?? "", table.Table, out var oldEntries);
                foreach (var id in names)
                {
                    var label = client + " · " + id;
                    if (manual.Contains(id)) add(current.Contains(id) ? Health.Changed : Health.Unknown, label,
                        "发现手工 MCP 表；未验证是否有效或与环境包一致。");
                    else if (!current.Contains(id)) add(Health.Missing, label, "找不到 MCP 注册 · " + path);
                    else if (oldBody == null) add(Health.Unknown, label, "发现注册，但没有上次部署的记录可比对。");
                    else if (canCompare && !oldEntries.ContainsKey(id))
                        add(Health.Unknown, label, "托管区域内出现未记录的注册；不会自动认领。");
                    else if (canCompare ? currentEntries.GetValueOrDefault(id) != oldEntries.GetValueOrDefault(id)
                        : Normalize(oldBody) != Normalize(body!))
                        add(Health.Changed, label, canCompare ? "此 MCP 注册不同于上次部署记录。" : "TOML 托管块已改；结构无法按条核对。");
                    else if (expected?.TryGetValue(id, out var definition) == true && !ContainsManagedTableEntry(table, body!, id, definition))
                        add(Health.Update, label, "本机注册与当前环境包不同。");
                    else add(Health.Good, label, "已注册；未测试运行。");
                }
                return;
            }
            var document = original == null ? new JsonObject() : JsonNode.Parse(Text(original)) as JsonObject;
            if (document == null) { add(Health.Unknown, description, "MCP 配置不是可识别的 JSON 对象。"); return; }
            var format = (JsonMcpFormat)adapter.Codec!;
            var entries = format.Registry(document, create: false);
            foreach (var id in names)
            {
                var label = client + " · " + id;
                if (expected?.TryGetValue(id, out var target) == true && format.WhyUnsupported(target) is { } reason)
                { add(Health.Attention, label, reason); continue; }
                var existing = entries?.FirstOrDefault(kv => kv.Key.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (existing == null || existing.Value.Key == null) { add(Health.Missing, label, "找不到 MCP 注册 · " + path); continue; }
                var value = existing.Value.Value;
                if (!saved.TryGetValue(id, out var receipt))
                    add(Health.Unknown, label, "存在手工 MCP 注册；不把它视为部署器管理的内容。");
                else if (!JsonNode.DeepEquals(value, JsonNode.Parse(receipt)))
                    add(Health.Changed, label, "此 MCP 注册不同于上次部署记录。");
                else if (expected?.TryGetValue(id, out var definition) == true && !JsonNode.DeepEquals(value, format.Entry(definition)))
                    add(Health.Update, label, "本机注册与当前环境包不同。");
                else add(Health.Good, label, "已注册；未测试运行。");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        { add(Health.Unknown, description, "配置结构无法安全核对，未更改文件。"); }
    }

    private static bool ContainsManagedTableEntry(ManagedTableMcpFormat table, string body, string id, McpServer definition)
    {
        var block = table.Entry(id, definition);
        return Regex.IsMatch(Normalize(body), "(?m)^" + Regex.Escape(block) + "(?=\\n[ \\t]*\\n|\\z)");
    }

    private static void CheckMcpRuntime(string id, McpServer spec,
        Action<Health, string, string> add)
    {
        var name = id + " · 运行前检查";
        var concerns = 0;
        void Finding(Health status, string detail) { concerns++; add(status, name, detail); }
        if (spec.Transport == McpTransport.Stdio)
        {
            if (!HasExecutable(spec.Command!))
                Finding(Health.Attention, "本机 PATH 或指定路径中未找到可确认的启动程序。请在客户端同一 Windows 账号下检查依赖。");
            var entry = spec.Args.FirstOrDefault(a => Path.IsPathFullyQualified(a) &&
                Regex.IsMatch(a, @"\.(?:py|pyw|js|mjs|cjs|ps1|cmd|bat|exe|dll|jar)$", RegexOptions.IgnoreCase));
            if (entry != null && !IsLocalPath(entry))
                Finding(Health.Unknown, "入口不在本地磁盘，静态体检不会访问该路径。");
            else if (entry != null && !File.Exists(entry))
                Finding(Health.Attention, "本机找不到入口脚本或程序。若使用网盘环境，请确认该 MCP 的文件已部署到本机。");
        }
        foreach (var key in spec.RequiredEnv.Concat(spec.BearerTokenEnv is string token ? new[] { token } : Array.Empty<string>()).Distinct())
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)))
                Finding(Health.Attention, "当前部署器进程未检测到所需环境变量：" + key);
        if (concerns == 0)
            add(Health.Good, name, spec.Transport == McpTransport.Stdio
                ? "启动程序与可识别的入口检查通过；未启动服务，未验证连接或登录。"
                : "在线配置格式有效；未访问服务，也未验证凭据。");
    }

    private static bool HasExecutable(string command)
    {
        bool Exists(string candidate) => IsLocalPath(candidate) &&
            !candidate.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(candidate);
        if (Path.IsPathFullyQualified(command)) return Exists(command);
        if (command.Contains('\\') || command.Contains('/')) return false; // client working directory is not assumed
        var extensions = Path.HasExtension(command) ? new[] { "" } : new[] { ".exe", ".com", ".cmd", ".bat" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim().Trim('"')))
        {
            if (!Path.IsPathFullyQualified(dir) || !IsLocalPath(dir)) continue;
            if (extensions.Any(ext => Exists(Path.Combine(dir, command + ext)))) return true;
        }
        return false;
    }

    private static bool IsLocalPath(string path)
    {
        try { return Path.IsPathFullyQualified(path) && !SharedEnvironment.IsNetworkPath(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }
}