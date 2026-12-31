using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentEnv;

return Entry.Run(args);

internal static class Entry
{
    private const int Protocol = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static int Run(string[] argv)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        bool json = argv.Contains("--json", StringComparer.Ordinal);
        try
        {
            if (argv.Length == 0 || argv is ["--help" or "-h" or "help"])
            {
                Console.WriteLine("""
                    AgentEnv | Project environment installer
                    agentenv list   [--root PATH] [--source PATH] [--json]
                    agentenv plan   --role ID --client ID [--skill ID] [--root PATH] [--source PATH] [--json]
                    agentenv apply  --role ID --client ID --plan-id SHA256 [--skill ID] [--override RELATIVE_PATH] [--root PATH] [--source PATH] [--json]
                    agentenv install --yes --role ID --client ID [--skill ID] [--root PATH] [--source PATH] [--json]
                    agentenv doctor [--role ID] [--client ID] [--root PATH] [--source PATH] [--json]
                    agentenv setup-tool --tool ID [--setup-id SHA256] [--root PATH] [--json]
                    agentenv check-tool --role ID --tool ID [--probe-id SHA256] [--root PATH] [--json]
                    check-tool describes probes first; --probe-id runs trusted local project code.
                    agentenv mcp-check [--role ID] [--mcp ID] [--root PATH] [--source PATH] [--json]
                    mcp-check explicitly starts local MCP commands or connects to remote MCP endpoints.
                    Repeat --client, --skill, --tool, --mcp, --override or --override-mcp CLIENT/ID to select multiple entries.
                    Use --no-optional to deselect all optional capabilities; or --no-optional-skills,
                    --no-optional-tools, --no-optional-mcp to clear only one group.
                    Exit codes: 0 success, 1 error, 2 partial apply (defaults to keeping conflicts).
                    """);
                return 0;
            }
            if (argv is ["--version"])
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion.Split('+', 2)[0];
                Console.WriteLine($"AgentEnv {version} (protocol {Protocol})");
                return 0;
            }
            var command = argv[0] == "preview" ? "plan" : argv[0];
            if (command is not ("list" or "plan" or "apply" or "install" or "doctor" or "mcp-check" or "setup-tool" or "check-tool"))
                throw new ArgumentException("未知命令；运行 agentenv --help 查看用法。");
            var opts = Options.Parse(argv.Skip(1), command);
            var requestedBase = opts.Single("--root");
            var root = Path.TrimEndingDirectorySeparator(requestedBase != null
                ? Path.GetFullPath(requestedBase)
                : PortableEngine.FindRoot(Environment.CurrentDirectory) ??
                  PortableEngine.FindRoot(AppContext.BaseDirectory) ?? Environment.CurrentDirectory);
            if (!Directory.Exists(root) || SharedEnvironment.IsNetworkPath(root))
                throw new ArgumentException("部署目标必须是已存在的本地项目目录。");
            _ = PortableEngine.Safe(root, PortableEngine.StatePath);
            if (command == "check-tool")
            {
                var role = opts.Single("--role") ?? throw new ArgumentException("check-tool 需要 --role ID。");
                var tool = opts.Single("--tool") ?? throw new ArgumentException("check-tool 需要 --tool ID。");
                if (opts.Single("--probe-id") is { } approved)
                {
                    var results = PortableEngine.RunToolProbesAsync(root, role, tool, approved).GetAwaiter().GetResult();
                    if (json) Write(new { protocolVersion = Protocol, results });
                    else foreach (var row in results)
                        Console.WriteLine($"{row.Name}\t{row.Status}\t{row.Version ?? "-"}\t{row.Detail ?? ""}");
                }
                else
                {
                    var probes = PortableEngine.DescribeToolProbes(root, role, tool);
                    if (json) Write(new { protocolVersion = Protocol, probes });
                    else
                    {
                        foreach (var entry in probes.Entries)
                            Console.WriteLine($"{entry.Name}\t{entry.Runner}\t{entry.Path}");
                        if (probes.Entries.Length == 0) Console.WriteLine("没有自定义探针。");
                        else Console.WriteLine($"仅信任这些本地脚本时，传入 --probe-id {probes.ProbeId} 运行。");
                    }
                }
                return 0;
            }
            var source = opts.Single("--source") is { } p ? Path.GetFullPath(p) : null;
            using var shared = source != null && SharedEnvironment.IsNetworkPath(source) ? SharedEnvironment.Read(source) : null;
            var localSource = shared?.Snapshot ?? source;
            if (command == "setup-tool")
            {
                if (opts.Many("--tool") is not [var toolId]) throw new ArgumentException("setup-tool 需要一个 --tool ID。");
                var plan = PortableEngine.GetToolSetup(root, toolId);
                if (opts.Single("--setup-id") is { } setupId)
                {
                    var outcome = PortableEngine.RunToolSetupAsync(root, toolId, setupId).GetAwaiter().GetResult();
                    if (json) Write(new { protocolVersion = Protocol, outcome });
                    else Console.WriteLine(outcome.Message + (outcome.FollowUp is { } line ? "\n" + line : ""));
                    return outcome.Ok ? 0 : 1;
                }
                if (json) Write(new { protocolVersion = Protocol, setup = plan });
                else
                {
                    Console.WriteLine($"{plan.Label}: {plan.Script} {string.Join(" ", plan.Arguments)}");
                    foreach (var path in plan.Writes) Console.WriteLine($"  可能写入：{path}");
                    Console.WriteLine($"确认后传入 --setup-id {plan.SetupId}。只运行你信任的脚本。");
                }
                return 0;
            }
            var catalog = ClientAdapters.Load(root);
            var state = PortableEngine.GetState(root, catalog);
            var lines = new List<string>();

