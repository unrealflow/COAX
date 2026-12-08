using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Acp;

public enum TranscriptEntryKind
{
    UserPrompt,
    AgentMessage,
    AgentThought,
    ToolCall,
    Plan,
    System,
    TurnResult,
    Error,
}

public sealed record TranscriptEntry(
    TranscriptEntryKind Kind,
    string Text,
    DateTimeOffset At,
    string? ToolName = null,
    string? ToolStatus = null);

/// <summary>
/// 会话记录层（ChatACP <c>transcriptMirror</c> 的桌面版对应物）。
/// 内存里保留条目供 UI 增量渲染，同时按需追加 JSONL 供导出与问题定位。
/// </summary>
public sealed class TranscriptRecorder : IAsyncDisposable
{
    /// <summary>会话记录保留的条目上限：长会话回放不能把整段历史都常驻内存。</summary>
    public const int MaxEntries = SessionMemoryBudget.TranscriptEntries;

    /// <summary>条目正文总量上限（字符，约 2 MB UTF-16）：单条正文很大时先按重量回收。</summary>
    public const long MaxChars = SessionMemoryBudget.TranscriptChars;

    private readonly List<TranscriptEntry> _entries = [];
    private readonly object _gate = new();
    private readonly StreamWriter? _sink;
    private long _chars;

    public TranscriptRecorder(string? jsonlPath = null)
    {
        if (!string.IsNullOrWhiteSpace(jsonlPath))
        {
            var dir = Path.GetDirectoryName(jsonlPath!);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _sink = new StreamWriter(new FileStream(jsonlPath!, FileMode.Append, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        }
    }

    public IReadOnlyList<TranscriptEntry> Entries
    {
        get { lock (_gate) return _entries.ToArray(); }
    }

    public event Action<TranscriptEntry>? Appended;

    public TranscriptEntry Add(TranscriptEntryKind kind, string text, string? toolName = null,
        string? toolStatus = null)
    {
        var entry = new TranscriptEntry(kind, text, DateTimeOffset.UtcNow, toolName, toolStatus);
        // 只有落盘目标或订阅者需要这份内存副本；两者都没有时记录层是纯写穿通道，
        // 再把条目留在 List 里就是一份没人读的 100 万字符副本（2026-12-08 内存对照 P2）。
        var retain = _sink is not null || Appended is not null;
        if (retain)
        {
            lock (_gate)
            {
                _entries.Add(entry);
                _chars += entry.Text.Length;
                TrimLocked();
            }
        }
        if (_sink is not null)
        {
            _sink.WriteLine(JsonSerializer.Serialize(entry));
        }
        try { Appended?.Invoke(entry); } catch { /* UI 回调兜底 */ }
        return entry;
    }

    /// <summary>
    /// 会话记录只保留可读文本：此前连 <c>update.Payload</c> 的 JSON 子树一起留，
    /// 而条目预算只按 Text 计重。真实会话回放（2.4 万条更新）实测因此常驻约 45 MB 托管堆；
    /// Payload 没有读者（JSONL / Markdown 导出都只用 Kind / Text / ToolName / ToolStatus）。
    /// </summary>
    public TranscriptEntry AddUpdate(GrokUpdate update) => update.Kind switch
    {
        GrokUpdateKind.AgentMessageChunk => Add(TranscriptEntryKind.AgentMessage, update.Text ?? ""),
        GrokUpdateKind.AgentThoughtChunk => Add(TranscriptEntryKind.AgentThought, update.Text ?? ""),
        GrokUpdateKind.ToolCall or GrokUpdateKind.ToolCallUpdate => Add(
            TranscriptEntryKind.ToolCall,
            update.ToolCall?.Title ?? update.ToolCall?.ToolName ?? "[tool]",
            update.ToolCall?.ToolName,
            update.ToolCall?.Status),
        _ => Add(TranscriptEntryKind.System, update.RawKind),
    };

    /// <summary>超限时从头部成批丢弃：记录是诊断 / 导出用途，旧条目按窗口回收。</summary>
    private void TrimLocked()
    {
        while (_entries.Count > MaxEntries || _chars > MaxChars)
        {
            var count = Math.Min(256, _entries.Count);
            for (var i = 0; i < count; i++) _chars -= _entries[i].Text.Length;
            _entries.RemoveRange(0, count);
        }
    }

    public TranscriptEntry AddPromptResult(GrokPromptResult result) => Add(
        TranscriptEntryKind.TurnResult,
        $"stopReason={result.StopReason ?? "?"} tokens={result.Usage?.TotalTokens?.ToString() ?? "?"}");

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        lock (_gate)
        {
            foreach (var e in _entries)
            {
                sb.Append(e.Kind switch
                {
                    TranscriptEntryKind.UserPrompt => "## 用户\n\n",
                    TranscriptEntryKind.AgentMessage => "## 助手\n\n",
                    TranscriptEntryKind.AgentThought => "## 思考\n\n",
                    TranscriptEntryKind.ToolCall => "## 工具调用\n\n",
                    TranscriptEntryKind.TurnResult => "## 回合结果\n\n",
                    _ => "## 系统\n\n",
                });
                sb.Append(e.Text).Append("\n\n");
            }
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (_sink is not null)
        {
            await _sink.FlushAsync().ConfigureAwait(false);
            await _sink.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static class JsonSerializer
    {
        public static string Serialize(TranscriptEntry e) => new JsonObject
        {
            ["kind"] = e.Kind.ToString(),
            ["text"] = e.Text,
            ["at"] = e.At.ToString("O"),
            ["toolName"] = e.ToolName,
            ["toolStatus"] = e.ToolStatus,
        }.ToJsonString();
    }
}
