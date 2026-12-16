using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace Coax.Desktop.Services.Ui;

/// <summary>
/// 生产剪贴板：目标 <see cref="TopLevel"/> 由窗口在挂载时登记；调用统一回到 UI 线程。
/// 窗口尚未登记（启动早期 / 探针无窗口）时静默跳过。
/// </summary>
public sealed class AvaloniaClipboardService : IClipboardService
{
    public static AvaloniaClipboardService Shared { get; } = new();

    /// <summary>当前窗口根；由 MainWindow 在 Attach 时设置，关闭时清空。</summary>
    public Func<TopLevel?>? RootProvider { get; set; }

    public async Task SetTextAsync(string text)
    {
        var root = RootProvider?.Invoke();
        if (root is null) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => SetTextAsync(text));
            return;
        }
        if (root.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    /// <summary>
    /// 写剪贴板并报告结果。Windows 的 OpenClipboard 会被其它进程短暂占用
    /// （CLIPBRD_E_CANT_OPEN），按拍重试；窗口未挂载 / 重试耗尽返回 false，
    /// 由调用方给出可见反馈。
    /// </summary>
    public async Task<bool> TrySetTextAsync(string text)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => TrySetTextAsync(text));
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                var root = RootProvider?.Invoke();
                if (root?.Clipboard is not { } clipboard) return false;
                await clipboard.SetTextAsync(text);
                return true;
            }
            catch (Exception)
            {
                // 占用是瞬时状态：留一拍再试，全部失败才向调用方报失败。
            }
            await Task.Delay(120);
        }
        return false;
    }

    public async Task<string?> GetTextAsync()
    {
        var root = RootProvider?.Invoke();
        if (root is null) return null;
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => GetTextAsync());
        return root.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
    }
}
