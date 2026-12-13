using System.Text.Json.Nodes;

namespace AgentEnv;

[BundledMcpCodec("bundled/trae")]
internal sealed class TraeMcp : JsonMcpFormat
{
    // TRAE project files document workspaceFolder only, not environment variable interpolation.
    internal override string? WhyUnsupported(McpServer server) =>
        server.BearerTokenEnv != null ? "TRAE 项目配置没有可确认的环境变量凭据引用；请在客户端手工完成认证。" : null;
    protected override JsonObject Remote(McpServer server) => new() { ["url"] = server.Url };
}