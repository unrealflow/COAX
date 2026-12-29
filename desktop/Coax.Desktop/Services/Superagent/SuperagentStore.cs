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

/// <summary>回合内一段连续内容的种类：思考 / 正文 / 工具调用。</summary>
public enum SuperagentSegmentKind
{
    Thought,
    Assistant,
    Tool,
}

/// <summary>
/// 回合内的顺序段（刷新回放用）。<see cref="Text"/> 对思考与正文是拼接后的整段，
/// 对工具是输出；<see cref="Name"/> 只对工具有效，<see cref="CallId"/> 只在本轮内存里用于回填工具输出。
/// </summary>
public sealed record SuperagentSegment(
    SuperagentSegmentKind Kind,
    string Text,
    string? Name = null,
    string? CallId = null,
    bool Failed = false);

/// <summary>一次 Super 回合：用户请求、助手最终回复与工具摘要。<see cref="Auto"/> 标记自动继续轮（恢复时不当用户消息渲染）。</summary>
public sealed record SuperagentTurn(
    string Prompt,
    string Reply,
    IReadOnlyList<SuperagentStoredTool> Tools,
    DateTimeOffset At,
    bool Auto = false,
    ContextUsage? Usage = null,
    IReadOnlyList<SuperagentSegment>? Segments = null,
    /// <summary>本回合用户附图（schema v4）：字节在侧车目录，重建模型上下文时按引用回读。</summary>
    IReadOnlyList<SuperagentTurnImage>? Images = null);

/// <summary>
/// 一次上下文压缩（schema v3）：摘要覆盖 <see cref="FromAt"/>–<see cref="ToAt"/> 的回合，
/// 恢复时按 <see cref="At"/> 顺序插入压缩卡与摘要边界。
/// </summary>
public sealed record SuperagentCompaction(
    DateTimeOffset At,
    string Summary,
    DateTimeOffset FromAt,
    DateTimeOffset ToAt,
    long? TokensBefore,
    long? TokensAfter,
    string? Model,
    long ElapsedMs);

/// <summary>session.json 的一次完整读取：回合、压缩摘要与 MAF agent session 序列化状态。</summary>
public sealed record SuperagentSnapshot(
    IReadOnlyList<SuperagentTurn> Turns,
    IReadOnlyList<SuperagentCompaction> Compactions,
    string? AgentSessionJson,
    /// <summary>序列化这份 agent session 时使用的模型 Key（旧 schema 为 null）：换模型后不还原。</summary>
    string? AgentSessionModel = null,
    /// <summary>读取时文件损坏（已隔离，本次返回空；调用方 / 日志可见，B1-4）。</summary>
    bool IsCorrupt = false);

/// <summary>
/// Super 全局会话的本地存储（设计文档 §3.5）：<c>%LOCALAPPDATA%\Coax\superagent\</c>。
/// <para>
/// <c>session.json</c> 是对话回合（原子写，崩溃只留临时文件）；<c>state.json</c> 是跨重启的提示去重键。
/// 历史按 <see cref="SessionMemoryBudget"/> 口径裁剪：行数 / 正文总量 / 单行 / 工具内联段，不另立数字。
/// </para>
/// </summary>
public sealed class SuperagentStore
{
    public const int SchemaVersion = 4;
    private const int MaxNoticeKeys = 500;

    /// <summary>侧车图片保留预算（所有保留回合合计）：超出后从最旧回合开始丢图，回合正文仍保留。</summary>
    public const long MaxRetainedImageBytes = 32L * 1024 * 1024;

    private static readonly object Gate = new();

    private readonly HashSet<string> _quarantinedOnce = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _readTurnsPath;
    private readonly string _statePath;

    public SuperagentStore(string? root = null)
    {
        root ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Coax", "superagent");
        Root = root;
        _readTurnsPath = Path.Combine(root, "session.json");
        _statePath = Path.Combine(root, "state.json");
        Images = new SuperagentImageStore(root, Gate);
    }

