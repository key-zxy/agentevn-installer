using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentEnv;

internal enum McpConfigContainer { JsonRegistry, ManagedTable }
internal interface IMcpClientCodec
{
    McpConfigContainer Container { get; }
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
internal sealed class BundledMcpCodecAttribute(string key) : Attribute
{
    internal string Key { get; } = key;
}

internal abstract class JsonMcpFormat : IMcpClientCodec
{
    public McpConfigContainer Container => McpConfigContainer.JsonRegistry;
    internal virtual JsonObject? Registry(JsonObject document, bool create) => Object(document, "mcpServers", create);
    internal JsonObject Entry(McpServer server) => server.Transport == McpTransport.Stdio ? Local(server) : Remote(server);
    internal virtual string? WhyUnsupported(McpServer server) =>
        server.Transport == McpTransport.StreamableHttp ? "此客户端未声明在线 MCP 支持，保留本机配置。" : null;
    protected virtual JsonObject Local(McpServer server) =>
        new() { ["command"] = server.Command, ["args"] = Args(server.Args) };
    protected virtual JsonObject Remote(McpServer server) => throw new NotSupportedException();
    protected static JsonArray Args(System.Collections.Generic.IEnumerable<string> values) =>
        new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    protected static JsonObject? Object(JsonObject parent, string name, bool create)
    {
        if (parent[name] is JsonObject obj) return obj;
        if (parent.ContainsKey(name))
            throw new InvalidDataException($"MCP 配置的 {name} 不是对象，整份保留。");
        if (!create) return null;
        obj = new JsonObject();
        parent[name] = obj;
        return obj;
    }

    protected static JsonObject Headers(string variableReference) =>
        new() { ["Authorization"] = "Bearer " + variableReference };
}

internal class ManagedTableMcpFormat : IMcpClientCodec
{
    public McpConfigContainer Container => McpConfigContainer.ManagedTable;
    internal virtual string Table => "mcp_servers";
    internal virtual string Entry(string id, McpServer value)
    {
        var table = $"[{Table}.{id}]\n";
        if (value.Transport == McpTransport.StreamableHttp)
            return table + $"url = {JsonSerializer.Serialize(value.Url)}" +
                (value.BearerTokenEnv is { } token ? $"\nbearer_token_env_var = {JsonSerializer.Serialize(token)}" : "");
        var args = string.Join(", ", value.Args.Select(a => JsonSerializer.Serialize(a)));
        return table + $"command = {JsonSerializer.Serialize(value.Command)}\nargs = [{args}]";
    }
}

internal class HttpJsonMcpFormat : JsonMcpFormat
{
    internal override string? WhyUnsupported(McpServer server) => null;
    protected override JsonObject Remote(McpServer server)
    {
        var entry = new JsonObject { ["type"] = "http", ["url"] = server.Url };
        if (server.BearerTokenEnv is { } token) entry["headers"] = Headers("$" + "{" + token + "}");
        return entry;
    }
}

/// <summary>The shared command-array dialect, with an optional nested server registry.</summary>
internal class CommandArrayMcpFormat(bool? grouped) : JsonMcpFormat
{
    internal override JsonObject? Registry(JsonObject document, bool create)
    {
        var mcp = Object(document, "mcp", create);
        if (mcp == null) return null;
        var knownOptions = new[] { "servers", "enabled" };
        var hasFlat = mcp.Any(pair => !knownOptions.Contains(pair.Key) ||
            pair.Value is JsonObject entry && entry.ContainsKey("type"));
        var hasGrouped = mcp["servers"] is JsonObject servers && !servers.ContainsKey("type");
        if (hasGrouped && hasFlat)
            throw new InvalidDataException("混用了平铺和分组 MCP 结构，已保留原文件。");
        if ((grouped == true && hasFlat) || (grouped == false && hasGrouped))
            throw new InvalidDataException("MCP 配置与适配清单声明的结构不一致，已保留原文件。");
        return (grouped ?? !hasFlat) ? Object(mcp, "servers", create) : mcp;
    }

    internal override string? WhyUnsupported(McpServer server) => null;
    protected override JsonObject Local(McpServer server) =>
        new() { ["type"] = "local", ["command"] = Args(server.Args.Prepend(server.Command!)) };
    protected override JsonObject Remote(McpServer server)
    {
        var entry = new JsonObject { ["type"] = "remote", ["url"] = server.Url };
        if (server.BearerTokenEnv is { } token)
        {
            entry["oauth"] = false;
            entry["headers"] = Headers("{env:" + token + "}");
        }
        return entry;
    }
}

internal static class McpCodecs
{
    // Discover only code included at build time in this assembly. Never load a DLL/script from user data.
    private static readonly Lazy<IReadOnlyDictionary<string, IMcpClientCodec>> Bundled = new(() =>
    {
        var result = new Dictionary<string, IMcpClientCodec>(StringComparer.Ordinal);
        foreach (var type in typeof(McpCodecs).Assembly.GetTypes())
        {
            var key = type.GetCustomAttribute<BundledMcpCodecAttribute>()?.Key;
            if (key == null) continue;
            if (type.IsAbstract || !typeof(IMcpClientCodec).IsAssignableFrom(type) ||
                Activator.CreateInstance(type, nonPublic: true) is not IMcpClientCodec codec ||
                !result.TryAdd(key, codec))
                throw new InvalidOperationException($"安装器内置的 MCP 适配实现无效或重复：{key}");
        }
        return result;
    });

    internal static IMcpClientCodec? Resolve(McpShape shape, string? key)
    {
        if (key == null) return shape switch
        {
            McpShape.None => null,
            McpShape.CodexToml => new ManagedTableMcpFormat(),
            McpShape.OpenCodeJson => new CommandArrayMcpFormat(false),
            McpShape.OpenCodeV2Json => new CommandArrayMcpFormat(true),
            McpShape.JsonHttp => new HttpJsonMcpFormat(),
            _ => new LocalOnlyMcp()
        };
        if (!Bundled.Value.TryGetValue(key, out var bundled) ||
            (shape == McpShape.CodexToml ? bundled.Container != McpConfigContainer.ManagedTable || bundled is not ManagedTableMcpFormat :
                shape == McpShape.None || bundled.Container != McpConfigContainer.JsonRegistry || bundled is not JsonMcpFormat))
            throw new InvalidDataException($"找不到匹配的内置 MCP 实现：{key}");
        return bundled;
    }

    private sealed class LocalOnlyMcp : JsonMcpFormat { }
}