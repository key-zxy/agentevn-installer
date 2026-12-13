using System.Text.Json.Nodes;

namespace AgentEnv;

[BundledMcpCodec("bundled/oh-my-pi")]
internal sealed class OmpMcp : JsonMcpFormat
{
    internal override string? WhyUnsupported(McpServer server) => null;
    protected override JsonObject Remote(McpServer server)
    {
        var entry = new JsonObject { ["type"] = "http", ["url"] = server.Url };
        if (server.BearerTokenEnv is { } token) entry["headers"] = Headers("$" + "{" + token + "}");
        return entry;
    }
}