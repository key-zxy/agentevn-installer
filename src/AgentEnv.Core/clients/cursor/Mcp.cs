using System.Text.Json.Nodes;

namespace AgentEnv;

[BundledMcpCodec("bundled/cursor")]
internal sealed class CursorMcp : JsonMcpFormat
{
    internal override string? WhyUnsupported(McpServer server) => null;
    protected override JsonObject Remote(McpServer server)
    {
        var entry = new JsonObject { ["url"] = server.Url };
        if (server.BearerTokenEnv is { } token) entry["headers"] = Headers("$" + "{env:" + token + "}");
        return entry;
    }
}