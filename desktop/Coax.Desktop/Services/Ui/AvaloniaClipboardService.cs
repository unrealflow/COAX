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

    public async Task<string?> GetTextAsync()
    {
        var root = RootProvider?.Invoke();
        if (root is null) return null;
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => GetTextAsync());
        return root.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
    }
}