    public string Root { get; }

    /// <summary>附图侧车存储：发送时写、重放时读、保存快照时清理未引用文件。</summary>
    public SuperagentImageStore Images { get; }

    public string SessionPath => _readTurnsPath;

    public string StatePath => _statePath;

    // ───────────────────────────── 会话回合 ─────────────────────────────

    /// <summary>读回全部回合；文件缺失 / 损坏时返回空并隔离损坏文件（不覆盖原字节）。</summary>
    public IReadOnlyList<SuperagentTurn> LoadTurns() => LoadSnapshot().Turns;

    /// <summary>读回回合、压缩摘要与 agent session 状态（schema v2 没有后两者时按空处理）。</summary>
    public SuperagentSnapshot LoadSnapshot()
    {
        var text = ReadTextOrNull(_readTurnsPath);
        if (text is null)
            return new SuperagentSnapshot([], [], null);
        if (string.IsNullOrWhiteSpace(text))
            return new SuperagentSnapshot([], [], null);
        try
        {
            var root = JsonNode.Parse(text) as JsonObject;
            if (root is null)
            {
                QuarantineOnce(_readTurnsPath);
                return new SuperagentSnapshot([], [], null, null, IsCorrupt: true);
            }
            return new SuperagentSnapshot(
                ReadTurns(root["turns"] as JsonArray),
                ReadCompactions(root["compactions"] as JsonArray),
                Str(root, "agentSession"),
                Str(root, "agentSessionModel"));
        }
        catch (Exception ex)
        {
            QuarantineOnce(_readTurnsPath);
            System.Diagnostics.Trace.WriteLine($"[superagent-store] session.json 损坏：{ex.Message}");
            return new SuperagentSnapshot([], [], null, null, IsCorrupt: true);
        }
    }

