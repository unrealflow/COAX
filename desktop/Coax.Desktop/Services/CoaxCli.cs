using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Desktop.Services.Contracts;

namespace Coax.Desktop.Services;

/// <summary>
/// F5：薄 CLI 脚本面。<c>Coax.Desktop.exe --cli &lt;verb&gt; ...</c> 转发到宿主工具桥
/// （<c>~/.chatacp/host-bridge.json</c> 的 <c>POST /call</c>），每条约输出一个 JSON 对象：
/// <c>{"ok":true,"tool":"…","result":…}</c> 或 <c>{"ok":false,"code":N,"error":"…"}</c>。
/// <para>退出码：0 成功；3 宿主桥不在（先启动 Coax）；4 传输 / 工具报错；5 参数错误。
/// 全程不唤起窗口、不抢焦点。</para>
/// </summary>
public static class CoaxCli
{
    public const string Switch = "--cli";

    public const int ExitOk = 0;
    public const int ExitNoBridge = 3;
    public const int ExitToolError = 4;
    public const int ExitBadArgs = 5;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(130) };

    /// <summary>CLI 别名 → 宿主工具名。</summary>
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["terminal.create"] = "terminal_create",
        ["terminal.wait"] = "terminal_wait_for_exit",
        ["terminal.output"] = "terminal_output",
        ["terminal.kill"] = "kill_terminal",
        ["terminal.release"] = "release_terminal",
        ["terminal.snapshot"] = "terminal_snapshot",
        ["terminal.history"] = "terminal_history",
        ["terminal.selection"] = "terminal_selection",
        ["terminal.last-command"] = "terminal_last_command",
        ["terminal.cwd"] = "terminal_cwd",
        ["terminal.list"] = "terminal_list",
        ["terminal.read"] = "terminal_output",
        ["terminal.split"] = "terminal_split",
        ["terminal.send"] = "terminal_send",
        ["terminal.run"] = "run_terminal",
        ["run"] = "run_terminal",
        ["dir"] = "list_dir",
        ["ls"] = "list_dir",
        ["mkdir"] = "create_directory",
        ["grep"] = "grep_search",
        ["files"] = "file_search",
        ["errors"] = "get_errors",
        ["file.open"] = "file_open",
        ["file.diff"] = "file_diff",
        ["file.open-changed"] = "file_open_changed",
        ["worktree"] = "worktree",
        ["wt"] = "worktree",
        ["tab"] = "tab",
        ["automations"] = "automations",
        ["cron"] = "automations",
        ["artifacts"] = "artifacts",
        ["goto"] = "goto",
        ["snapshot"] = "snapshot",
        ["click"] = "click",
        ["ui"] = "ui",
    };

    public static int Run(string[] args)
    {
        var rest = args.SkipWhile(a => a != Switch).Skip(1).ToArray();
        if (rest.Length == 0) return Print(ExitBadArgs, Error(ExitBadArgs, "missing command; try --cli tools"));

        var verb = rest[0];
        if (verb is "tools" or "schema") return Print(ExitOk, Describe(verb));
        if (verb == "health") return Health();

        var tool = ToolFor(verb);
        if (tool.StartsWith('-')) return Print(ExitBadArgs, Error(ExitBadArgs, "unknown verb " + verb));

        JsonObject arguments = [];
        if (rest.Length > 1 && rest[1].StartsWith('{'))
        {
            try
            {
                arguments = JsonNode.Parse(rest[1]) as JsonObject ?? [];
            }
            catch (Exception)
            {
                return Print(ExitBadArgs, Error(ExitBadArgs, "arguments must be a JSON object"));
            }
        }
        // 便捷别名：terminal.output <id> / terminal.run <command> / terminal.cwd <id>。
        if (rest.Length > 1 && arguments.Count == 0 && !rest[1].StartsWith('{'))
        {
            arguments = tool switch
            {
                "terminal_output" or "terminal_snapshot" or "terminal_cwd"
                    or "terminal_selection" or "terminal_last_command" or "terminal_history"
                    or "kill_terminal" or "release_terminal" => new JsonObject { ["terminalId"] = rest[1] },
                // F5：terminal wait [--for tui-idle] [id]
                "terminal_wait_for_exit" => new JsonObject
                {
                    ["terminalId"] = rest.Skip(1)
                        .FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && a != "tui-idle"),
                    ["for"] = rest.Contains("--for", StringComparer.Ordinal) &&
                              rest.Contains("tui-idle", StringComparer.Ordinal)
                        ? "tui-idle"
                        : null,
                },
                // F5：terminal send [id] <text> — 单参数时发到活动页签。
                "terminal_send" => rest.Length > 2
                    ? new JsonObject { ["terminalId"] = rest[1], ["text"] = rest[2] }
                    : new JsonObject { ["text"] = rest.Length > 1 ? rest[1] : "" },
                "run_terminal" => new JsonObject { ["command"] = rest[1] },
                "list_dir" or "create_directory" => new JsonObject { ["path"] = rest[1] },
                "grep_search" or "file_search" => new JsonObject { ["query"] = rest[1] },
                // F5：file open <path> / file diff [--staged] [path] / file open-changed
                "file_open" => new JsonObject { ["path"] = rest[1] },
                "file_diff" => new JsonObject
                {
                    ["path"] = rest.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)),
                    ["staged"] = rest.Contains("--staged"),
                },
                "file_open_changed" => new JsonObject
                {
                    ["path"] = rest.Length > 1 && !rest[1].StartsWith("--", StringComparison.Ordinal) ? rest[1] : null,
                },
                // F5：terminal list / terminal split [id]
                "terminal_list" => new JsonObject(),
                "terminal_split" => new JsonObject
                {
                    ["id"] = rest.Length > 1 && !rest[1].StartsWith("--", StringComparison.Ordinal) ? rest[1] : null,
                },
                // F5：worktree <action> [path] [name]
                "worktree" => new JsonObject
                {
                    ["action"] = rest.Length > 1 ? rest[1] : "ps",
                    ["path"] = rest.Length > 2 ? rest[2] : null,
                    ["name"] = rest.Length > 3 ? rest[3] : null,
                },
                "tab" => new JsonObject
                {
                    ["action"] = rest[1] is "list" or "profile" ? rest[1] : "profile",
                    ["id"] = rest[1] is "list" or "profile"
                        ? (rest.Length > 2 ? rest[2] : null)
                        : rest[1],
                },
                "automations" => new JsonObject { ["action"] = rest.Length > 1 ? rest[1] : "list" },
                "artifacts" => new JsonObject { ["path"] = rest.Length > 1 ? rest[1] : null },
                "goto" => new JsonObject
                {
                    ["kind"] = rest.Length > 2 ? rest[1] : "session",
                    ["id"] = rest.Length > 2 ? rest[2] : rest[1],
                },
                "click" => new JsonObject { ["target"] = rest[1] },
                _ => arguments,
            };
        }
        return Call(tool, arguments);
    }

    /// <summary>别名解析（未登记的动词按工具名原样转发）。</summary>
    public static string ToolFor(string verb) => Aliases.GetValueOrDefault(verb, verb);

    private static JsonObject Describe(string verb)
    {
        if (verb == "schema")
        {
            var messages = new JsonArray();
            foreach (var m in CoaxIpcContract.Messages)
                messages.AddNode((JsonNode)new JsonObject
                {
                    ["channel"] = m.Channel,
                    ["name"] = m.Name,
                    ["direction"] = m.Direction,
                    ["version"] = m.Version,
                });
            return new JsonObject
            {
                ["schema"] = CoaxIpcContract.SchemaVersion,
                ["messages"] = messages,
            };
        }

        var aliases = new JsonArray();
        foreach (var (alias, tool) in Aliases.OrderBy(k => k.Key, StringComparer.Ordinal))
            aliases.AddNode((JsonNode)new JsonObject { ["alias"] = alias, ["tool"] = tool });
        var tools = new JsonArray();
        foreach (var name in HostToolBridge.ToolNames)
            tools.Add((JsonNode)JsonValue.Create(name)!);
        return new JsonObject
        {
            ["bridge"] = HostToolBridge.SharedConfigPath,
            ["exitCodes"] = new JsonObject
            {
                ["ok"] = ExitOk,
                ["noBridge"] = ExitNoBridge,
                ["toolError"] = ExitToolError,
                ["badArgs"] = ExitBadArgs,
            },
            ["tools"] = tools,
            ["aliases"] = aliases,
        };
    }

    private static int Health()
    {
        var config = ReadConfig();
        if (config is null) return Print(ExitNoBridge, Error(ExitNoBridge, "host bridge not running"));
        return Print(ExitOk, new JsonObject
        {
            ["ok"] = true,
            ["url"] = config.Value.Url,
            ["pid"] = config.Value.Pid,
        });
    }

    private static int Call(string tool, JsonObject arguments)
    {
        var config = ReadConfig();
        if (config is null) return Print(ExitNoBridge, Error(ExitNoBridge, "host bridge not running"));
        var body = new JsonObject
        {
            [HostBridgeContract.FieldName] = tool,
            [HostBridgeContract.FieldArguments] = arguments,
        }.ToJsonString();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, config.Value.Url + HostBridgeContract.RouteCall);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + config.Value.Token);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = Http.Send(request);
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var json = JsonNode.Parse(text) as JsonObject ?? new JsonObject { ["raw"] = text };
            var failed = json[HostBridgeContract.FieldError] is not null || !response.IsSuccessStatusCode;
            var reply = new JsonObject
            {
                ["ok"] = !failed,
                ["tool"] = tool,
                ["result"] = json[HostBridgeContract.FieldError] is null ? json.DeepClone() : null,
                ["error"] = json[HostBridgeContract.FieldError]?.DeepClone(),
                ["status"] = (int)response.StatusCode,
            };
            return Print(failed ? ExitToolError : ExitOk, reply);
        }
        catch (Exception ex)
        {
            return Print(ExitToolError, Error(ExitToolError, ex.GetType().Name + ": " + ex.Message));
        }
    }

    private static (string Url, string Token, int Pid)? ReadConfig()
    {
        foreach (var path in new[] { HostToolBridge.SharedConfigPath, HostToolBridge.PrivateConfigPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) continue;
                var url = (string?)root["url"];
                var token = (string?)root["token"];
                var pid = (int?)root["pid"] ?? 0;
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) continue;
                if (pid > 0 && !IsAlive(pid)) continue;
                return (url, token, pid);
            }
            catch (Exception) { /* 下一个清单 */ }
        }
        return null;
    }

    private static bool IsAlive(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (Exception) { return false; }
    }

    private static JsonObject Error(int code, string message) => new()
    {
        ["ok"] = false,
        ["code"] = code,
        ["error"] = message,
    };

    private static int Print(int code, JsonObject payload)
    {
        Console.Out.WriteLine(payload.ToJsonString());
        return code;
    }
}
