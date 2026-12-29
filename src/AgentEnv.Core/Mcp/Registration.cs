using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentEnv;

// Shared ownership, conflict preservation and planning; native entry shapes live in Clients/.
internal static partial class PortableEngine
{
    private static void PrepareClientMcp(string root, ClientAdapter adapter, Dictionary<string, McpServer> desired, InstallState previous,
        InstallState state, List<FileEdit> edits, List<ManualIssue> manual, List<string> recoveries, List<FileEdit> watch,
        IReadOnlySet<string> selected, List<McpOverride> overrides, List<FileEdit> backups, List<CapabilityChange> registrations)
    {
        if (adapter.Codec == null) return;
        var path = adapter.Mcp;
        var tool = adapter.Id;
        var old = previous.Mcp.TryGetValue(tool, out var existing) ? existing : new();
        var localIssues = new List<ManualIssue>();
        var candidates = new List<McpOverride>();
        var changes = new List<CapabilityChange>();
        var replaced = false;
        bool Offer(string id)
        {
            var key = $"{tool}/{id}";
            candidates.Add(new(key, path, id));
            return selected.Contains(key) && (replaced = true);
        }
        var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        byte[]? before = null;
        byte[]? after = null;
        var recovered = false;
        const string checkAgain = "在客户端配置中解决冲突，再重新检查；安装器不会替换手工配置。";
        try
        {
            before = Read(root, path);
            if (desired.Count == 0 && old.Count == 0) return;
            after = before;
            if (adapter.Codec is ManagedTableMcpFormat table)
            {
                var original = Text(before);
                var managed = MarkedBody(original, McpBegin, McpEnd);
                var normalized = managed == null ? "" : Normalize(managed);
                var ownershipExists = old.TryGetValue("@body", out var recorded);
                string SerializeBlock(IEnumerable<KeyValuePair<string, McpServer>> items) =>
                    string.Join("\n\n", items.Select(kv => table.Entry(kv.Key, kv.Value)));
                if (!ownershipExists && normalized.Length != 0 && normalized != SerializeBlock(desired))
                    throw new InvalidDataException("客户端的托管 MCP 块缺少记录，且与本次配置不同，整块保留。");
                var outside = managed == null ? original : ReplaceBlock(original, McpBegin, McpEnd, "");
                var manualIds = InspectMcpTables(outside, table.Table);
                var managedIds = InspectMcpTables(normalized, table.Table);
                foreach (var id in desired.Keys.Where(id => manualIds.Contains(id) && !managedIds.Contains(id)))
                {
                    var span = ReplaceableMcpTable(original, table.Table, id);
                    if (span == null || !Offer(id)) continue;
                    original = original.Remove(span.Index, span.Length);
                    manualIds.Remove(id);
                }

                string body;
                if (ownershipExists && Normalize(recorded!) != normalized)
                {
                    if (!TrySplitManagedMcpTables(recorded!, table.Table, out var baseline) || !TrySplitManagedMcpTables(normalized, table.Table, out var actual) ||
                        actual.Keys.Any(manualIds.Contains))
                        throw new InvalidDataException("客户端的托管 MCP 块已修改且无法安全按条拆分，整块保留。");

                    var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    // Absence is not a competing edit: selected entries can be redeployed,
                    // but existing local definitions (including outside the block) still win.
                    foreach (var id in actual.Keys)
                        if (baseline.GetValueOrDefault(id) != actual.GetValueOrDefault(id))
                        {
                            keep.Add(id);
                            localIssues.Add(new(path, id, "此 MCP 有本机修改或新增内容，已保留本机配置；其余条目仍可部署。", checkAgain));
                        }

                    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var receipt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var id in keep)
                    {
                        if (actual.TryGetValue(id, out var local)) result.Add(id, local);
                        if (baseline.TryGetValue(id, out var owned)) receipt.Add(id, owned);
                    }
                    foreach (var kv in desired)
                    {
                        if (keep.Contains(kv.Key)) continue;
                        if (manualIds.Contains(kv.Key))
                            localIssues.Add(new(path, kv.Key, "存在同名的手工 MCP 注册，已跳过此项。", checkAgain));
                        else
                        {
                            var written = table.Entry(kv.Key, kv.Value);
                            result.Add(kv.Key, written);
                            receipt.Add(kv.Key, written);
                        }
                    }
                    var order = actual.Keys.Concat(result.Keys).Distinct(StringComparer.OrdinalIgnoreCase);
                    body = string.Join("\n\n", order.Where(result.ContainsKey).Select(id => result[id]));
                    if (receipt.Count > 0) next["@body"] = string.Join("\n\n", receipt.Values);
                    else if (keep.Count > 0) next["@body"] = ""; // Distinguish a known unowned block from a lost receipt.
                }
                else
                {
                    var valid = new List<KeyValuePair<string, McpServer>>();
                    foreach (var kv in desired)
                    {
                        if (manualIds.Contains(kv.Key))
                            localIssues.Add(new(path, kv.Key, "存在同名的手工 MCP 注册，已跳过此项。", checkAgain));
                        else valid.Add(kv);
                    }
                    body = SerializeBlock(valid);
                    if (body.Length != 0) next["@body"] = body;
                    recovered = normalized.Length != 0 && !ownershipExists && normalized == body;
                }
                if (normalized != body || replaced)
                {
                    after = Utf8.GetBytes(ReplaceBlock(original, McpBegin, McpEnd, body));
                    if (TrySplitManagedMcpTables(normalized, table.Table, out var from) &&
                        TrySplitManagedMcpTables(body, table.Table, out var to))
                        foreach (var id in from.Keys.Union(to.Keys, StringComparer.OrdinalIgnoreCase))
                            if (from.GetValueOrDefault(id) != to.GetValueOrDefault(id))
                                changes.Add(new("MCP", id, !to.ContainsKey(id) ? "移除" :
                                    from.ContainsKey(id) || selected.Contains($"{tool}/{id}") ? "更新" : "新增"));
                }
            }
            else
            {
                if (adapter.AlternateMcpPath is { } alternate && Read(root, alternate) != null)
                    throw new InvalidDataException($"检测到 {alternate}，无法安全保留其中的优先级与注释，未修改注册文件。");
                var document = (before == null ? new JsonObject() : JsonNode.Parse(Text(before)) as JsonObject)
                    ?? throw new InvalidDataException("客户端配置不是 JSON 对象，整份保留。");
                var format = (JsonMcpFormat)adapter.Codec;
                var entries = format.Registry(document, create: true)!;
                var unsupported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in desired)
                {
                    if (format.WhyUnsupported(entry.Value) is not { } reason) continue;
                    unsupported.Add(entry.Key);
                    localIssues.Add(new(path, entry.Key, reason,
                        "此项未自动写入。请确认客户端支持的认证方式；不要将明文凭据写进共享环境包。"));
                }
                var changed = false;
                var modified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in old)
                {
                    if (unsupported.Contains(item.Key))
                    {
                        next[item.Key] = item.Value;
                        continue;
                    }
                    if (!entries.ContainsKey(item.Key)) continue;
                    if (!JsonNode.DeepEquals(entries[item.Key], JsonNode.Parse(item.Value)))
                    {
                        modified.Add(item.Key);
                        next[item.Key] = item.Value;
                        localIssues.Add(new(path, item.Key, "已托管的 MCP 注册有本地改动，保留本机配置。", checkAgain));
                        continue;
                    }
                    if (!desired.ContainsKey(item.Key))
                    {
                        changes.Add(new("MCP", item.Key, "移除"));
                        entries.Remove(item.Key);
                        changed = true;
                    }
                }
                foreach (var item in desired)
                {
                    if (modified.Contains(item.Key) || unsupported.Contains(item.Key)) continue;
                    var model = format.Entry(item.Value);
                    // Do not claim a manual entry even if it already matches the desired registration.
                    var matches = entries.Select(kv => kv.Key)
                        .Where(key => string.Equals(key, item.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var matchingKey = matches.FirstOrDefault();
                    if (matchingKey != null && !old.ContainsKey(matchingKey))
                    {
                        if (JsonNode.DeepEquals(entries[matchingKey], model)) continue;
                        if (matches.Length != 1 || entries[matchingKey] is not JsonObject || !Offer(item.Key))
                        {
                            localIssues.Add(new(path, item.Key, "存在同名的手工 MCP 注册，已跳过此项。", checkAgain));
                            continue;
                        }
                        if (matchingKey != item.Key) entries.Remove(matchingKey);
                    }
                    if (!JsonNode.DeepEquals(entries[item.Key], model))
                    {
                        changes.Add(new("MCP", item.Key, matchingKey == null ? "新增" : "更新"));
                        entries[item.Key] = model;
                        changed = true;
                    }
                    next[item.Key] = model.ToJsonString();
                }
                if (changed) after = Utf8.GetBytes(document.ToJsonString(Json) + "\n");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (old.Count > 0) state.Mcp[tool] = new(old, StringComparer.OrdinalIgnoreCase);
            manual.Add(new(path, null, ex is InvalidDataException ? ex.Message : "无法安全读取或解析此客户端的 MCP 配置，整份保留。", checkAgain));
            return;
        }
        overrides.AddRange(candidates);
        if (replaced && before != null) backups.Add(new(path, before, after));
        if (next.Count > 0) state.Mcp[tool] = next;
        if (!Same(before, after))
        {
            edits.Add(new(path, before, after));
            if (changes.Count == 0) changes.Add(new("MCP", adapter.Label + " 注册配置", "更新"));
            registrations.AddRange(changes);
        }
        else if (next.Count > 0 || candidates.Count > 0) watch.Add(new(path, before, before));
        if (recovered) recoveries.Add($"{path} · 恢复 MCP 托管记录");
        manual.AddRange(localIssues);
    }

