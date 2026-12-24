using Coax.Acp;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// 一条子代理工具行的卡片段（C1）：把子会话的输入 / 进度 / 思考 / 子工具 / 输出 / 结果挂成
/// <see cref="ToolRow"/> 的详情段。子会话帧只进这里（<see cref="MainWindowViewModel.ApplyChildUpdate"/>），
/// 不进主会话流；正文按 ≤100 ms 节奏物化，避免每个分片都把整段正文拷一遍。
/// </summary>
internal sealed class SubagentCardRow
{
    /// <summary>正文物化间隔（对齐 ChatACP 的 SUBAGENT_FLUSH_MS）。末尾一片最多滞后这么久才上图。</summary>
    internal const int FlushIntervalMs = 100;

    private static readonly SubagentCardGroup[] Groups =
    [
        SubagentCardGroup.Input,
        SubagentCardGroup.Progress,
        SubagentCardGroup.Thought,
        SubagentCardGroup.Tools,
        SubagentCardGroup.Output,
        SubagentCardGroup.Result,
    ];

    private readonly ToolRow _row;
    private readonly SubagentCardModel _model = new();
    private readonly ToolSection?[] _slots = new ToolSection?[6];
    private long _lastFlushTick = Environment.TickCount64;

    public SubagentCardRow(ToolRow row) => _row = row;

    public ToolRow Row => _row;

    public void AppendInput(string? chunk)
    {
        if (_model.AppendInput(chunk)) Touch(SubagentCardGroup.Input);
    }

    public void AppendThought(string? chunk)
    {
        if (_model.AppendThought(chunk)) Touch(SubagentCardGroup.Thought);
    }

    public void AppendOutput(string? chunk)
    {
        if (_model.AppendOutput(chunk)) Touch(SubagentCardGroup.Output);
    }

    public void UpsertTool(GrokToolCall? call)
    {
        if (_model.UpsertTool(call)) Touch(SubagentCardGroup.Tools);
    }

    /// <summary>进度 / 终态计数：生命周期通知一到就物化（次数少，不必等时间片，也顺手带走尾部脏段）。</summary>
    public void SetProgress(SubagentEvent evt)
    {
        _model.SetProgress(evt);
        Flush();
    }

    /// <summary>完成通知的结论：一到就物化。</summary>
    public void SetResult(string? output)
    {
        _model.SetResult(output);
        Flush();
    }

    /// <summary>
    /// 到点才物化：分片很密时最多每 <see cref="FlushIntervalMs"/> 更新一次段正文。
    /// 分组首次出现内容时立即上图，否则第一条分片要等下一片才可见。
    /// </summary>
    private void Touch(SubagentCardGroup group)
    {
        if (_slots[(int)group] is null)
        {
            Flush();
            return;
        }
        var now = Environment.TickCount64;
        if (now - _lastFlushTick < FlushIntervalMs) return;
        Flush(now);
    }

    /// <summary>把脏分组的正文写回段（段对象创建一次，之后原地换正文）。</summary>
    private void Flush(long now = 0)
    {
        foreach (var group in Groups)
        {
            if (!_model.IsDirty(group)) continue;
            if (_model.SectionOf(group) is not { } section) continue;
            Sync(section);
        }
        _model.MarkClean();
        _lastFlushTick = now > 0 ? now : Environment.TickCount64;
    }

    private void Sync(SubagentCardSection section)
    {
        var slot = (int)section.Group;
        if (_slots[slot] is { } existing)
        {
            existing.UpdateBody(section.Body);
            return;
        }
        var created = new ToolSection(section.Label, section.Kind, section.Body);
        _slots[slot] = created;
        _row.Sections.Insert(InsertIndex(slot), created);
    }

    /// <summary>按分组固定顺序插入：在它之前已有内容的段数就是落点。</summary>
    private int InsertIndex(int slot)
    {
        var index = 0;
        for (var i = 0; i < slot; i++)
        {
            if (_slots[i] is not null) index++;
        }
        return index;
    }
}
