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
    string? ToolStatus = null,
    JsonObject? Payload = null);

/// <summary>
/// 会话记录层（ChatACP <c>transcriptMirror</c> 的桌面版对应物）。
/// 内存里保留条目供 UI 增量渲染，同时按需追加 JSONL 供导出与问题定位。
/// </summary>
public sealed class TranscriptRecorder : IAsyncDisposable
{
    private readonly List<TranscriptEntry> _entries = [];
    private readonly object _gate = new();
    private readonly StreamWriter? _sink;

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
        string? toolStatus = null, JsonObject? payload = null)
    {
        var entry = new TranscriptEntry(kind, text, DateTimeOffset.UtcNow, toolName, toolStatus, payload);
        lock (_gate) _entries.Add(entry);
        if (_sink is not null)
        {
            _sink.WriteLine(JsonSerializer.Serialize(entry));
        }
        try { Appended?.Invoke(entry); } catch { /* UI 回调兜底 */ }
        return entry;
    }

    public TranscriptEntry AddUpdate(GrokUpdate update) => update.Kind switch
    {
        GrokUpdateKind.AgentMessageChunk => Add(TranscriptEntryKind.AgentMessage, update.Text ?? ""),
        GrokUpdateKind.AgentThoughtChunk => Add(TranscriptEntryKind.AgentThought, update.Text ?? ""),
        GrokUpdateKind.ToolCall or GrokUpdateKind.ToolCallUpdate => Add(
            TranscriptEntryKind.ToolCall,
            update.ToolCall?.Title ?? update.ToolCall?.ToolName ?? "[tool]",
            update.ToolCall?.ToolName,
            update.ToolCall?.Status,
            update.Payload),
        _ => Add(TranscriptEntryKind.System, update.RawKind, payload: update.Payload),
    };

    public TranscriptEntry AddPromptResult(GrokPromptResult result) => Add(
        TranscriptEntryKind.TurnResult,
        $"stopReason={result.StopReason ?? "?"} tokens={result.Usage?.TotalTokens?.ToString() ?? "?"}",
        payload: result.Raw);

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