            if (command == "list")
            {
                var roles = PortableEngine.Discover(localSource ?? root).Select(role => new {
                    role.Id, role.Label, Version = PortableEngine.VersionOf(localSource ?? root, role.Id),
                    OptionalSkills = PortableEngine.Optional(localSource ?? root, role.Id).Keys.Order().ToArray(),
                    OptionalTools = PortableEngine.OptionalToolUnits(localSource ?? root, role.Id).Keys.Order().ToArray(),
                    OptionalMcp = PortableEngine.OptionalMcpUnits(localSource ?? root, role.Id).Keys.Order().ToArray()
                }).ToArray();
                var clients = catalog.Values.Select(a => new { a.Id, a.Label }).ToArray();
                if (json) Write(new { protocolVersion = Protocol, root, roles, clients });
                else
                {
                    foreach (var r in roles)
                    {
                        Console.WriteLine($"{r.Id}\t{r.Label}\t{r.Version}");
                        foreach (var option in r.OptionalSkills) Console.WriteLine($"  --skill {option}");
                        foreach (var option in r.OptionalTools) Console.WriteLine($"  --tool {option}");
                        foreach (var option in r.OptionalMcp) Console.WriteLine($"  --mcp {option}");
                    }
                    Console.WriteLine("客户端： " + string.Join(", ", clients.Select(a => a.Id)));
                }
                return 0;
            }

            var roleId = opts.Single("--role");
            var clientsSelected = opts.Many("--client");
            if (command == "mcp-check")
            {
                roleId ??= state.Role.Length == 0 ? throw new ArgumentException("请先部署，或指定 --role ID。") : state.Role;
                var known = PortableEngine.OptionalMcpUnits(localSource ?? root, roleId);
                var optional = opts.Many("--mcp");
                if (optional.Length == 0 && state.Role == roleId && !opts.Has("--no-optional-mcp"))
                    optional = state.OptionalMcp.Where(known.ContainsKey).ToArray();
                var report = PortableEngine.CheckMcpAsync(root, localSource, roleId, optional).GetAwaiter().GetResult();
                if (json) Write(new { protocolVersion = Protocol, report });
                else if (report.Servers.Length == 0) Console.WriteLine("此环境没有需要检查的 MCP。");
                else foreach (var row in report.Servers)
                    Console.WriteLine($"{(row.Ok ? "OK" : "FAIL")}\t{row.Id}\t{row.Transport}\t{row.ToolCount}\t{row.Detail}");
                return report.Servers.All(r => r.Ok) ? 0 : 1;
            }
            if (command == "doctor")
            {
                if (clientsSelected.Any(id => !catalog.ContainsKey(id)))
                    throw new ArgumentException("包含未注册的客户端 ID。");
                var report = PortableEngine.Diagnose(root, localSource, roleId, clientsSelected, localSource != null, catalog);
                if (json) Write(new { protocolVersion = Protocol, report });
                else foreach (var line in report.Rows) Console.WriteLine($"{line.Status}\t{line.Name}\t{line.Detail}");
                return 0;
            }

