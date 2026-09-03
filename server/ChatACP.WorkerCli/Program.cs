using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatACP.WorkerCli;

/// <summary>
/// chatacp-worker-cli — 调用方 Agent 的后台 terminal 注入通道（设计文档 §9/§10）。
/// server HTTP API 的薄客户端：读 runtime.json 取 {url, token}（env 覆盖）。
/// 核心：notify wait（长轮询完成通知并输出 [worker_complete] 注入文本）。
/// </summary>
public static class Program
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(16) };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0) { PrintHelp(); return 2; }
            var cmd = args[0];
            var rest = args.Skip(1).ToArray();
            return cmd switch
            {
                "state" => await StateAsync(rest).ConfigureAwait(false),
                "list" => await ListAsync(rest).ConfigureAwait(false),
                "create" => await CreateAsync(rest).ConfigureAwait(false),
                "send" => await SendAsync(rest).ConfigureAwait(false),
                "wait" => await WaitAsync(rest).ConfigureAwait(false),
                "stop" => await StopAsync(rest).ConfigureAwait(false),
                "sessions" => await SessionsAsync(rest).ConfigureAwait(false),
                "set-model" => await SetModelAsync(rest).ConfigureAwait(false),
                "export" => await ExportAsync(rest).ConfigureAwait(false),
                "workflows" => await WorkflowsAsync(rest).ConfigureAwait(false),
                "notify" => await NotifyAsync(rest).ConfigureAwait(false),
                "panel" => PanelOpen(rest),
                "health" => await HealthAsync().ConfigureAwait(false),
                "help" or "--help" or "-h" => PrintHelp(),
                _ => Unknown(cmd),
            };
        }
        catch (CliError err)
        {
            Console.Error.WriteLine($"error: {err.Message}");
            return 2;
        }
        catch (Exception err)
        {
            Console.Error.WriteLine($"fatal: {err.Message}");
            return 1;
        }
    }

    // ───────────────────────────── server 坐标 ─────────────────────────────

    private static (string Url, string Token) Server()
    {
        var url = Environment.GetEnvironmentVariable("CHATACP_SERVER_URL");
        var token = Environment.GetEnvironmentVariable("CHATACP_SERVER_TOKEN");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token))
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".chatacp", "worker-server");
            var path = Path.Combine(dir, "runtime.json");
            if (!File.Exists(path))
                throw new CliError($"runtime.json not found at {path} — is the server running? (or set CHATACP_SERVER_URL/TOKEN)");
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                url = node?["url"]?.GetValue<string>() ?? "";
                token = node?["token"]?.GetValue<string>() ?? "";
            }
            catch (Exception ex)
            {
                throw new CliError($"runtime.json unreadable at {path}: {ex.Message}");
            }
        }
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token))
            throw new CliError("server url/token missing (runtime.json empty or env unset)");
        return (url.TrimEnd('/'), token);
    }

    private static async Task<JsonObject> RpcAsync(string method, JsonObject? body, int timeoutMs = 300_000)
    {
        var (url, token) = Server();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/{method}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent((body ?? new JsonObject()).ToJsonString(), Encoding.UTF8, "application/json");
        using var cts = new CancellationTokenSource(timeoutMs);
        using var res = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
        var text = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        JsonObject? node;
        try { node = JsonNode.Parse(text) as JsonObject; }
        catch { node = null; }
        if (node is null)
            throw new CliError($"bad response ({res.StatusCode}): {Truncate(text, 500)}");
        if (node["ok"]?.GetValue<bool>() != true)
        {
            var code = node["error"]?["code"]?.GetValue<string>() ?? "UNKNOWN";
            var msg = node["error"]?["message"]?.GetValue<string>() ?? text;
            throw new CliError($"{code}: {msg}");
        }
        return node["result"] as JsonObject ?? new JsonObject();
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static Dictionary<string, string?> Opts(string[] args, params string[] flags)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            foreach (var f in flags)
            {
                if (args[i] == f && i + 1 < args.Length) { map[f] = args[i + 1]; i++; }
                else if (args[i] == f) { map[f] = null; }
            }
        }
        return map;
    }

    private static string Req(Dictionary<string, string?> o, string key, string[] args) =>
        o.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v!
            : throw new CliError($"missing required argument: {key}");

    // ───────────────────────────── 子命令 ─────────────────────────────

    private static async Task<int> StateAsync(string[] args)
    {
        var res = await RpcAsync("state", new JsonObject(), 30_000).ConfigureAwait(false);
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> ListAsync(string[] args)
    {
        var o = Opts(args, "--workspace");
        var res = await RpcAsync("workers.list", new JsonObject
        {
            ["workspaceId"] = o.GetValueOrDefault("--workspace"),
            ["includeCatalog"] = true,
        }, 30_000).ConfigureAwait(false);
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> CreateAsync(string[] args)
    {
        var o = Opts(args, "--workspace", "--agent", "--duty", "--label", "--model", "--force-new");
        var res = await RpcAsync("workers.create", new JsonObject
        {
            ["workspaceId"] = Req(o, "--workspace", args),
            ["agentName"] = Req(o, "--agent", args),
            ["duty"] = o.GetValueOrDefault("--duty") ?? "designer",
            ["label"] = o.GetValueOrDefault("--label"),
            ["modelId"] = o.GetValueOrDefault("--model"),
            ["forceNew"] = o.ContainsKey("--force-new"),
        }, 120_000).ConfigureAwait(false);
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> SendAsync(string[] args)
    {
        var o = Opts(args, "--worker", "--local-id", "--wait", "--timeout", "--notify", "--workspace", "--channel");
        var worker = Req(o, "--worker", args);
        // text = 第一个非 -- 开头的参数
        var text = args.FirstOrDefault(a => !a.StartsWith("--"));
        if (string.IsNullOrWhiteSpace(text))
            throw new CliError("text is required (last positional arg)");
        var wait = o.ContainsKey("--wait") ? (o.GetValueOrDefault("--wait") != "false") : true;
        var timeoutMs = int.TryParse(o.GetValueOrDefault("--timeout"), out var t) ? t : 300_000;
        var channel = o.GetValueOrDefault("--channel") ?? "mcp"; // CLI 默认 MCP primary（可武装 notify）
        var body = new JsonObject
        {
            ["workerId"] = worker,
            ["localId"] = o.GetValueOrDefault("--local-id"),
            ["text"] = text,
            ["wait"] = wait,
            ["timeoutMs"] = timeoutMs,
            ["notifyMode"] = o.GetValueOrDefault("--notify"),
        };
        JsonObject res;
        if (channel == "panel")
        {
            body["workspaceId"] = o.GetValueOrDefault("--workspace");
            res = await RpcAsync("workers.send", body, Math.Max(60_000, timeoutMs + 15_000)).ConfigureAwait(false);
        }
        else
        {
            // MCP primary 通道：走 /tool，附加 X-ChatACP-Workspace 头（v3 调用方 Agent 语义）。
            var workspace = Req(o, "--workspace", args);
            res = await ToolAsync(new JsonObject
            {
                ["mode"] = "send",
                ["workerId"] = worker,
                ["localId"] = o.GetValueOrDefault("--local-id"),
                ["text"] = text,
                ["wait"] = wait,
                ["timeoutMs"] = timeoutMs,
                ["notifyMode"] = o.GetValueOrDefault("--notify"),
            }, workspace, Math.Max(60_000, timeoutMs + 15_000)).ConfigureAwait(false);
        }
        // 有 export 时给一行便于 agent 继续读
        var exportPath = res["exportPath"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(exportPath)) Console.WriteLine($"export: {exportPath}");
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    /// <summary>POST /tool（MCP primary，带 X-ChatACP-Workspace 头）。</summary>
    private static async Task<JsonObject> ToolAsync(JsonObject body, string workspaceId, int timeoutMs)
    {
        var (url, token) = Server();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/tool");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("X-ChatACP-Caller", "primary");
        req.Headers.TryAddWithoutValidation("X-ChatACP-Workspace", workspaceId);
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var cts = new CancellationTokenSource(timeoutMs);
        using var res = await Http.SendAsync(req, cts.Token).ConfigureAwait(false);
        var text = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        JsonObject? node;
        try { node = JsonNode.Parse(text) as JsonObject; }
        catch { node = null; }
        if (node is null)
            throw new CliError($"bad tool response ({res.StatusCode}): {Truncate(text, 500)}");
        if (node["ok"]?.GetValue<bool>() != true)
        {
            var code = node["error"]?["code"]?.GetValue<string>() ?? "UNKNOWN";
            var msg = node["error"]?["message"]?.GetValue<string>() ?? text;
            throw new CliError($"{code}: {msg}");
        }
        return node["data"] as JsonObject ?? new JsonObject();
    }

    private static async Task<int> WaitAsync(string[] args)
    {
        var o = Opts(args, "--worker", "--local-id", "--timeout", "--workspace");
        var timeoutMs = int.TryParse(o.GetValueOrDefault("--timeout"), out var t) ? t : 300_000;
        var res = await RpcAsync("workers.wait", new JsonObject
        {
            ["workerId"] = Req(o, "--worker", args),
            ["localId"] = o.GetValueOrDefault("--local-id"),
            ["timeoutMs"] = timeoutMs,
            ["workspaceId"] = o.GetValueOrDefault("--workspace"),
        }, Math.Max(60_000, timeoutMs + 15_000)).ConfigureAwait(false);
        if (res["timedOut"]?.GetValue<bool>() == true) return 3;
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> StopAsync(string[] args)
    {
        var o = Opts(args, "--worker", "--force");
        await RpcAsync("workers.stop", new JsonObject
        {
            ["workerId"] = Req(o, "--worker", args),
            ["force"] = o.ContainsKey("--force"),
        }, 60_000).ConfigureAwait(false);
        Console.WriteLine("stopped");
        return 0;
    }

    private static async Task<int> SessionsAsync(string[] args)
    {
        var o = Opts(args, "--worker");
        var res = await RpcAsync("workers.sessions", new JsonObject
        {
            ["workerId"] = Req(o, "--worker", args),
        }, 30_000).ConfigureAwait(false);
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> SetModelAsync(string[] args)
    {
        var o = Opts(args, "--worker", "--model");
        await RpcAsync("workers.set_model", new JsonObject
        {
            ["workerId"] = Req(o, "--worker", args),
            ["modelId"] = Req(o, "--model", args),
        }, 60_000).ConfigureAwait(false);
        Console.WriteLine("set_model ok");
        return 0;
    }

    private static async Task<int> ExportAsync(string[] args)
    {
        var o = Opts(args, "--worker", "--session", "--out");
        var worker = Req(o, "--worker", args);
        // 拉取选中 worker 的 state（含 messages）→ 渲染 markdown。
        var res = await RpcAsync("state", new JsonObject { ["selectedWorkerId"] = worker }, 60_000).ConfigureAwait(false);
        var entry = (res["workers"] as JsonArray)?.FirstOrDefault(w => w?["workerId"]?.GetValue<string>() == worker);
        if (entry is null) { Console.Error.WriteLine("worker not found"); return 1; }
        var md = BuildMarkdown(worker, entry);
        var outPath = o.GetValueOrDefault("--out");
        if (outPath is not null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, md);
            Console.WriteLine($"written: {outPath}");
        }
        else
        {
            Console.WriteLine(md);
        }
        return 0;
    }

    private static string BuildMarkdown(string workerId, JsonNode entry)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Worker transcript — {workerId}");
        var agent = entry["agentName"]?.GetValue<string>() ?? "";
        var duty = entry["duty"]?.GetValue<string>() ?? "";
        sb.AppendLine($"- agent: {agent}");
        sb.AppendLine($"- duty: {duty}");
        var messages = entry["messages"] as JsonArray;
        if (messages is not null)
        {
            sb.AppendLine();
            foreach (var m in messages)
            {
                var role = m?["role"]?.GetValue<string>() ?? "?";
                var kind = m?["kind"]?.GetValue<string>();
                var text = m?["text"]?.GetValue<string>() ?? "";
                if (kind == "thought") continue;
                sb.AppendLine($"## {role}");
                sb.AppendLine();
                sb.AppendLine(text);
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    private static async Task<int> WorkflowsAsync(string[] args)
    {
        if (args.Length == 0) throw new CliError("usage: workflows list|run|stop|resume|validate");
        var sub = args[0];
        var rest = args.Skip(1).ToArray();
        var o = Opts(rest, "--id", "--workspace", "--input");
        return sub switch
        {
            "list" => await WorkflowsListAsync(o).ConfigureAwait(false),
            "run" => await WorkflowsRunAsync(o).ConfigureAwait(false),
            "stop" => await WorkflowsStopAsync(o).ConfigureAwait(false),
            "resume" => await WorkflowsResumeAsync(o).ConfigureAwait(false),
            "validate" => await WorkflowsValidateAsync(o).ConfigureAwait(false),
            _ => throw new CliError($"unknown workflows subcommand: {sub}"),
        };
    }

    private static async Task<int> WorkflowsListAsync(Dictionary<string, string?> o)
    {
        var res = await RpcAsync("state", new JsonObject(), 30_000).ConfigureAwait(false);
        var wf = res["workflows"] as JsonArray ?? new JsonArray();
        Console.WriteLine(wf.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> WorkflowsRunAsync(Dictionary<string, string?> o)
    {
        var res = await RpcAsync("workflow.run", new JsonObject
        {
            ["workflowId"] = Req(o, "--id", []),
            ["input"] = o.GetValueOrDefault("--input"),
        }, 300_000).ConfigureAwait(false);
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> WorkflowsStopAsync(Dictionary<string, string?> o)
    {
        await RpcAsync("workflow.stop", new JsonObject { ["workflowId"] = Req(o, "--id", []) }, 30_000).ConfigureAwait(false);
        Console.WriteLine("workflow stopped");
        return 0;
    }

    private static async Task<int> WorkflowsResumeAsync(Dictionary<string, string?> o)
    {
        var res = await RpcAsync("workflow.resume", new JsonObject { ["workflowId"] = Req(o, "--id", []) }, 300_000).ConfigureAwait(false);
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<int> WorkflowsValidateAsync(Dictionary<string, string?> o)
    {
        var res = await RpcAsync("workflow.validate", new JsonObject
        {
            ["workflowId"] = Req(o, "--id", []),
            ["deep"] = true,
        }, 30_000).ConfigureAwait(false);
        Console.WriteLine(res.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    // ───────────────────────────── notify（v3 注入核心）─────────────────────────────

    private static async Task<int> NotifyAsync(string[] args)
    {
        if (args.Length == 0) throw new CliError("usage: notify wait|poll [--workspace <id>] [--worker <id>] [--timeout] [--format text|json]");
        var sub = args[0];
        var rest = args.Skip(1).ToArray();
        var o = Opts(rest, "--workspace", "--worker", "--timeout", "--format");
        var fmt = o.GetValueOrDefault("--format") ?? "text";
        return sub switch
        {
            "wait" => await NotifyWaitAsync(o, fmt).ConfigureAwait(false),
            "poll" => await NotifyPollAsync(o, fmt).ConfigureAwait(false),
            _ => throw new CliError($"unknown notify subcommand: {sub}"),
        };
    }

    private static async Task<int> NotifyWaitAsync(Dictionary<string, string?> o, string fmt)
    {
        var timeoutMs = int.TryParse(o.GetValueOrDefault("--timeout"), out var t) ? t : 300_000;
        var res = await RpcAsync("notifications.wait", new JsonObject
        {
            ["workspaceId"] = o.GetValueOrDefault("--workspace"),
            ["timeoutMs"] = timeoutMs,
        }, Math.Max(60_000, timeoutMs + 15_000)).ConfigureAwait(false);
        var notices = res["notices"] as JsonArray ?? new JsonArray();
        if (res["timedOut"]?.GetValue<bool>() == true || notices.Count == 0)
        {
            Console.Error.WriteLine("timed out waiting for worker completion (exit 3). Retry with notify poll, or run again.");
            return 3;
        }
        return PrintNotices(notices, fmt);
    }

    private static async Task<int> NotifyPollAsync(Dictionary<string, string?> o, string fmt)
    {
        var res = await RpcAsync("notifications.poll", new JsonObject
        {
            ["workspaceId"] = o.GetValueOrDefault("--workspace"),
        }, 30_000).ConfigureAwait(false);
        var notices = res["notices"] as JsonArray ?? new JsonArray();
        return PrintNotices(notices, fmt);
    }

    private static int PrintNotices(JsonArray notices, string fmt)
    {
        foreach (var n in notices)
        {
            if (fmt == "json")
            {
                Console.WriteLine(n!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                var text = n?["text"]?.GetValue<string>();
                Console.WriteLine(string.IsNullOrEmpty(text) ? n!.ToJsonString() : text);
                Console.WriteLine();
            }
        }
        return 0;
    }

    private static int PanelOpen(string[] args)
    {
        var (url, token) = Server();
        var target = $"{url}/#token={token}";
        Console.WriteLine($"opening {target}");
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"cannot open browser: {ex.Message}");
            Console.WriteLine(target);
        }
        return 0;
    }

    private static async Task<int> HealthAsync()
    {
        var (url, _) = Server();
        using var res = await Http.GetAsync($"{url}/health").ConfigureAwait(false);
        Console.WriteLine(await res.Content.ReadAsStringAsync().ConfigureAwait(false));
        return res.IsSuccessStatusCode ? 0 : 1;
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"unknown command: {cmd}");
        PrintHelp();
        return 2;
    }

    private static int PrintHelp()
    {
        Console.WriteLine("""
            chatacp-worker-cli — ChatACP Worker Server CLI（调用方 Agent 注入通道）

            server 坐标：读 ~/.chatacp/worker-server/runtime.json；env CHATACP_SERVER_URL / CHATACP_SERVER_TOKEN 覆盖。

            用法：
              state                                 全量快照
              list  [--workspace <id>]               workers 列表
              create --workspace <id> --agent <n> [--duty designer|developer|reviewer] [--label] [--model]
              send   --worker <id> <text> [--wait] [--timeout] [--notify primary|next|none]
              wait   --worker <id> [--timeout]
              stop   --worker <id> [--force]
              sessions --worker <id>
              set-model --worker <id> --model <id>
              export --worker <id> [--out <path>]    导出 transcript（缺省 stdout）
              workflows list|run --id <id> [--input]|stop --id|resume --id|validate --id
              notify wait [--workspace <id>] [--timeout 300] [--format text|json]   长轮询完成通知（退出码 3 = 超时）
              notify poll [--workspace <id>] [--format text|json]                    非阻塞查一次
              panel open                           浏览器打开面板
              health                                 GET /health
              help                                  本帮助
            """);
        return 0;
    }

    private sealed class CliError(string message) : Exception(message);
}