    private static string? ReadTextOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, new UTF8Encoding(false)) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>同一路径在本次运行只隔离一次，避免每次读取都重复生成隔离副本（B1-4）。</summary>
    private void QuarantineOnce(string path)
    {
        if (!_quarantinedOnce.Add(path)) return;
        var quarantined = AtomicFile.TryQuarantine(path);
        if (quarantined is not null)
            System.Diagnostics.Trace.WriteLine($"[superagent-store] 损坏文件已隔离 {path} → {quarantined}");
    }

    private static long ReadRev(JsonObject? root) =>
        root is not null && root["__rev"] is JsonValue value && value.TryGetValue<long>(out var rev) ? rev : 0;

    private static List<SuperagentTurn> ReadTurns(JsonArray? array)
    {
        var turns = new List<SuperagentTurn>(array?.Count ?? 0);
        if (array is null) return turns;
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
            turns.Add(new SuperagentTurn(Str(turn, "prompt") ?? "", Str(turn, "reply") ?? "", tools, when, auto,
                ReadUsage(turn["usage"] as JsonObject), ReadSegments(turn["segments"] as JsonArray),
                ReadImages(turn["images"] as JsonArray)));
        }
        return turns;
    }

    /// <summary>schema v4 的附图引用；旧文件没有该字段时返回 null（按纯文本回合重放）。</summary>
    private static List<SuperagentTurnImage>? ReadImages(JsonArray? array)
    {
        if (array is not { Count: > 0 }) return null;
        var images = new List<SuperagentTurnImage>(array.Count);
        foreach (var node in array)
        {
            if (node is not JsonObject image) continue;
            var file = Str(image, "file") ?? "";
            if (file.Length == 0) continue;
            images.Add(new SuperagentTurnImage(
                file,
                Str(image, "mime") ?? "image/png",
                Long(image, "bytes") ?? 0,
                (int)Math.Clamp(Long(image, "width") ?? 0, int.MinValue, int.MaxValue),
                (int)Math.Clamp(Long(image, "height") ?? 0, int.MinValue, int.MaxValue)));
        }
        return images.Count > 0 ? images : null;
    }

    private static List<SuperagentCompaction> ReadCompactions(JsonArray? array)
    {
        var compactions = new List<SuperagentCompaction>(array?.Count ?? 0);
        if (array is null) return compactions;
        foreach (var node in array)
        {
            if (node is not JsonObject compaction) continue;
            var summary = Str(compaction, "summary") ?? "";
            if (summary.Length == 0) continue;
            var at = TimeOf(compaction, "at");
            compactions.Add(new SuperagentCompaction(
                at, summary,
                TimeOf(compaction, "fromAt", at),
                TimeOf(compaction, "toAt", at),
                Long(compaction, "tokensBefore"),
                Long(compaction, "tokensAfter"),
                Str(compaction, "model"),
                Long(compaction, "elapsedMs") ?? 0));
        }
        return compactions;
    }

    private static DateTimeOffset TimeOf(JsonObject node, string name, DateTimeOffset? fallback = null) =>
        DateTimeOffset.TryParse(Str(node, name), out var parsed) ? parsed : fallback ?? DateTimeOffset.UtcNow;

    private static JsonArray WriteCompactions(IReadOnlyList<SuperagentCompaction> compactions)
    {
        var array = new JsonArray();
        foreach (var compaction in compactions)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["at"] = compaction.At.ToString("O"),
                ["summary"] = compaction.Summary,
                ["fromAt"] = compaction.FromAt.ToString("O"),
                ["toAt"] = compaction.ToAt.ToString("O"),
                ["tokensBefore"] = compaction.TokensBefore,
                ["tokensAfter"] = compaction.TokensAfter,
                ["model"] = compaction.Model,
                ["elapsedMs"] = compaction.ElapsedMs,
            });
        }
        return array;
    }

    /// <summary>写回合列表（调用方已按预算裁剪；这里再兜一次按预算截断），保留已有摘要与 agent 状态。</summary>
    public void SaveTurns(IReadOnlyList<SuperagentTurn> turns)
    {
        // B1-4：读改写与写入在同一把锁内完成，避免 SaveTurns 与 SaveSession 互相覆盖摘要 / agent 状态。
        lock (Gate)
        {
            var snapshot = LoadSnapshot();
            SaveSession(turns, snapshot.Compactions, snapshot.AgentSessionJson, snapshot.AgentSessionModel);
        }
    }

    /// <summary>写完整会话（schema v3）：回合、压缩摘要与 MAF agent session 序列化 JSON。</summary>
    public void SaveSession(IReadOnlyList<SuperagentTurn> turns,
        IReadOnlyList<SuperagentCompaction>? compactions = null, string? agentSessionJson = null,
        string? agentSessionModel = null)
    {
        var trimmed = TrimTurnImages(TrimTurns(turns));
        var array = WriteTurns(trimmed);
        lock (Gate)
        {
            long rev = 0;
            try
            {
                if (File.Exists(_readTurnsPath))
                {
                    var existing = JsonNode.Parse(File.ReadAllText(_readTurnsPath, new UTF8Encoding(false))) as JsonObject;
                    rev = ReadRev(existing);
                }
            }
            catch (Exception)
            {
                QuarantineOnce(_readTurnsPath);
                rev = 0;
            }
            var root = new JsonObject
            {
                ["v"] = SchemaVersion,
                ["__rev"] = rev + 1,
                ["updatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["turns"] = array,
                ["compactions"] = WriteCompactions(compactions ?? []),
                ["agentSession"] = agentSessionJson,
                ["agentSessionModel"] = agentSessionJson is null ? null : agentSessionModel,
            };
            AtomicFile.WriteAllText(_readTurnsPath, root.ToJsonString(WriteOptions));
        }
        // 落盘成功后清掉本快照不再引用的附图：只动 images 目录，回合正文按原有预算保留。
        Images.Prune(ReferencedImageFiles(trimmed));
    }

    /// <summary>回合数组的线上格式（session.json 与归档共用；调用方负责裁剪与上限）。</summary>
    private static JsonArray WriteTurns(IReadOnlyList<SuperagentTurn> turns)
    {
        var array = new JsonArray();
        foreach (var turn in turns)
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
                ["usage"] = WriteUsage(turn.Usage),
                ["segments"] = WriteSegments(turn.Segments),
                ["images"] = WriteImages(turn.Images),
            });
        }
        return array;
    }

    // ───────────────────────────── 历史对话归档 ─────────────────────────────

    /// <summary>归档对话的检索条目：时间、首条用户消息、回合数与模型（列表只读文件头，不载入正文）。</summary>
    public sealed record SuperagentConversationInfo(
        string Id, DateTimeOffset ArchivedAt, string Title, int TurnCount, string? Model);

    /// <summary>归档目录：每段旧对话一个 JSON，与当前 session.json 分开。</summary>
    public string ConversationsRoot => Path.Combine(Root, "conversations");

    /// <summary>
    /// 归档一段对话（新会话 / 载入历史前调用）：回合、压缩摘要与模型写进 <c>conversations/&lt;id&gt;.json</c>。
    /// 附图属于当前会话的侧车，归档后不再保持引用，因此归档只保留文字回合（正文 / 思考 / 工具摘要）。
    /// 空对话不产生归档文件。
    /// </summary>
    public string? ArchiveConversation(IReadOnlyList<SuperagentTurn> turns,
        IReadOnlyList<SuperagentCompaction>? compactions, string? model)
    {
        if (turns.Count == 0) return null;
        var archivedAt = DateTimeOffset.UtcNow;
        var id = archivedAt.ToLocalTime().ToString("yyyyMMdd-HHmmss") + "-" +
                 Guid.NewGuid().ToString("N")[..8];
        var plain = turns.Select(turn => turn.Images is null ? turn : turn with { Images = null }).ToList();
        var root = new JsonObject
        {
            ["v"] = 1,
            ["archivedAt"] = archivedAt.ToString("O"),
            ["model"] = model,
            ["turns"] = WriteTurns(plain),
            ["compactions"] = WriteCompactions(compactions ?? []),
        };
        lock (Gate)
        {
            Directory.CreateDirectory(ConversationsRoot);
            AtomicFile.WriteAllText(Path.Combine(ConversationsRoot, id + ".json"),
                root.ToJsonString(WriteOptions));
        }
        return id;
    }

    /// <summary>列出归档对话（按归档时间倒序）；单个损坏文件跳过，不影响其余条目。</summary>
    public IReadOnlyList<SuperagentConversationInfo> ListConversations()
    {
        if (!Directory.Exists(ConversationsRoot)) return [];
        var list = new List<SuperagentConversationInfo>();
        foreach (var path in Directory.EnumerateFiles(ConversationsRoot, "*.json"))
        {
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(path, new UTF8Encoding(false))) as JsonObject;
                if (root is null) continue;
                var turns = ReadTurns(root["turns"] as JsonArray);
                if (turns.Count == 0) continue;
                var archivedAt = DateTimeOffset.TryParse(Str(root, "archivedAt"), out var when)
                    ? when
                    : File.GetLastWriteTimeUtc(path);
                var title = turns.FirstOrDefault(turn => !turn.Auto && turn.Prompt.Length > 0)?.Prompt ?? "(empty)";
                if (title.Length > 80) title = title[..80] + "…";
                list.Add(new SuperagentConversationInfo(
                    Path.GetFileNameWithoutExtension(path), archivedAt, title, turns.Count, Str(root, "model")));
            }
            catch (Exception)
            {
                // 损坏的归档从列表隐藏，文件保留待人工检查。
            }
        }
        return list.OrderByDescending(item => item.ArchivedAt).ToList();
    }

    /// <summary>读取归档对话的回合与压缩摘要；id 越界 / 文件缺失 / 损坏返回 null。</summary>
    public SuperagentSnapshot? LoadConversation(string id)
    {
        var path = ConversationPath(id);
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path, new UTF8Encoding(false))) as JsonObject;
            if (root is null) return null;
            return new SuperagentSnapshot(ReadTurns(root["turns"] as JsonArray),
                ReadCompactions(root["compactions"] as JsonArray), null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>归档 id 只允许文件名（字母 / 数字 / 连字符），解析后的路径必须仍在归档目录内。</summary>
    private string? ConversationPath(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        foreach (var ch in id)
            if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_') return null;
        var full = Path.GetFullPath(Path.Combine(ConversationsRoot, id + ".json"));
        var rootFull = Path.GetFullPath(ConversationsRoot).TrimEnd(Path.DirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>
    /// 图片保留预算：从最新回合往前累加，超出 <see cref="MaxRetainedImageBytes"/> 的旧图丢掉（回合保留）。
    /// 每回合最多 8 张，与 composer 的附件上限一致；旧 schema / 纯文本回合原样返回。
    /// </summary>
    internal static IReadOnlyList<SuperagentTurn> TrimTurnImages(IReadOnlyList<SuperagentTurn> turns)
    {
        if (turns.Count == 0) return turns;
        long kept = 0;
        var result = new List<SuperagentTurn>(turns.Count);
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            if (turn.Images is not { Count: > 0 } images)
            {
                result.Insert(0, turn);
                continue;
            }
            var keep = new List<SuperagentTurnImage>(Math.Min(images.Count, 8));
            foreach (var image in images)
            {
                if (keep.Count >= 8) break;
                if (image.Bytes > 0 && kept + image.Bytes > MaxRetainedImageBytes) continue;
                keep.Add(image);
                kept += Math.Max(0, image.Bytes);
            }
            result.Insert(0, keep.Count == images.Count ? turn : turn with { Images = keep.Count > 0 ? keep : null });
        }
        return result;
    }

    /// <summary>本快照引用到的图片文件名（给 <see cref="SuperagentImageStore.Prune"/> 用）。</summary>
    internal static HashSet<string> ReferencedImageFiles(IReadOnlyList<SuperagentTurn> turns)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in turns)
        {
            if (turn.Images is not { Count: > 0 } images) continue;
            foreach (var image in images)
                if (!string.IsNullOrWhiteSpace(image.File)) keep.Add(image.File);
        }
        return keep;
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
            var turnRows = 2;
            if (turn.Segments is { Count: > 0 } segments)
            {
                // 新 schema：段已经按真实顺序包含思考 / 正文 / 工具，不再按 tools 重复计数。
                turnRows += segments.Count;
                foreach (var segment in segments)
                    turnChars += Math.Min(segment.Text.Length, SessionRuntime.MaxRowChars);
            }
            else
            {
                turnRows += turn.Tools.Count;
                foreach (var tool in turn.Tools)
                    turnChars += Math.Min(tool.Output.Length, SessionRuntime.MaxToolBodyChars);
            }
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
            long rev = 0;
            try
            {
                if (File.Exists(_statePath))
                    rev = ReadRev(JsonNode.Parse(File.ReadAllText(_statePath, new UTF8Encoding(false))) as JsonObject);
            }
            catch (Exception)
            {
                rev = 0;
            }
            var root = new JsonObject
            {
                ["v"] = SchemaVersion,
                ["__rev"] = rev + 1,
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
        catch (Exception ex)
        {
            QuarantineOnce(_statePath);
            System.Diagnostics.Trace.WriteLine($"[superagent-store] state.json 损坏：{ex.Message}");
            return [];
        }
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = false };

    /// <summary>回合用量落盘：只存本回合与本次调用计数，恢复时会话累计再逐回合累加。</summary>
    private static JsonNode? WriteUsage(ContextUsage? usage)
    {
        if (usage is null) return null;
        return new JsonObject
        {
            ["modelId"] = usage.ModelId,
            ["inputTokens"] = usage.InputTokens,
            ["outputTokens"] = usage.OutputTokens,
            ["totalTokens"] = usage.TotalTokens,
            ["cachedReadTokens"] = usage.CachedReadTokens,
            ["cacheCreationTokens"] = usage.Session?.CacheCreationTokens,
            ["reasoningTokens"] = usage.ReasoningTokens,
            ["modelCalls"] = usage.Session?.ModelCalls,
            ["apiDurationMs"] = usage.Session?.ApiDurationMs,
        };
    }

    private static ContextUsage? ReadUsage(JsonObject? usage)
    {
        if (usage is null) return null;
        var input = Long(usage, "inputTokens");
        var output = Long(usage, "outputTokens");
        var total = Long(usage, "totalTokens");
        var cached = Long(usage, "cachedReadTokens");
        var creation = Long(usage, "cacheCreationTokens");
        var reasoning = Long(usage, "reasoningTokens");
        var calls = Int(usage, "modelCalls");
        var apiMs = Int(usage, "apiDurationMs");
        if (input is null && output is null && total is null && cached is null && reasoning is null &&
            calls is null && apiMs is null && Str(usage, "modelId") is null)
            return null;
        var session = new ContextSessionUsage(input, output, total, cached, creation, reasoning, calls, apiMs, 1);
        return new ContextUsage(Str(usage, "modelId"), input, output, total, cached, reasoning, session);
    }

    private static JsonArray? WriteSegments(IReadOnlyList<SuperagentSegment>? segments)
    {
        if (segments is not { Count: > 0 }) return null;
        var array = new JsonArray();
        foreach (var segment in segments)
        {
            var max = segment.Kind == SuperagentSegmentKind.Tool
                ? SessionRuntime.MaxToolBodyChars
                : SessionRuntime.MaxRowChars;
            var node = new JsonObject
            {
                ["kind"] = KindName(segment.Kind),
                ["text"] = Cap(segment.Text, max),
            };
            if (!string.IsNullOrEmpty(segment.Name)) node["name"] = segment.Name;
            if (segment.Failed) node["failed"] = true;
            array.Add((JsonNode)node);
        }
        return array;
    }

    private static IReadOnlyList<SuperagentSegment>? ReadSegments(JsonArray? array)
    {
        if (array is not { Count: > 0 }) return null;
        var segments = new List<SuperagentSegment>(array.Count);
        foreach (var node in array)
        {
            if (node is not JsonObject segment) continue;
            if (ParseKind(Str(segment, "kind")) is not { } kind) continue;
            segments.Add(new SuperagentSegment(kind, Str(segment, "text") ?? "", Str(segment, "name"),
                null, segment["failed"] is JsonValue flag && flag.TryGetValue<bool>(out var failed) && failed));
        }
        return segments.Count > 0 ? segments : null;
    }

    private static string KindName(SuperagentSegmentKind kind) => kind switch
    {
        SuperagentSegmentKind.Thought => "thought",
        SuperagentSegmentKind.Assistant => "assistant",
        _ => "tool",
    };

    private static SuperagentSegmentKind? ParseKind(string? kind) => kind switch
    {
        "thought" => SuperagentSegmentKind.Thought,
        "assistant" => SuperagentSegmentKind.Assistant,
        "tool" => SuperagentSegmentKind.Tool,
        _ => null,
    };

    private static JsonArray? WriteImages(IReadOnlyList<SuperagentTurnImage>? images)
    {
        if (images is not { Count: > 0 }) return null;
        var array = new JsonArray();
        foreach (var image in images)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["file"] = image.File,
                ["mime"] = image.MimeType,
                ["bytes"] = image.Bytes,
                ["width"] = image.Width,
                ["height"] = image.Height,
            });
        }
        return array;
    }

    private static long? Long(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static int? Int(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static string? Str(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];
}