    // Only remove a standalone, unambiguous table of JSON-compatible TOML values.
    private static Match? ReplaceableMcpTable(string config, string table, string id)
    {
        if (config.Contains(new string('"', 3), StringComparison.Ordinal) ||
            config.Contains(new string((char)39, 3), StringComparison.Ordinal)) return null;
        var t = Regex.Escape(table);
        var k = Regex.Escape(id);
        if (Regex.Matches(config, $@"(?im)^[ \t]*\[\[?[ \t]*(?:{t}|""{t}""|'{t}')[ \t]*\.[ \t]*(?:{k}|""{k}""|'{k}')(?=[ \t.\]])").Count != 1)
            return null;
        var match = Regex.Match(config, $@"(?m)^\[{t}\.{k}\][ \t]*\r?\n(?<values>(?:[ \t]*(?:command|args|url)[ \t]*=[^\r\n]+(?:\r?\n|\z))+)");
        if (!match.Success || !Regex.IsMatch(config[(match.Index + match.Length)..],
            @"\A(?:[ \t]*(?:#[^\r\n]*)?\r?\n)*[ \t]*(?:\[|#[^\r\n]*\z|\z)")) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in Normalize(match.Groups["values"].Value).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('=', 2);
            var key = parts[0].Trim();
            if (!keys.Add(key)) return null;
            try
            {
                using var value = JsonDocument.Parse(parts[1].Trim());
                var json = value.RootElement;
                if (key == "args" ? json.ValueKind != JsonValueKind.Array ||
                    json.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String) : json.ValueKind != JsonValueKind.String)
                    return null;
            }
            catch (JsonException) { return null; }
        }
        return keys.Contains("command") || keys.Contains("url") ? match : null;
    }

    // Intentionally prefer a whole-file fallback to splitting noncanonical TOML.
    // We support separate bare-ID tables with single-line values; no multiline,
    // nested tables, comments or dotted keys in the editable managed area.
    private static bool TrySplitManagedMcpTables(string input, string table, out Dictionary<string, string> entries)
    {
        entries = new(StringComparer.OrdinalIgnoreCase);
        var text = Regex.Replace(Normalize(input), @"\A(?:[ \t]*\n)+", "");
        if (text.Length == 0) return true;
        if (text.Contains(new string('"', 3), StringComparison.Ordinal) || text.Contains(new string((char)39, 3), StringComparison.Ordinal))
            return false;
        var headers = Regex.Matches(text, @"(?m)^\[" + Regex.Escape(table) + @"\.(?<id>[a-z0-9][a-z0-9_-]{0,63})\][ \t]*$");
        if (headers.Count == 0 || headers[0].Index != 0) return false;
        try
        {
            if (InspectMcpTables(text, table).Count != headers.Count) return false;
            for (var i = 0; i < headers.Count; i++)
            {
                var header = headers[i];
                var end = i + 1 < headers.Count ? headers[i+1].Index : text.Length;
                var block = text[header.Index..end].TrimEnd('\n');
                var lines = block.Split('\n').Skip(1).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
                if (lines.Length == 0 || lines.Any(line => !Regex.IsMatch(line, @"^[ \t]*[A-Za-z0-9_-]+[ \t]*=[ \t]*.+$")) ||
                    !entries.TryAdd(header.Groups["id"].Value, block)) return false;
            }
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    private static HashSet<string> InspectMcpTables(string config, string table)
    {
        // This is a structural safety check, not a TOML serializer: all user bytes outside
        // the managed block stay intact. Reject ambiguous representations of the MCP registry.
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var key = Regex.Escape(table);
        var firstKey = "(?:" + key + "|\"" + key + "\"|'" + key + "')";
        var rootMcp = Regex.Match(config, @"(?m)^[ \t]*" + firstKey + @"[ \t]*[.=]");
        if (rootMcp.Success) throw new InvalidDataException("TOML 使用行内表或点号定义 MCP，无法安全区分条目。");
        var mcpHeader = new Regex(@"^[ \t]*\[[ \t]*" + firstKey + @"[ \t]*\.[ \t]*(?:""(?<id>[^""\\]+)""|'(?<id>[^']+)'|(?<id>[A-Za-z0-9_-]+))(?=[ \t]*[.\]])");
        var mcpPrefix = new Regex(@"^[ \t]*\[\[?[ \t]*" + firstKey + @"(?=[ \t.\]])");
        var syntax = new Regex(@"^[ \t]*(?:\[\[?(?:[^\r\n]+)\]\]?[ \t]*(?:#.*)?|(?:[A-Za-z0-9_-]+|""[^""]+""|'[^']+')\s*(?:[.=].*))$");
        var tableHeaders = new HashSet<string>(StringComparer.Ordinal);
        var containers = new Stack<char>();
        string? multiline = null;
        foreach (var line in Normalize(config).Split('\n'))
        {
            var start = line.TrimStart();
            if (multiline == null && containers.Count == 0)
            {
                if (start.Length == 0 || start[0] == '#') continue;
                if (!syntax.IsMatch(line)) throw new InvalidDataException("TOML 结构无法安全识别，未修改配置。");
                if (start.StartsWith("[", StringComparison.Ordinal))
                {
                    var header = start[..(start.LastIndexOf(']') + 1)].Trim();
                    if (!header.StartsWith("[[", StringComparison.Ordinal) && !tableHeaders.Add(header))
                        throw new InvalidDataException("TOML 有重复表，未修改配置。");
                    if (mcpPrefix.IsMatch(line))
                    {
                        var id = mcpHeader.Match(line);
                        if (!id.Success) throw new InvalidDataException("MCP 表结构无法安全识别，未修改配置。");
                        ids.Add(id.Groups["id"].Value);
                    }
                    continue;
                }
                var eq = start.IndexOf('=');
                var raw = eq < 0 ? "" : start[(eq+1)..].TrimStart();
                if (raw.Length == 0 || raw.StartsWith("#", StringComparison.Ordinal))
                    throw new InvalidDataException("TOML 有缺少值的配置，未修改该文件。");
                if (raw[0] is not ('"' or '\'' or '[' or '{') &&
                    !Regex.IsMatch(raw.Split('#',2)[0].Trim(), @"^(?:true|false|[+-]?(?:inf|nan|[0-9][0-9A-Za-z_:.+\- \t]*))$"))
                    throw new InvalidDataException("TOML 包含无法安全识别的值，未修改该文件。");
            }
            char quote = '\0';
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                if (multiline != null)
                {
                    if (multiline[0] == '"' && ch == '\\') { i++; continue; }
                    if (line.AsSpan(i).StartsWith(multiline.AsSpan(), StringComparison.Ordinal))
                    { i += 2; multiline = null; }
                    continue;
                }
                if (quote != '\0')
                {
                    if (quote == '"' && ch == '\\') { i++; continue; }
                    if (ch == quote) quote = '\0';
                    continue;
                }
                if (ch == '#') break;
                if (ch == '"' || ch == '\'')
                {
                    if (i + 2 < line.Length && line[i+1] == ch && line[i+2] == ch)
                    { multiline = new string(ch,3); i += 2; }
                    else quote = ch;
                }
                else if (ch == '[' || ch == '{') containers.Push(ch);
                else if ((ch == ']' || ch == '}') && (!containers.TryPop(out var opening) ||
                    (ch == ']' ? opening != '[' : opening != '{')))
                    throw new InvalidDataException("TOML 的括号不配对，未修改配置。");
            }
            if (quote != '\0') throw new InvalidDataException("TOML 的引号不配对，未修改配置。");
        }
        if (multiline != null || containers.Count != 0) throw new InvalidDataException("TOML 有未结束的字符串或容器，未修改配置。");
        return ids;
    }


}
