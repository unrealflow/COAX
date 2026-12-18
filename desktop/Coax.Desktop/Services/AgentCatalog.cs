using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>
/// <c>~/.chatacp/agents.json</c> 里 <c>agents.&lt;id&gt;</c> 的一个预设。
/// <see cref="Command"/> / <see cref="Args"/> 是逐字命令行，交给
/// <see cref="Coax.Acp.GrokLaunchOptions.CommandOverride"/> 直接 spawn。
/// </summary>
public sealed record AgentPreset(
    string Id,
    string DisplayName,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyList<JsonObject> McpServers,
    string? FsBridge = null,
    bool? McpTools = null,
    bool? Wci = null,
    bool? McpWorkers = null)
{
    /// <summary>
    /// <c>acpFsBridge</c> 归一化成 ACP 的两个能力位（read/write）。
    /// Grok 需要读写同时为真才会启用 AcpSessionFs，预设若写 writeOnly 由调用方自行承担。
    /// </summary>
    public (bool Read, bool Write) FsBridgeCaps => FsBridge?.ToLowerInvariant() switch
    {
        "never" => (false, false),
        "readonly" or "read" => (true, false),
        "writeonly" or "write" => (false, true),
        "always" or "auto" => (true, true),
        _ => (true, true),
    };

    /// <summary>下拉没有 ItemTemplate 时 Avalonia 取 ToString（对齐 nx 的 `displayName ?? name`）。</summary>
    public override string ToString() => DisplayName;
}

/// <summary>
/// 读与 ChatACP 同一份 <c>agents.json</c>，把 <c>agents</c> 段转成页头 AGENT 下拉的候选项。
/// 缺文件、缺字段、类型不符都退化成空列表 / 空串（不抛）：启动路径上一个坏预设
/// 不该把整个 app 挡在门外，调用方各自兜底。
/// </summary>
public static class AgentCatalog
{
    /// <summary>读出全部预设；<paramref name="defaultId"/> 是 <c>defaultAgent</c>（可能为 null）。</summary>
    public static IReadOnlyList<AgentPreset> Load(out string? defaultId)
        => Parse(SharedConfig.AgentsReadOnly.Root, out defaultId);

    /// <summary>解析一份 agents.json 根对象（测试与取证可直接喂内存 JSON）。</summary>
    public static IReadOnlyList<AgentPreset> Parse(JsonObject root, out string? defaultId)
    {
        defaultId = Str(root, "defaultAgent");

        var list = new List<AgentPreset>();
        if (root["agents"] is not JsonObject agents) return list;

        foreach (var kv in agents)
        {
            if (kv.Value is not JsonObject preset) continue;
            var command = Str(preset, "command");
            if (string.IsNullOrWhiteSpace(command)) continue;

            var args = new List<string>();
            if (preset["args"] is JsonArray declared)
            {
                foreach (var a in declared)
                {
                    if (a is JsonValue av && av.TryGetValue<string>(out var s)) args.Add(s);
                }
            }

            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            if (preset["env"] is JsonObject declaredEnv)
            {
                foreach (var e in declaredEnv)
                {
                    if (e.Value is JsonValue ev && ev.TryGetValue<string>(out var s)) env[e.Key] = s;
                }
            }

            var name = Str(preset, "displayName");
            // per-agent 开关（ChatACP agents.json 同名字段）：fs 反向桥、内置 tools MCP、
            // WCI、workers MCP。未写时保持全局默认（null = 继承）。
            var fsBridge = Str(preset, "acpFsBridge") ?? Str(preset, "fsBridge");
            list.Add(new AgentPreset(kv.Key, string.IsNullOrWhiteSpace(name) ? kv.Key : name!,
                command!, args, env,
                ParseMcpServers(preset["mcpServers"], root["mcpServers"] as JsonObject),
                string.IsNullOrWhiteSpace(fsBridge) ? null : fsBridge,
                Bool(preset, "mcpTools") ?? Bool(preset, "mcpViewImage"),
                Bool(preset, "wci"),
                Bool(preset, "mcpWorkers")));
        }

        return list;
    }

