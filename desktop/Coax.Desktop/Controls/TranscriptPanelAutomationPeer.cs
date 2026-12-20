using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls;

/// <summary>
/// U-03：虚拟化会话流的可访问节点。列表级 peer 暴露类型 / 名称摘要（已实现行区间 + 总行数）、
/// 已实现行子 peer 与单选状态；行级子 peer 直接给出行角色 + 文本的可读名（不依赖视觉树扫描）。
/// </summary>
internal sealed class TranscriptPanelAutomationPeer(TranscriptVirtualizingPanel owner)
    : ControlAutomationPeer(owner), ISelectionProvider
{
    private readonly TranscriptVirtualizingPanel _owner = owner;

    public bool CanSelectMultiple => false;

    public bool IsSelectionRequired => false;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    protected override string GetClassNameCore() => "TranscriptVirtualizingPanel";

    protected override string GetNameCore() => _owner.AutomationName();

    protected override bool IsEnabledCore() => _owner.IsEffectivelyEnabled;

    protected override bool HasKeyboardFocusCore() => _owner.FocusedIndexForTest >= 0;

    protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore()
    {
        var list = new List<AutomationPeer>();
        foreach (var (index, row, container) in _owner.RealizedRowSnapshot)
            list.Add(new TranscriptRowAutomationPeer(_owner, this, index, row, container));
        return list.Count > 0 ? list : base.GetOrCreateChildrenCore();
    }

    public IReadOnlyList<AutomationPeer> GetSelection()
    {
        var selected = new List<AutomationPeer>();
        foreach (var (index, row, container) in _owner.RealizedRowSnapshot)
        {
            if (!row.IsSelected) continue;
            selected.Add(new TranscriptRowAutomationPeer(_owner, this, index, row, container));
        }
        return selected;
    }

    /// <summary>行角色的中文读屏标签。</summary>
    internal static string RoleLabel(string role) => role switch
    {
        "user" => "用户",
        "agent" => "助手",
        "thought" => "思考",
        "tool" => "工具",
        "tool-batch" => "工具组",
        "truncation" => "截断摘要",
        "system" => "系统",
        "log" => "日志",
        "error" => "错误",
        "validation" => "校验",
        "permission" => "权限请求",
        "elicitation" => "询问",
        "plan" => "计划",
        "compaction" => "压缩",
        _ => role,
    };

    /// <summary>行可读名：角色标签 + 行正文摘要（限制长度，避免读屏一次念整段）。</summary>
    internal static string DescribeRow(TranscriptRow row)
    {
        var label = RoleLabel(row.Role);
        var text = row switch
        {
            UserRow user => user.Text,
            AssistantRow assistant => assistant.Text,
            ThoughtRow thought => thought.Text,
            ToolRow tool => tool.SummaryLine,
            ToolBatchRow batch => batch.Label,
            TruncationRow truncation => truncation.Label,
            PermissionCardRow permission => permission.Title,
            ElicitationCardRow elicitation => elicitation.HeaderTitle,
            PlanRow plan => plan.Summary,
            CompactionRow compaction => compaction.Summary,
            SystemRow system => system.Text,
            LogRow log => log.Text,
            ErrorRow error => error.Text,
            AutomationEventRow automation => automation.Text,
            SuperagentNoticeRow notice => notice.Text,
            _ => "",
        };
        var clean = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return label;
        return label + "：" + (clean.Length > 96 ? clean[..96] + "…" : clean);
    }
}

/// <summary>U-03：单行子 peer（ListItem + ISelectionItemProvider）。</summary>
internal sealed class TranscriptRowAutomationPeer(
    TranscriptVirtualizingPanel owner,
    AutomationPeer parent,
    int index,
    TranscriptRow row,
    Control container) : AutomationPeer, ISelectionItemProvider
{
    private readonly TranscriptVirtualizingPanel _owner = owner;
    private AutomationPeer? _parent = parent;

    public bool IsSelected => row.IsSelected;

    public ISelectionProvider SelectionContainer => (ISelectionProvider)_parent!;

    public void AddToSelection() => Select();

    public void RemoveFromSelection()
    {
        if (row.IsSelected) row.IsSelected = false;
    }

    public void Select() => _owner.SelectRowForAutomation(row);

    protected override bool TrySetParent(AutomationPeer? parent)
    {
        _parent = parent;
        return true;
    }

    protected override void BringIntoViewCore() => container.BringIntoView();

    protected override string? GetAcceleratorKeyCore() => null;

    protected override string? GetAccessKeyCore() => null;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

    protected override string? GetAutomationIdCore() =>
        "transcript-row-" + (row.Seq > 0
            ? row.Seq.ToString(CultureInfo.InvariantCulture)
            : index.ToString(CultureInfo.InvariantCulture));

    protected override Rect GetBoundingRectangleCore()
    {
        if (TopLevel.GetTopLevel(container) is { } top &&
            container.TranslatePoint(new Point(0, 0), top) is { } origin)
            return new Rect(origin, container.Bounds.Size);
        return default;
    }

    protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore() => [];

    protected override string GetClassNameCore() => "TranscriptRow";

    protected override AutomationPeer? GetLabeledByCore() => null;

    protected override string GetNameCore() => TranscriptPanelAutomationPeer.DescribeRow(row);

    protected override AutomationPeer? GetParentCore() => _parent;

    protected override bool HasKeyboardFocusCore() => _owner.FocusedIndexForTest == index;

    protected override bool IsContentElementCore() => true;

    protected override bool IsControlElementCore() => true;

    protected override bool IsEnabledCore() => _owner.IsEffectivelyEnabled;

    protected override bool IsKeyboardFocusableCore() => false;

    protected override void SetFocusCore()
    {
    }

    protected override bool ShowContextMenuCore() => false;
}
