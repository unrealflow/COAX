using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Services.Superagent;

/// <summary>一次 Super 回合里调用过的工具（持久化 / 回放用，输出按工具内联上限截断）。</summary>
public sealed record SuperagentStoredTool(string Name, string Output);

/// <summary>一次 Super 回合：用户请求、助手最终回复与工具摘要。<see cref="Auto"/> 标记自动继续轮（恢复时不当用户消息渲染）。</summary>
public sealed record SuperagentTurn(
    string Prompt,
    string Reply,
    IReadOnlyList<SuperagentStoredTool> Tools,
    DateTimeOffset At,
    bool Auto = false);

/// <summary>
/// Super 全局会话的本地存储（设计文档 §3.5）：<c>%LOCALAPPDATA%\Coax\superagent\</c>。
/// <para>
/// <c>session.json</c> 是对话回合（原子写，崩溃只留临时文件）；<c>state.json</c> 是跨重启的提示去重键。
/// 历史按 <see cref="SessionMemoryBudget"/> 口径裁剪：行数 / 正文总量 / 单行 / 工具内联段，不另立数字。
/// </para>
/// </summary>
public sealed class SuperagentStore
{
    public const int SchemaVersion = 1;
    private const int MaxNoticeKeys = 500;

    private static readonly object Gate = new();

    private readonly string _readTurnsPath;
    private readonly string _statePath;

    public SuperagentStore(string? root = null)
    {
        root ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Coax", "superagent");
        Root = root;
        _readTurnsPath = Path.Combine(root, "session.json");
        _statePath = Path.Combine(root, "state.json");
    }

    public string Root { get; }

    public string SessionPath => _readTurnsPath;

    public string StatePath => _statePath;

    // ───────────────────────────── 会话回合 ─────────────────────────────

    /// <summary>读回全部回合；文件缺失 / 损坏时返回空并隔离损坏文件（不覆盖原字节）。</summary>
    public IReadOnlyList<SuperagentTurn> LoadTurns()
    {
        try
        {
            if (!File.Exists(_readTurnsPath)) return [];
            var text = File.ReadAllText(_readTurnsPath, new UTF8Encoding(false));
            if (string.IsNullOrWhiteSpace(text)) return [];
            var root = JsonNode.Parse(text) as JsonObject;
            if (root?["turns"] is not JsonArray array) return [];
            var turns = new List<SuperagentTurn>(array.Count);
            foreach (var node in array)
            {
                if (node is not JsonObject turn) continue;
                var tools = new List<SuperagentStoredTool>();
                if (turn["tools"] is JsonArray toolsArray)
                {
                    foreach (var toolNode in toolsArray)
                    {
                        if (toolNode is not JsonObject tool) continue;
                        tools.Add(new SuperagentStoredTool(
                            Str(tool, "name") ?? "",
                            Str(tool, "output") ?? ""));
                    }
                }
                var when = DateTimeOffset.TryParse(Str(turn, "at"), out var parsed) ? parsed : DateTimeOffset.UtcNow;
                var auto = turn["auto"] is JsonValue flag && flag.TryGetValue<bool>(out var isAuto) && isAuto;
                turns.Add(new SuperagentTurn(Str(turn, "prompt") ?? "", Str(turn, "reply") ?? "", tools, when, auto));
            }
            return turns;
        }
        catch (Exception)
        {
            AtomicFile.TryQuarantine(_readTurnsPath);
            return [];
        }
    }

    /// <summary>写回合列表（调用方已按预算裁剪；这里再兜一次按预算截断）。</summary>
    public void SaveTurns(IReadOnlyList<SuperagentTurn> turns)
    {
        var trimmed = TrimTurns(turns);
        var array = new JsonArray();
        foreach (var turn in trimmed)
        {
            var tools = new JsonArray();
            foreach (var tool in turn.Tools)
            {
                tools.Add((JsonNode)new JsonObject
                {
                    ["name"] = tool.Name,
                    ["output"] = Cap(tool.Output, SessionRuntime.MaxToolBodyChars),
                });
            }
            array.Add((JsonNode)new JsonObject
            {
                ["prompt"] = Cap(turn.Prompt, SessionRuntime.MaxRowChars),
                ["reply"] = Cap(turn.Reply, SessionRuntime.MaxRowChars),
                ["tools"] = tools,
                ["at"] = turn.At.ToString("O"),
                ["auto"] = turn.Auto,
            });
        }
        var root = new JsonObject
        {
            ["v"] = SchemaVersion,
            ["updatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["turns"] = array,
        };
        lock (Gate) AtomicFile.WriteAllText(_readTurnsPath, root.ToJsonString(WriteOptions));
    }

    /// <summary>按 <see cref="SessionMemoryBudget"/> 口径保留最近若干回合（从尾部往前累加）。</summary>
    internal static IReadOnlyList<SuperagentTurn> TrimTurns(IReadOnlyList<SuperagentTurn> turns)
    {
        var keep = new List<SuperagentTurn>();
        long chars = 0;
        var rows = 0;
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            var turnChars = Math.Min(turn.Prompt.Length, SessionRuntime.MaxRowChars)
                            + Math.Min(turn.Reply.Length, SessionRuntime.MaxRowChars);
            foreach (var tool in turn.Tools)
                turnChars += Math.Min(tool.Output.Length, SessionRuntime.MaxToolBodyChars);
            var turnRows = 1 + 1 + turn.Tools.Count;
            if (keep.Count > 0 &&
                (rows + turnRows > SessionRuntime.MaxRows || chars + turnChars > SessionRuntime.MaxRowCharsTotal))
                break;
            keep.Insert(0, turn);
            rows += turnRows;
            chars += turnChars;
        }
        return keep;
    }

    // ───────────────────────────── 提示去重（B4 使用） ─────────────────────────────

    /// <summary>该提示键是否已经提示过（键形如 <c>workspace|todoId|status|updatedAt</c>）。</summary>
    public bool HasNotified(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (Gate) return ReadState().Contains(key);
    }

    /// <summary>记一条已提示键（原子合并写盘；保留最近 <see cref="MaxNoticeKeys"/> 条）。</summary>
    public void MarkNotified(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (Gate)
        {
            var keys = ReadState();
            if (!keys.Contains(key)) keys.Add(key);
            if (keys.Count > MaxNoticeKeys) keys.RemoveRange(0, keys.Count - MaxNoticeKeys);
            var root = new JsonObject
            {
                ["v"] = SchemaVersion,
                ["notices"] = new JsonArray(keys.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
            };
            AtomicFile.WriteAllText(_statePath, root.ToJsonString(WriteOptions));
        }
    }

    private List<string> ReadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return [];
            var root = JsonNode.Parse(File.ReadAllText(_statePath, new UTF8Encoding(false))) as JsonObject;
            if (root?["notices"] is not JsonArray array) return [];
            return array.Select(n => n?.GetValue<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .ToList();
        }
        catch (Exception)
        {
            AtomicFile.TryQuarantine(_statePath);
            return [];
        }
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = false };

    private static string? Str(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];
}
