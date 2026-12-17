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
