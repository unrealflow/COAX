using System.Collections.Generic;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Coax.Desktop.ViewModels;

/// <summary>状态栏按钮的对齐侧：靠左组贴左缘，靠右组贴右缘。</summary>
public enum StatusBarAlignment
{
    Left,
    Right,
}

/// <summary>状态栏按钮里的一段「图标 + 文本」（如 Git 项的仓库 / 分支 / 同步三段）。</summary>
public sealed record StatusBarSegment(string Text, string? IconKey = null)
{
    /// <summary>图标资源键非空时才显示图标（文本段可以只给文字）。</summary>
    public bool HasIcon => !string.IsNullOrEmpty(IconKey);

    /// <summary>文本非空时才渲染文字（单图标段不占文本位）。</summary>
    public bool HasText => !string.IsNullOrEmpty(Text);
}

/// <summary>
/// 右栏底部状态栏按钮的统一接口：新按钮实现本接口（或继承 <see cref="StatusBarItemBase"/>）
/// 并注册到 <see cref="StatusBarViewModel"/> 即可增删；对齐侧与优先级由按钮自己声明，
/// 右键菜单统一按 <see cref="Title"/> 列出并切换 <see cref="IsVisible"/>。
/// </summary>
public interface IStatusBarItem : INotifyPropertyChanged
{
    /// <summary>稳定标识：右键菜单显隐持久化用（写入 coax-layout.json）。</summary>
    string Id { get; }

    /// <summary>右键菜单里显示的名称（如「Git 状态」）。</summary>
    string Title { get; }

    /// <summary>靠左或靠右分组。</summary>
    StatusBarAlignment Alignment { get; }

    /// <summary>同侧排序优先级：数值越大越靠近所在侧边缘（Left 组越靠左，Right 组越靠右）。</summary>
    int Priority { get; }

    /// <summary>用户显隐开关（右键菜单勾选）；与 <see cref="IsAvailable"/> 同时为真才显示。</summary>
    bool IsVisible { get; set; }

    /// <summary>当前工作区是否有内容可展示（例如非 Git 工作区隐藏 Git 项）。</summary>
    bool IsAvailable { get; }

    string ToolTip { get; }

    IRelayCommand? Command { get; }

    /// <summary>按钮内容，按顺序渲染成「图标 + 文本」段。</summary>
    IReadOnlyList<StatusBarSegment> Segments { get; }
}

/// <summary>
/// 状态栏按钮的公共基类：Id / 标题 / 对齐 / 优先级在构造时固定，显隐开关与可用性可随状态变化。
/// </summary>
public abstract partial class StatusBarItemBase : ObservableObject, IStatusBarItem
{
    protected StatusBarItemBase(string id, string title, StatusBarAlignment alignment, int priority,
        IRelayCommand? command = null)
    {
        Id = id;
        Title = title;
        Alignment = alignment;
        Priority = priority;
        Command = command;
    }

    public string Id { get; }

    public string Title { get; }

    public StatusBarAlignment Alignment { get; }

    public int Priority { get; }

    public IRelayCommand? Command { get; protected set; }

    [ObservableProperty]
    private bool _isVisible = true;

    public virtual bool IsAvailable => true;

    public virtual string ToolTip => Title;

    public virtual IReadOnlyList<StatusBarSegment> Segments => [];
}
