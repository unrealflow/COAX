using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Config;

// ─────────────────────────────────────────────────────────────────────────────
// v3 独立模式配置（设计文档 §13）：server 不再依赖 agents.json 里的插件开关，
// 独立读 `~/.chatacp/worker-server/config.json` + `workspaces.json`。
//  - config.json：端口/主机/mcpDir/限额/notify 队列/dirtyFilePolicy/getErrors。
//  - workspaces.json：常驻工作区表（启动加载，POST /api/workspaces.register 可追加）。
// CLI 参数优先级 > env > config.json。
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>一个常驻工作区条目（workspaces.json 元素）。</summary>
public sealed class WorkspaceConfigEntry
{
    /// <summary>缺省 = 按 path 计算（WorkspaceRegistry.ComputeId）。</summary>
    public string? Id { get; set; }
    public required string Path { get; set; }
    public string? Name { get; set; }
    public List<string>? AgentNames { get; set; }
    public long? ContextWindow { get; set; }
}

/// <summary>server 配置快照（config.json + workspaces.json 合并）。</summary>
public sealed class ServerConfig
{
    public int Port { get; set; }
    public string Host { get; set; } = "127.0.0.1";
    public string? McpDir { get; set; }
    public int MaxWorkers { get; set; }
    public int MaxAgentProcesses { get; set; }
    public int PermissionTimeoutMs { get; set; }
    public int NotifyQueueLimit { get; set; } = 100;
    public bool NotifyPersist { get; set; }
    public string NotifyDefaultMode { get; set; } = "primary";
    /// <summary>off | git | block | confirm（独立模式 git 为推荐；confirm 需面板在场）。</summary>
    public string DirtyFilePolicy { get; set; } = "git";
    public string GetErrorsCmd { get; set; } = "";
    /// <summary>主题包目录（面板 /themes 静态服务 + themes.list 扫描源；Codex-Dream-Skin 包格式）。
    /// 默认 ~/.chatacp/theme-packs；config.json themePacksDir 可覆盖。</summary>
    public string ThemePacksDir { get; set; } = "";
    public List<WorkspaceConfigEntry> Workspaces { get; set; } = [];
    public string? ConfigDir { get; set; }
}

/// <summary>读取/合并 ~/.chatacp/worker-server/config.json + workspaces.json。</summary>
public static class ServerConfigLoader
{
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string DefaultConfigDir()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".chatacp", "worker-server");
    }

    public static ServerConfig Load(string? configDir = null, string? cliConfigPath = null)
    {
        configDir ??= DefaultConfigDir();
        var configPath = cliConfigPath ?? Path.Combine(configDir, "config.json");
        var cfg = new ServerConfig { ConfigDir = configDir };
        ApplyConfigFile(cfg, configPath);
        ApplyWorkspacesFile(cfg, Path.Combine(configDir, "workspaces.json"));
        if (string.IsNullOrWhiteSpace(cfg.ThemePacksDir))
        {
            cfg.ThemePacksDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".chatacp", "theme-packs");
        }
        return cfg;
    }

    private static void ApplyConfigFile(ServerConfig cfg, string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root is null) return;
            if (root["port"] is JsonValue pv && pv.TryGetValue<int>(out var port)) cfg.Port = port;
            if (root["host"] is JsonValue hv && hv.TryGetValue<string>(out var host) && host.Length > 0) cfg.Host = host;
            if (root["mcpDir"] is JsonValue mv && mv.TryGetValue<string>(out var mcp) && mcp.Length > 0) cfg.McpDir = mcp;
            if (root["themePacksDir"] is JsonValue tpv && tpv.TryGetValue<string>(out var tpd) && tpd.Length > 0) cfg.ThemePacksDir = tpd;
            if (root["maxWorkers"] is JsonValue wv && wv.TryGetValue<int>(out var mw)) cfg.MaxWorkers = mw;
            if (root["maxAgentProcesses"] is JsonValue apv && apv.TryGetValue<int>(out var ap)) cfg.MaxAgentProcesses = ap;
            if (root["permissionTimeoutMs"] is JsonValue ptv && ptv.TryGetValue<int>(out var pt)) cfg.PermissionTimeoutMs = pt;
            if (root["getErrors"] is JsonObject ge)
            {
                if (ge["cmd"] is JsonValue gcv && gcv.TryGetValue<string>(out var cmd)) cfg.GetErrorsCmd = cmd;
            }
            if (root["dirtyFilePolicy"] is JsonValue dpv && dpv.TryGetValue<string>(out var dirty) &&
                dirty is "off" or "git" or "block" or "confirm")
                cfg.DirtyFilePolicy = dirty;
            if (root["notify"] is JsonObject nf)
            {
                if (nf["queueLimit"] is JsonValue qv && qv.TryGetValue<int>(out var ql)) cfg.NotifyQueueLimit = ql;
                if (nf["persist"] is JsonValue psv && psv.TryGetValue<bool>(out var persist)) cfg.NotifyPersist = persist;
                if (nf["defaultMode"] is JsonValue dmv && dmv.TryGetValue<string>(out var mode) &&
                    mode is "primary" or "next" or "none")
                    cfg.NotifyDefaultMode = mode;
            }
        }
        catch
        {
            // 配置坏 → fail-closed + 继续服务（设计文档 §11）
        }
    }

    private static void ApplyWorkspacesFile(ServerConfig cfg, string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root?["workspaces"] is not JsonArray arr) return;
            foreach (var n in arr)
            {
                if (n is not JsonObject o) continue;
                var wsPath = (o["path"] as JsonValue)?.GetValue<string>() ?? "";
                if (wsPath.Length == 0) continue;
                var entry = new WorkspaceConfigEntry
                {
                    Id = (o["id"] as JsonValue)?.GetValue<string>(),
                    Path = wsPath,
                    Name = (o["name"] as JsonValue)?.GetValue<string>(),
                };
                if (o["contextWindow"] is JsonValue cw && cw.TryGetValue<long>(out var ctx)) entry.ContextWindow = ctx;
                if (o["agentNames"] is JsonArray agents)
                {
                    entry.AgentNames = agents.OfType<JsonValue>()
                        .Select(v => v.GetValue<string>()).Where(s => s is not null).ToList()!;
                }
                cfg.Workspaces.Add(entry);
            }
        }
        catch
        {
            // 坏文件 → 空工作区（不阻塞启动）
        }
    }

    /// <summary>persistent=true 注册时把工作区追加进 workspaces.json。</summary>
    public static bool AppendWorkspace(string configDir, WorkspaceConfigEntry entry)
    {
        try
        {
            var path = Path.Combine(configDir, "workspaces.json");
            JsonObject root;
            if (File.Exists(path))
            {
                root = (JsonNode.Parse(File.ReadAllText(path)) as JsonObject) ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
                Directory.CreateDirectory(configDir);
            }
            var arr = root["workspaces"] as JsonArray ?? [];
            root["workspaces"] = arr;
            var node = JsonSerializer.SerializeToNode(new
            {
                id = entry.Id,
                path = entry.Path,
                name = entry.Name,
                agentNames = entry.AgentNames,
                contextWindow = entry.ContextWindow,
            }, Camel) as JsonObject;
            if (node is not null) arr.Add(node);
            File.WriteAllText(path + ".tmp", root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            File.Move(path + ".tmp", path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