            roleId ??= state.Role.Length == 0 ? throw new ArgumentException("请选择 --role ID。") : state.Role;
            if (clientsSelected.Length == 0)
                clientsSelected = state.Tools.Length == 0 ? throw new ArgumentException("请选择至少一个 --client ID。") : state.Tools;
            var sourceRoot = localSource ?? root;
            string[] Select(string flag, string clear, string[] previous, Dictionary<string, string> known)
            {
                var explicitIds = opts.Many(flag);
                if (explicitIds.Length > 0) return explicitIds;
                return state.Role == roleId && !opts.Has("--no-optional") && !opts.Has(clear)
                    ? previous.Where(known.ContainsKey).ToArray() : [];
            }
            var skills = Select("--skill", "--no-optional-skills", state.Optional, PortableEngine.Optional(sourceRoot, roleId));
            var request = new DeploymentPlan(root, roleId, clientsSelected, skills) {
                EnvironmentSource = localSource, AdapterCatalog = catalog,
                OverrideMcp = opts.Many("--override-mcp"),
                OptionalTools = Select("--tool", "--no-optional-tools", state.OptionalTools, PortableEngine.OptionalToolUnits(sourceRoot, roleId)),
                OptionalMcp = Select("--mcp", "--no-optional-mcp", state.OptionalMcp, PortableEngine.OptionalMcpUnits(sourceRoot, roleId))
            };
            var snapshot = PortableEngine.Preview(request, lines.Add);
            var digest = Digest(snapshot, request);
            var conflicts = snapshot.Conflicts.Select(edit => edit.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (command == "plan")
            {
                var preview = new WirePreview(root, digest, snapshot.Edits.Where(x => x.Relative != PortableEngine.StatePath)
                    .Select(x => new WireChange(x.Relative, x.Before == null ? "create" : x.After == null ? "remove" : "update",
                        conflicts.Contains(x.Relative))).ToArray(),
                    opts.Has("--details") ? snapshot.Conflicts.ToArray() : null,
                    snapshot.OnlineMcp.ToArray(), snapshot.Manual.ToArray(), snapshot.Recoveries.ToArray(), snapshot.McpOverrides.ToArray(), snapshot.ToolSetups, snapshot.Inventory, snapshot.CapabilityChanges, snapshot.SkillSummary);
                if (json) Write(new { protocolVersion = Protocol, preview, log = lines });
                else
                {
                    Console.WriteLine($"计划 ID：{digest}");
                    foreach (var change in preview.Changes)
                        Console.WriteLine($"{(change.Conflict ? "conflict" : change.Action),-8} {change.Path}");
                    foreach (var step in preview.ToolSetups) Console.WriteLine($"可选工具初始化：{step.Label}（部署后使用 setup-tool）");
                    foreach (var option in preview.McpOverrides) Console.WriteLine($"MCP 替换选项：{option.Key}");
                    foreach (var issue in preview.Manual) Console.WriteLine($"manual   {issue.Path}: {issue.Reason}");
                    if (preview.SkillSummary is { } summary)
                        Console.WriteLine($"技能汇总：新增技能 {summary.Added} 个 · 更新技能 {summary.Updated} 个 · 清理历史版本 {summary.Cleaned} 个 · 存在本地修改，已跳过 {summary.SkippedModified} 个 · 同名技能冲突 {summary.DuplicateConflicts} 个");
                    Console.WriteLine("只读预览，没有写入项目。");
                }
                return 0;
            }
            if (command == "apply")
            {
                var id = opts.Single("--plan-id");
                if (id == null || !string.Equals(id, digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("计划 ID 缺失或已失效；请重新运行 plan，再确认写入。");
            }
            else if (!opts.Has("--yes")) throw new ArgumentException("install 需要显式传入 --yes；可先运行 plan。");

            var approvals = opts.Many("--override").Select(x => x.Replace('\\', '/')).ToArray();
            if (approvals.Any(x => !conflicts.Contains(x))) throw new ArgumentException("覆盖清单中有路径不属于本次冲突。");
            var kept = conflicts.Except(approvals, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            PortableEngine.Apply(snapshot, lines.Add, approvals);
            var skillSummary = PortableEngine.SummarizeAppliedSkills(snapshot, approvals);
            var result = new WireApply(digest, kept.Length > 0 || snapshot.Manual.Count > 0, kept, snapshot.Manual.ToArray(), lines.ToArray(), skillSummary);
            if (json) Write(new { protocolVersion = Protocol, result });
            else
            {
                foreach (var line in result.Log) Console.WriteLine(line);
                foreach (var path in result.Kept) Console.WriteLine($"保留本机：{path}");
                foreach (var item in result.Manual) Console.WriteLine($"需手工处理：{item.Path} · {item.Reason}");
                Console.WriteLine(result.Partial ? "部分部署完成。" : "部署完成。");
                Console.WriteLine($"新增技能 {skillSummary.Added} 个");
                Console.WriteLine($"更新技能 {skillSummary.Updated} 个");
                Console.WriteLine($"清理历史版本 {skillSummary.Cleaned} 个");
                Console.WriteLine($"存在本地修改，已跳过 {skillSummary.SkippedModified} 个");
                Console.WriteLine($"同名技能冲突 {skillSummary.DuplicateConflicts} 个");
            }
            return result.Partial ? 2 : 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or NotSupportedException or JsonException or System.ComponentModel.Win32Exception)
        {
            if (json) Write(new WireFailure(Protocol, ex.Message));
            else Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void Write<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));
    private static string? Hash(byte[]? bytes) => bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes));
    private static string Digest(PortableTransaction snapshot, DeploymentPlan request)
    {
        var fingerprint = new {
            protocolVersion = Protocol, snapshot.Root, request.Role, request.Tools, request.Skills, request.OptionalTools, request.OptionalMcp, request.OverrideMcp,
            edits = snapshot.Edits.OrderBy(x => x.Relative, StringComparer.Ordinal).Select(x => new { x.Relative, before = Hash(x.Before), after = Hash(x.After) }),
            watch = snapshot.Watch.OrderBy(x => x.Relative, StringComparer.Ordinal).Select(x => new { x.Relative, before = Hash(x.Before) }),
            conflicts = snapshot.Conflicts.Select(x => x.Relative).Order(StringComparer.Ordinal),
            snapshot.Manual, snapshot.OnlineMcp, snapshot.Recoveries, snapshot.ToolSetups
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fingerprint, Json))).ToLowerInvariant();
    }

    private sealed class Options
    {
        private readonly Dictionary<string, List<string>> _map = new(StringComparer.Ordinal);
        internal string[] Many(string name) => _map.TryGetValue(name, out var vals) ? vals.Distinct(StringComparer.Ordinal).ToArray() : [];
        internal string? Single(string name) => _map.TryGetValue(name, out var vals) ? vals[0] : null;
        internal bool Has(string name) => _map.ContainsKey(name);
        internal static Options Parse(IEnumerable<string> rest, string command)
        {
            var options = new Options();
            var items = rest.ToArray();
            for (var i = 0; i < items.Length; i++)
            {
                var key = items[i];
                var isDeploy = command is "plan" or "apply" or "install";
                bool flag = key is "--json" || (key == "--yes" && command == "install") ||
                    (key == "--details" && command == "plan") ||
                    (key == "--no-optional-mcp" && command == "mcp-check") ||
                    (isDeploy && key is "--no-optional" or "--no-optional-skills" or "--no-optional-tools" or "--no-optional-mcp");
                bool repeat = (key == "--client" && command is not ("list" or "mcp-check" or "setup-tool" or "check-tool")) || (key == "--tool" && command == "setup-tool") || (isDeploy && key is "--skill" or "--tool" or "--mcp") ||
                    (key == "--override" && command == "apply") || (key == "--override-mcp" && command is ("apply" or "plan")) || (key == "--mcp" && command == "mcp-check");
                bool single = key == "--root" || (key == "--source" && command is not ("setup-tool" or "check-tool")) || (key == "--role" && command is not ("list" or "setup-tool")) || (key == "--setup-id" && command == "setup-tool") ||
                    (key == "--plan-id" && command == "apply") || (command == "check-tool" && key is "--tool" or "--probe-id");
                if (!flag && !repeat && !single) throw new ArgumentException($"未知参数：{key}");
                if (!options._map.TryGetValue(key, out var list)) options._map.Add(key, list = []);
                else if (!repeat) throw new ArgumentException($"参数重复：{key}");
                if (flag) continue;
                if (++i >= items.Length || items[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(items[i]))
                    throw new ArgumentException($"参数缺值：{key}");
                list.Add(items[i]);
            }
            if (options.Has("--details") && !options.Has("--json")) throw new ArgumentException("--details 需搭配 --json。");
            foreach (var (pick, clear) in new[] { ("--skill", "--no-optional-skills"), ("--tool", "--no-optional-tools"), ("--mcp", "--no-optional-mcp") })
                if (options.Has(pick) && (options.Has(clear) || options.Has("--no-optional")))
                    throw new ArgumentException($"{pick} 与相应清空选项不可同时使用。");
            return options;
        }
    }
}