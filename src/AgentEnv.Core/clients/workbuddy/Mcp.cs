using System.Text.Json.Nodes;

namespace AgentEnv;

[BundledMcpCodec("bundled/workbuddy")]
internal sealed class WorkBuddyMcp : JsonMcpFormat
{
    // Connector token placeholders rely on token-schema.json, not on the ordinary project config.
    internal override string? WhyUnsupported(McpServer server) =>
        server.BearerTokenEnv != null ? "WorkBuddy 的项目配置未确认支持环境变量凭据引用；请在客户端完成认证。" : null;
    protected override JsonObject Remote(McpServer server) => new() { ["type"] = "streamableHttp", ["url"] = server.Url };
}