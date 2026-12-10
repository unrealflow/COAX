using System;
using System.Threading.Tasks;

namespace Coax.Desktop.Services.Ui;

/// <summary>宿主对话框边界（plan §2.4）：破坏性操作确认等需要「人是/否」的交互。</summary>
public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message,
        string accept = "确认执行", string cancel = "取消");
}

/// <summary>
/// 应用内确认浮层实现：由当前工作区的 SCM 面板提供 accept/cancel 回调。
/// 面板未挂载（无工作区 / 探针）时直接返回 false，写操作按未授权处理。
/// </summary>
public sealed class InPanelDialogService : IDialogService
{
    public static InPanelDialogService Shared { get; } = new();

    /// <summary>宿主登记：给定文案与「确认」回调，返回 true 表示用户点了确认。</summary>
    public Func<string, string, Func<Task>, Task<bool>>? Handler { get; set; }

    public async Task<bool> ConfirmAsync(string title, string message,
        string accept = "确认执行", string cancel = "取消")
    {
        var handler = Handler;
        if (handler is null) return false;
        return await handler(title, message, () => Task.CompletedTask);
    }
}
