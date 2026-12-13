namespace AgentEnv;

// Preserve the project's existing registry layout; prefer the grouped V2 layout for new configs.
[BundledMcpCodec("bundled/opencode")]
internal sealed class OpenCodeMcp() : CommandArrayMcpFormat(null) { }