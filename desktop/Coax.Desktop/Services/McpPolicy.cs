using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>
/// 工具面 capability（plan §3.3 F8）：按调用来源决定读 / 写，未知来源直接失败。
/// 写类工具（进程控制、撤销、worker 派发、缓存重建、向用户提问）默认只给 primary。
/// </summary>
public static class McpPolicy
{
    public const string PrimaryCaller = "primary";
    public const string WorkerCaller = "worker";

    private static readonly HashSet<string> WriteTools = new(StringComparer.Ordinal)
    {
        "browser",
    };

    /// <summary>工具是否需要写能力。读类默认放行，写类走白名单。</summary>
    public static bool RequiresWrite(string server, string tool, JsonObject args)
    {
        if (server == "chatacp-workers") return tool == "workers" && IsMutatingWorkerAction(args);
        if (server == "chatacp-wci") return tool == "wci_search" && IsMutatingWciMode(args);
        // TODO 自动驾驶：list / get 只读，其余（note / complete / block / append_check）都会写队列。
        if (server == "chatacp-todo") return tool is not ("todo_list" or "todo_get");
        if (server == "chatacp-tools")
        {
            if (tool == "change_snapshot") return (Json.StrOf(args, "action") ?? "list") != "list";
            return WriteTools.Contains(tool);
        }
        return server switch
        {
            "chatacp-context" => tool == "ask_user",
            _ => true,
        };
    }

    /// <summary>来源是否有写能力：worker 一律只读，除非显式放开 worker 再派 worker。</summary>
    public static bool CanWrite(string caller, bool allowWorkerSpawn) =>
        !string.Equals(caller, WorkerCaller, StringComparison.Ordinal) || allowWorkerSpawn;

    private static bool IsMutatingWorkerAction(JsonObject args)
    {
        var action = Json.StrOf(args, "action") ?? "list";
        return action is "send" or "stop" or "set_model" or "run_workflow";
    }

    private static bool IsMutatingWciMode(JsonObject args)
    {
        var mode = Json.StrOf(args, "mode") ?? "discover";
        return mode is "flush" or "seedIndex" or "clearCache";
    }
}

/// <summary>一次工具调用的审计行；只记参数键与体积，不落正文（可能有对话内容）。</summary>
public sealed record McpAuditEntry(
    long Timestamp,
    string Caller,
    string Server,
    string Tool,
    string Outcome,
    string? Reason,
    IReadOnlyList<string> ArgKeys,
    int ArgChars,
    long ElapsedMs)
{
    public JsonObject ToJson() => new()
    {
        ["ts"] = Timestamp,
        ["caller"] = Caller,
        ["server"] = Server,
        ["tool"] = Tool,
        ["outcome"] = Outcome,
        ["reason"] = Reason,
        ["argKeys"] = new JsonArray(ArgKeys.Select(k => (JsonNode?)k).ToArray()),
        ["argChars"] = ArgChars,
        ["ms"] = ElapsedMs,
    };

    /// <summary>参数摘要：键名 + 总字符数，用于审计，不落值。</summary>
    public static (IReadOnlyList<string> Keys, int Chars) Summarize(JsonObject? args)
    {
        var keys = new List<string>();
        var chars = 0;
        if (args is not null)
        {
            foreach (var (key, value) in args)
            {
                keys.Add(key);
                chars += value?.ToJsonString().Length ?? 0;
            }
            keys.Sort(StringComparer.Ordinal);
        }
        return (keys, chars);
    }
}

/// <summary>把审计行同时写到进程日志与工作区 <c>.wci/host/mcp-audit.jsonl</c>。</summary>
public static class McpAuditLog
{
    public static string PathFor(string cwd) =>
        System.IO.Path.Combine(cwd, ".wci", "host", "mcp-audit.jsonl");

    public static void Append(string cwd, McpAuditEntry entry, Action<string>? log)
    {
        var line = entry.ToJson().ToJsonString();
        log?.Invoke($"[mcp-audit] caller={entry.Caller} {entry.Server}/{entry.Tool} {entry.Outcome}" +
                    (entry.Reason is null ? "" : $" reason={entry.Reason}"));
        try
        {
            var path = PathFor(cwd);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine(line);
        }
        catch (Exception)
        {
            // 审计落盘失败不应打断工具调用；进程日志仍留有记录。
        }
    }
}
