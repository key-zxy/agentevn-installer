using System.Text.Json.Nodes;

namespace AgentEnv;

[BundledMcpCodec("bundled/antigravity")]
internal sealed class AntigravityMcp : JsonMcpFormat
{
    // Antigravity mcp_config.json documents OAuth, Google credentials and literal headers, not env var interpolation.
    internal override string? WhyUnsupported(McpServer server) =>
        server.BearerTokenEnv != null ? "Antigravity 的项目配置未确认支持环境变量凭据引用；请在客户端完成认证。" : null;
    protected override JsonObject Remote(McpServer server) => new() { ["serverUrl"] = server.Url };
}