    private static bool? Bool(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>
    /// 预设里的 <c>mcpServers</c>（可被 session/new 直接消费的 ACP 形态）。
    /// 接受三种写法：对象映射（键为名字）、数组（元素为带 name 的对象/字符串）、单个定义对象；
    /// 字符串先按顶层 <c>mcpServers</c> 同名定义解析，其次按 http(s) URL 或 stdio 命令处理。
    /// 返回的每个对象都是新实例，调用方可安全合并。
    /// </summary>
    public static IReadOnlyList<JsonObject> ParseMcpServers(JsonNode? node, JsonObject? shared)
    {
        var result = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, JsonNode? value, int depth)
        {
            if (depth > 2 || value is null) return;
            if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
            {
                var trimmed = text.Trim();
                if (trimmed.Length == 0) return;
                if (shared is not null && shared[trimmed] is { } sharedNode)
                {
                    Add(trimmed, sharedNode, depth + 1);
                    return;
                }
                if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    AddNormalized(name, new JsonObject { ["type"] = "http", ["url"] = trimmed });
                }
                else
                {
                    AddNormalized(name, new JsonObject { ["type"] = "stdio", ["command"] = trimmed });
                }
                return;
            }
            if (value is JsonObject def) AddNormalized(name, def);
        }

        void AddNormalized(string name, JsonObject def)
        {
            var serverName = string.IsNullOrWhiteSpace(name) ? Str(def, "name") ?? "" : name;
            if (serverName.Trim().Length == 0) return;
            serverName = serverName.Trim();
            if (!seen.Add(serverName)) return;
            var normalized = Normalize(serverName, def);
            if (normalized is not null) result.Add(normalized);
        }

        if (node is JsonObject map)
        {
            var looksLikeSingle = map["command"] is not null || map["url"] is not null;
            if (looksLikeSingle) Add(Str(map, "name") ?? "", map, 0);
            else foreach (var kv in map) Add(kv.Key, kv.Value, 0);
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonObject obj) Add(Str(obj, "name") ?? "", obj, 0);
                else if (item is JsonValue scalar && scalar.TryGetValue<string>(out var text)) Add(shared is not null && shared.ContainsKey(text.Trim()) ? text.Trim() : "", text, 0);
            }
        }

        return result;
    }

    private static JsonObject? Normalize(string name, JsonObject def)
    {
        var url = Str(def, "url");
        var command = Str(def, "command");
        var type = Str(def, "type");
        if (string.IsNullOrWhiteSpace(type))
            type = url is not null ? "http" : command is not null ? "stdio" : null;

        if (string.Equals(type, "http", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "sse", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            var http = new JsonObject { ["type"] = "http", ["name"] = name, ["url"] = url };
            if (KeyValues(def["headers"]) is { Count: > 0 } headers) http["headers"] = headers;
            return http;
        }

        if (string.IsNullOrWhiteSpace(command)) return null;
        var stdio = new JsonObject { ["type"] = "stdio", ["name"] = name, ["command"] = command };
        if (def["args"] is JsonArray args)
        {
            var copy = new JsonArray();
            foreach (var a in args)
            {
                if (a is JsonValue av && av.TryGetValue<string>(out var s)) copy.AddValue(s);
            }
            if (copy.Count > 0) stdio["args"] = copy;
        }
        if (KeyValues(def["env"]) is { Count: > 0 } env) stdio["env"] = env;
        return stdio;
    }

    /// <summary>把 <c>{键:值}</c> 归一成 ACP 的 <c>[{name,value}]</c>；已是数组时原样深拷贝。</summary>
    private static JsonArray? KeyValues(JsonNode? node)
    {
        if (node is JsonObject map)
        {
            var array = new JsonArray();
            foreach (var kv in map)
            {
                if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s))
                    array.AddNode((JsonNode)new JsonObject { ["name"] = kv.Key, ["value"] = s });
            }
            return array;
        }
        if (node is JsonArray list) return list.DeepClone().AsArray();
        return null;
    }

    /// <summary>取字符串字段；字段缺失或类型不符时返回 null。</summary>
    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
