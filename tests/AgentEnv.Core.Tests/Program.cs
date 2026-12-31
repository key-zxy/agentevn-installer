using System.Text;
using AgentEnv;

static void Require(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
static void Scenario(string mode)
{
    var root = Directory.CreateTempSubdirectory("agentenv-rollback-");
    var p = root.FullName;
    string At(string name) => Path.Combine(p, name);
    FileStream? held = null;
    try
    {
        File.WriteAllText(At("keep-going.txt"), "before");
        File.WriteAllText(At("changed.txt"), "before");
        File.WriteAllText(At("deleted.txt"), "before");
        var transaction = new PortableTransaction(p, new FileEdit[]
        {
            new("keep-going.txt", Bytes("before"), Bytes("installed")),
            new("changed.txt", Bytes("before"), Bytes("installed")),
            new("deleted.txt", Bytes("before"), null),
            new("created.txt", null, Bytes("installed")),
        }, Array.Empty<FileEdit>());
        var original = new IOException("injected failure");
        try
        {
            PortableEngine.Apply(transaction, current =>
            {
                if (current != "created.txt") return;
                if (mode == "external")
                {
                    File.WriteAllText(At("changed.txt"), "user update");
                    File.WriteAllText(At("deleted.txt"), "user recreated");
                    File.WriteAllText(At("created.txt"), "user changed new file");
                }
                if (mode == "locked")
                    held = new FileStream(At("changed.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
                throw original;
            });
            throw new Exception("Apply should have thrown.");
        }
        catch (IOException ex)
        {
            if (mode == "normal") Require(ReferenceEquals(ex, original), "Original error must survive normal rollback");
            else
            {
                Require(ReferenceEquals(ex.InnerException, original) && ex.Message.Contains(original.Message), "Original error preserved");
                Require(ex.Message.Contains("changed.txt"), "Rollback report names the affected file");
                if (mode == "external")
                    Require(ex.Message.Contains("deleted.txt") && ex.Message.Contains("created.txt"), "Rollback reports recreated and new files");
            }
        }
        Require(File.ReadAllText(At("keep-going.txt")) == "before", "Rollback continues past the problem file");
        Require(File.ReadAllText(At("changed.txt")) == (mode == "external" ? "user update" : mode == "locked" ? "installed" : "before"), "Modified file outcome");
        Require(File.ReadAllText(At("deleted.txt")) == (mode == "external" ? "user recreated" : "before"), "Deleted file outcome");
        Require(mode == "external" ? File.ReadAllText(At("created.txt")) == "user changed new file" : !File.Exists(At("created.txt")), "Created file outcome");
        Console.WriteLine($"PASS rollback: {mode}");
    }
    finally
    {
        held?.Dispose();
        root.Delete(recursive: true);
    }
}

Scenario("normal");
Scenario("external");
Scenario("locked");


{
    var info = System.Text.Json.Nodes.JsonNode.Parse("""
        {"dependencies":[{"name":"Node.js","version":">=22.20","action":"install-if-missing"},
        {"name":"Unity Editor","action":"manual","detail":"启动目标项目"}]}
        """)!.AsObject();
    var deps = CapabilityDependency.Read(info, "sample", hasSetup: true);
    Require(deps.Length == 2 && deps[0].Display.Contains("Node.js >=22.20") && deps[1].Display.Contains("手动准备"), "Dependency metadata");
    try
    {
        _ = CapabilityDependency.Read(info, "sample");
        throw new Exception("Without setup, install metadata should be rejected");
    }
    catch (InvalidDataException) { }
    var card = new Capability(CapabilityKind.Tool, "Test", "Test", Dependencies: deps, SetupDescription: "准备桥接");
    Require(card.DependencySummary?.Contains("缺少时安装") == true && card.SetupSummary?.Contains("准备桥接") == true, "Capability summaries");
    Console.WriteLine("PASS dependency metadata and setup summary");
}

{
    Require(ClientAdapters.BuiltIns.TryGetValue("antigravity", out var agy) && agy != null, "Antigravity built-in adapter registered");
    Require(agy!.Label == "Antigravity" && agy.Skills == ".agents/skills" && agy.Mcp == ".agents/mcp_config.json" && agy.Rules == "",
        "Antigravity adapter paths");
    var codec = agy.Codec as JsonMcpFormat ?? throw new Exception("Antigravity uses JSON MCP codec");
    var local = new McpServer("demo", null, McpTransport.Stdio, "node", ["server.js"], null, null, []);
    Require(codec.WhyUnsupported(local) == null, "Antigravity supports stdio MCP");
    var localJson = codec.Entry(local);
    Require(localJson["command"]?.GetValue<string>() == "node" && localJson["args"]?.AsArray().Count == 1, "Antigravity stdio entry");
    var remote = new McpServer("remote", null, McpTransport.StreamableHttp, null, [], "https://example.test/mcp", null, []);
    Require(codec.WhyUnsupported(remote) == null, "Antigravity supports remote Streamable HTTP MCP");
    var remoteJson = codec.Entry(remote);
    Require(remoteJson["serverUrl"]?.GetValue<string>() == "https://example.test/mcp", "Antigravity remote entry uses serverUrl");
    var authed = new McpServer("authed", null, McpTransport.StreamableHttp, null, [], "https://example.test/mcp", "API_TOKEN", []);
    Require(codec.WhyUnsupported(authed) != null, "Antigravity flags bearerTokenEnv for manual auth");
    var expectedOrder = new[] { "codex", "claude", "antigravity", "oh-my-pi", "opencode", "cursor", "trae", "workbuddy" };
    Require(ClientAdapters.BuiltIns.Keys.SequenceEqual(expectedOrder),
        "Built-in client order: " + string.Join(", ", ClientAdapters.BuiltIns.Keys));
    Console.WriteLine("PASS Antigravity client adapter");
}

{
    var wb = ClientAdapters.BuiltIns["workbuddy"];
    Require(wb.Skills == ".workbuddy/skills" && wb.Mcp == ".workbuddy/mcp.json" &&
        wb.LegacySkillRoots.SequenceEqual([".codebuddy/skills"]), "WorkBuddy desktop paths and legacy skills dir");
    var root = Directory.CreateTempSubdirectory("agentenv-workbuddy-");
    try
    {
        var p = root.FullName;
        void WriteRel(string rel, string text)
        {
            var full = Path.Combine(p, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text, new UTF8Encoding(false));
        }
        static string Sha(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        WriteRel("agentenv/env-common/env.json", """{"schema":1,"id":"common","label":"Common","version":"1.0.0"}""");
        WriteRel("agentenv/env-design/env.json", """{"schema":1,"id":"design","label":"Design","version":"1.0.0"}""");
        WriteRel("agentenv/env-design/skills/new-skill/SKILL.md", "---\nname: new-skill\ndescription: v2\n---\n# New");

        const string oldClean = ".codebuddy/skills/old-clean/SKILL.md";
        const string oldModified = ".codebuddy/skills/demo/SKILL.md";
        const string untrackedCodeBuddy = ".codebuddy/skills/codebuddy-only/SKILL.md";
        const string untrackedDup = ".codebuddy/skills/new-skill/SKILL.md";
        const string other = ".agents/skills/demo/SKILL.md";
        WriteRel(oldClean, "---\nname: old-clean\n---\n# Old clean");
        WriteRel(oldModified, "local edits");
        WriteRel(untrackedCodeBuddy, "---\nname: codebuddy-only\n---\n# CodeBuddy own");
        WriteRel(untrackedDup, "---\nname: new-skill\n---\n# Orphaned old copy");
        WriteRel(other, "keep");

        WriteRel(PortableEngine.StatePath, System.Text.Json.JsonSerializer.Serialize(new InstallState
        {
            Role = "design",
            Version = "1.0.0",
            CommonVersion = "1.0.0",
            Tools = ["workbuddy", "codex"],
            Files =
            {
                [oldClean] = Sha("---\nname: old-clean\n---\n# Old clean"),
                [oldModified] = Sha("original tracked content"),
                [other] = Sha("keep")
            }
        }));

        var migrated = PortableEngine.GetState(p);
        Require(migrated.Files.Count == 3 && migrated.Files.ContainsKey(oldClean) && migrated.Files.ContainsKey(oldModified),
            "WorkBuddy state retains legacy hashes for safe hash-verified cleanup");

        // Redeploying codex only must leave WorkBuddy legacy files untouched.
        var codexOnly = PortableEngine.Preview(new DeploymentPlan(p, "design", ["codex"], []), _ => { });
        Require(!codexOnly.Edits.Any(e => e.Relative.StartsWith(".codebuddy/", StringComparison.OrdinalIgnoreCase)),
            "Unselected WorkBuddy legacy path is not touched");

        // Redeploying workbuddy cleans hash-verified legacy files, protects modified files, preserves CodeBuddy-owned files, and flags orphaned duplicates.
        var wbPlan = PortableEngine.Preview(new DeploymentPlan(p, "design", ["workbuddy"], []), _ => { });
        Require(wbPlan.Edits.Any(e => e.Relative == oldClean && e.After == null), "Hash-verified legacy WorkBuddy file scheduled for cleanup");
        Require(!wbPlan.Edits.Any(e => e.Relative == oldModified && e.After == null), "Locally modified legacy file is protected");
        Require(!wbPlan.Edits.Any(e => e.Relative == untrackedCodeBuddy), "Untracked CodeBuddy skill is never touched");
        Require(!wbPlan.Edits.Any(e => e.Relative == untrackedDup), "Untracked duplicate legacy file is not auto-deleted");
        Require(wbPlan.SkillSummary is { Cleaned: 1, SkippedModified: 1, DuplicateConflicts: 1 },
            $"Unexpected WorkBuddy summary: {wbPlan.SkillSummary}");
        PortableEngine.Apply(wbPlan, _ => { });
        Require(!File.Exists(Path.Combine(p, oldClean)), "Cleaned legacy file removed from disk");
        Require(!Directory.Exists(Path.Combine(p, ".codebuddy", "skills", "old-clean")), "Empty legacy skill dir pruned");
        Require(File.ReadAllText(Path.Combine(p, oldModified)) == "local edits", "Modified legacy file preserved");
        Require(File.Exists(Path.Combine(p, untrackedCodeBuddy)), "CodeBuddy own skill preserved");
        Require(File.Exists(Path.Combine(p, ".workbuddy", "skills", "new-skill", "SKILL.md")), "New WorkBuddy skill deployed");
        Console.WriteLine("PASS WorkBuddy desktop migration and hash-verified legacy cleanup");
    }
    finally { root.Delete(true); }
}

{
    // Comprehensive skill migration, nested cleanup, optional retention, folder-atomic protection, duplicate detection, and rollback safety.
    var root = Directory.CreateTempSubdirectory("agentenv-skill-cleanup-");
    try
    {
        var p = root.FullName;
        string At(string rel) => Path.Combine(p, rel.Replace('/', Path.DirectorySeparatorChar));
        void WriteRel(string rel, string text)
        {
            var full = At(rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text, new UTF8Encoding(false));
        }
        static string Sha(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        // Phase 1: Initial deployment (v1.0.0) with nested unity-timeline-share, retired required/optional skills, and kept optional skill.
        WriteRel("agentenv/env-common/env.json", """{"schema":1,"id":"common","label":"Common","version":"1.0.0"}""");
        WriteRel("agentenv/env-design/env.json", """{"schema":1,"id":"design","label":"Design","version":"1.0.0"}""");
        WriteRel("agentenv/env-design/skills/yc-design-acceptance/SKILL.md", "---\nname: yc-design-acceptance\ndescription: v1\n---\n# Accept");
        WriteRel("agentenv/env-design/skills/yc-design-acceptance/unity-timeline-share/SKILL.md", "---\nname: unity-timeline-share\ndescription: old nested\n---\n# Old nested");
        WriteRel("agentenv/env-design/skills/yc-design-acceptance/unity-timeline-share/scripts/helper.py", "print('v1')");
        WriteRel("agentenv/env-design/skills/retired-skill/SKILL.md", "---\nname: retired-skill\n---\n# Retired");
        WriteRel("agentenv/env-design/optional-skills/keep-opt/SKILL.md", "---\nname: keep-opt\n---\n# Keep opt");
        WriteRel("agentenv/env-design/optional-skills/retired-opt/SKILL.md", "---\nname: retired-opt\n---\n# Retired opt");
        WriteRel(".agents/skills/user-custom/SKILL.md", "---\nname: user-custom\n---\n# User installed");

        var initialPlan = PortableEngine.Preview(new DeploymentPlan(p, "design", ["codex"], ["keep-opt", "retired-opt"]), _ => { });
        Require(initialPlan.SkillSummary is { Added: 5, Updated: 0, Cleaned: 0, SkippedModified: 0, DuplicateConflicts: 0 },
            $"Unexpected initial summary: {initialPlan.SkillSummary}");
        PortableEngine.Apply(initialPlan, _ => { });
        Require(File.Exists(At(".agents/skills/yc-design-acceptance/unity-timeline-share/SKILL.md")), "Nested old skill deployed in v1");

        // Seed legacy WorkBuddy .codebuddy/skills files into portable.json as if v0.1.10 deployed them.
        var stateAfterV1 = PortableEngine.GetState(p);
        const string legacyTop = ".codebuddy/skills/unity-timeline-share/SKILL.md";
        const string legacyNested = ".codebuddy/skills/yc-design-acceptance/unity-timeline-share/SKILL.md";
        const string legacyTopBody = "---\nname: unity-timeline-share\n---\n# Legacy top";
        const string legacyNestedBody = "---\nname: unity-timeline-share\n---\n# Legacy nested";
        WriteRel(legacyTop, legacyTopBody);
        WriteRel(legacyNested, legacyNestedBody);
        stateAfterV1.Tools = ["codex", "workbuddy"];
        stateAfterV1.Files[legacyTop] = Sha(legacyTopBody);
        stateAfterV1.Files[legacyNested] = Sha(legacyNestedBody);
        File.WriteAllText(At(PortableEngine.StatePath), System.Text.Json.JsonSerializer.Serialize(stateAfterV1));

        // Phase 2: Migrate source to v2.1.1 (move unity-timeline-share to optional-skills, remove retired skills).
        WriteRel("agentenv/env-design/env.json", """{"schema":1,"id":"design","label":"Design","version":"2.1.1"}""");
        Directory.Delete(At("agentenv/env-design/skills/yc-design-acceptance/unity-timeline-share"), recursive: true);
        Directory.Delete(At("agentenv/env-design/skills/retired-skill"), recursive: true);
        Directory.Delete(At("agentenv/env-design/optional-skills/retired-opt"), recursive: true);
        WriteRel("agentenv/env-design/optional-skills/unity-timeline-share/SKILL.md", "---\nname: unity-timeline-share\ndescription: v2.1.1\n---\n# Latest");

        var migratePlan = PortableEngine.Preview(new DeploymentPlan(p, "design", ["codex", "workbuddy"], ["unity-timeline-share"]), _ => { });
        // Verify ordering: all non-delete edits come before delete edits, and StatePath is last.
        var firstDeleteIdx = migratePlan.Edits.ToList().FindIndex(e => e.After == null);
        var lastWriteIdx = migratePlan.Edits.ToList().FindLastIndex(e => e.After != null && e.Relative != PortableEngine.StatePath);
        Require(firstDeleteIdx > lastWriteIdx && migratePlan.Edits[^1].Relative == PortableEngine.StatePath,
            "New skill writes must execute before historical deletions, with portable.json last");
        Require(migratePlan.SkillSummary is { Cleaned: 5, SkippedModified: 0, DuplicateConflicts: 0 },
            $"Unexpected migration summary: {migratePlan.SkillSummary}");

        // Simulate failure while writing new version -> rollback must retain all old versions intact.
        try
        {
            PortableEngine.Apply(migratePlan, current =>
            {
                if (current == ".agents/skills/unity-timeline-share/SKILL.md")
                    throw new IOException("simulated write failure");
            });
            throw new Exception("Expected failure during migration apply");
        }
        catch (IOException ex) when (ex.Message == "simulated write failure") { }
        Require(File.Exists(At(".agents/skills/yc-design-acceptance/unity-timeline-share/SKILL.md")), "Failed deploy preserves old nested skill");
        Require(!File.Exists(At(".agents/skills/unity-timeline-share/SKILL.md")), "Failed deploy rolls back new skill");

        // Now apply cleanly.
        PortableEngine.Apply(migratePlan, _ => { });
        Require(File.Exists(At(".agents/skills/unity-timeline-share/SKILL.md")), "Latest skill deployed to .agents/skills");
        Require(File.Exists(At(".workbuddy/skills/unity-timeline-share/SKILL.md")), "Latest skill deployed to .workbuddy/skills");
        Require(!Directory.Exists(At(".agents/skills/yc-design-acceptance/unity-timeline-share")), "Old nested skill and empty dir cleaned");
        Require(!Directory.Exists(At(".codebuddy")), "Legacy .codebuddy skills cleaned and empty dir pruned");
        Require(!Directory.Exists(At(".agents/skills/retired-skill")), "Retired required skill cleaned");
        Require(!Directory.Exists(At(".agents/skills/retired-opt")), "Retired optional skill cleaned");
        Require(File.Exists(At(".agents/skills/keep-opt/SKILL.md")), "Unselected existing optional skill preserved");
        Require(File.Exists(At(".agents/skills/user-custom/SKILL.md")), "User-installed skill untouched");

        var stateAfterV2 = PortableEngine.GetState(p);
        Require(!stateAfterV2.Files.Keys.Any(k => k.Contains("retired-skill") || k.Contains("retired-opt") ||
            k.Contains("yc-design-acceptance/unity-timeline-share") || k.StartsWith(".codebuddy/", StringComparison.OrdinalIgnoreCase)),
            "portable.json cleaned up in sync with disk");

        // Phase 3: Repeat deployment is idempotent.
        var repeatPlan = PortableEngine.Preview(new DeploymentPlan(p, "design", ["codex", "workbuddy"], ["unity-timeline-share"]), _ => { });
        Require(repeatPlan.Edits.All(e => e.Relative == PortableEngine.StatePath), "Repeat deploy has no file edits");
        Require(repeatPlan.SkillSummary is { Added: 0, Updated: 0, Cleaned: 0, SkippedModified: 0, DuplicateConflicts: 0 },
            $"Repeat deploy summary should be all zero: {repeatPlan.SkillSummary}");

        // Phase 4: Local modification in an old skill protects the ENTIRE old skill folder and triggers duplicate conflict warning.
        WriteRel("agentenv/env-design/skills/old-mod/SKILL.md", "---\nname: shared-skill\n---\n# Old");
        WriteRel("agentenv/env-design/skills/old-mod/scripts/run.py", "print('keep me')");
        var modSetup = PortableEngine.Preview(new DeploymentPlan(p, "design", ["codex"], ["unity-timeline-share"]), _ => { });
        PortableEngine.Apply(modSetup, _ => { });
        WriteRel(".agents/skills/old-mod/SKILL.md", "---\nname: shared-skill\n---\n# User edited");

        Directory.Delete(At("agentenv/env-design/skills/old-mod"), recursive: true);
        WriteRel("agentenv/env-design/skills/new-mod/SKILL.md", "---\nname: shared-skill\n---\n# New");
        var dupPlan = PortableEngine.Preview(new DeploymentPlan(p, "design", ["codex"], ["unity-timeline-share"]), _ => { });
        Require(!dupPlan.Edits.Any(e => e.Relative.StartsWith(".agents/skills/old-mod/", StringComparison.OrdinalIgnoreCase)),
            "Modified old skill protects its entire folder including unmodified scripts");
        Require(dupPlan.SkillSummary is { Added: 1, Cleaned: 0, SkippedModified: 1, DuplicateConflicts: 1 },
            $"Unexpected modified+duplicate summary: {dupPlan.SkillSummary}");
        PortableEngine.Apply(dupPlan, _ => { });
        Require(File.Exists(At(".agents/skills/old-mod/scripts/run.py")), "Unmodified helper inside modified old skill preserved");
        Require(File.Exists(At(".agents/skills/new-mod/SKILL.md")), "New renamed skill deployed");

        var doctor = PortableEngine.Diagnose(p, p, "design", ["codex"], shared: false);
        Require(doctor.Rows.Any(r => r.Status == Health.Attention && r.Name.Contains("shared-skill")),
            "Doctor reports duplicate skill name conflict");
        Console.WriteLine("PASS skill migration cleanup, optional retention, folder protection, duplicate detection and rollback");
    }
    finally { root.Delete(true); }
}

var probe = Directory.CreateTempSubdirectory("agentenv-ps-");
try
{
    var script = Path.Combine(probe.FullName, "setup test.ps1");
    var setup = new ToolSetupPlan("probe", "probe", "setup test.ps1", ["-Apply", "-Name", "a'; exit 3; #"], ["test"], "id", null);
    async Task<ToolSetupResult> Run(string body)
    {
        File.WriteAllText(script, "param([switch]$Apply, [string]$Name)\n" + body);
        return await PortableEngine.RunPowerShellAsync(probe.FullName, script, setup, "pwsh");
    }
    var success = await Run("if (!$Apply -or $Name -ne \"a'; exit 3; #\") { exit 4 }; 'x' * 5000; exit 0");
    Require(success.Ok, success.Message);
    var error = await Run("[Console]::Error.WriteLine('fixture-error'); exit 37");
    Require(!error.Ok && error.Message.Contains("37") && error.Message.Contains("fixture-error"), error.Message);
    var silent = await Run("[Environment]::Exit(0)");
    Require(!silent.Ok && silent.Message.Contains("未收到脚本完成标记") && silent.Message.Contains("退出码 0")
        && silent.Message.Contains("setup test.ps1"), silent.Message);
    var missing = await Run("throw 'fixture-throw'");
    Require(!missing.Ok && missing.Message.Contains("fixture-throw"), missing.Message);
    Console.WriteLine("PASS PowerShell completion, silent exit, arguments and failure diagnostics");
}
finally { probe.Delete(true); }

{
    var auth = PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"browser_auth","title":"Login","url":"https://open.feishu.cn/page/cli?user_code=AB12","hint":"Confirm in browser","inputPlaceholder":"Paste callback URL","autoOpen":true}""");
    Require(auth != null && auth.Type == "browser_auth" && auth.Title == "Login" && auth.InputPlaceholder == "Paste callback URL" && auth.AutoOpen, "Valid HTTPS browser_auth prompt");
    var local = PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"browser_auth","url":"http://127.0.0.1:8765/callback"}""");
    Require(local != null && local.Type == "browser_auth", "Localhost HTTP callback URL allowed");
    var clear = PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"clear"}""");
    Require(clear != null && clear.Type == "clear", "Clear prompt parsed");
    var choice = PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"choice","title":"Pick","options":[{"id":"existing","label":"Use existing"},{"id":"new","label":"Create new"}]}""");
    Require(choice != null && choice.Type == "choice" && choice.Options?.Length == 2, "Choice prompt parsed");
    var form = PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"form","title":"Credentials","fields":[{"id":"app_id","label":"App ID"},{"id":"app_secret","label":"App Secret","secret":true}],"submitLabel":"Save"}""");
    Require(form != null && form.Type == "form" && form.Fields?.Length == 2 && form.Fields[1].Secret && form.SubmitLabel == "Save", "Form prompt parsed");
    Require(PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"choice","options":[]}""") == null, "Empty choice options rejected");
    Require(PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"form","fields":[]}""") == null, "Empty form fields rejected");
    Require(PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"browser_auth","url":"http://example.com/auth"}""") == null, "Non-localhost HTTP rejected");
    Require(PortableEngine.TryParsePrompt("""AGENTENV_PROMPT:{"type":"browser_auth","url":"file:///C:/Windows/calc.exe"}""") == null, "file:// scheme rejected");
    Require(PortableEngine.TryParsePrompt("plain output line") == null, "Plain output ignored");
    Console.WriteLine("PASS interactive setup prompt parsing and URL validation");
}
