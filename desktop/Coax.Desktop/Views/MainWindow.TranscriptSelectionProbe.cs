#if COAX_PROBE
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 会话流选区取证（<c>COAX_PROBE_TRANSCRIPT_SELECTION=1</c>）：在真实窗口里把段落 / 行内代码
/// 与下一段之间的两块圈成一次跨块选区，落盘块数、选中文本与每个参与块的类名 / 色值，
/// 再截一张整窗图。拖拽手势本身需要真实指针设备，这里的坐标走的是与拖拽同一套命中与换算代码。
/// </summary>
public partial class MainWindow
{
    private async Task RunTranscriptSelectionProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);

        // --autorun 的回合是流式的：等到至少一条助手正文实体出来再选。
        for (var i = 0; i < 80; i++)
        {
            var ready = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.DisplayRows.OfType<AssistantRow>().Any() == true);
            if (ready) break;
            await Task.Delay(200);
        }
        // 留一点时间给 MarkdownBlock 的增量解析与虚拟化容器落位。
        await Task.Delay(600);

        var report = new StringBuilder();
        var selected = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_scroll is null || _transcriptSelection is null)
            {
                report.Append("selection=<null>\n");
                return false;
            }

            var blocks = _scroll.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0)
                .ToList();
            var views = _scroll.GetVisualDescendants()
                .OfType<MarkdownView>()
                .Where(v => v.IsEffectivelyVisible && v.Bounds.Width > 0 && v.Bounds.Height > 0)
                .ToList();
            report.Append($"blocks={blocks.Count} markdownViews={views.Count} controllerBlocks={_transcriptSelection.BlockCountForProbe}\n");
            static string BrushText(IBrush? brush) =>
                brush is Avalonia.Media.ISolidColorBrush solid ? solid.Color.ToString() : (brush?.ToString() ?? "<null>");
            var res = Application.Current?.Resources;
            report.Append(
                $"res accent={BrushText(res?["CoaxAccent"] as IBrush)} accent30={BrushText(res?["CoaxAccent30"] as IBrush)} " +
                $"accent45={BrushText(res?["CoaxAccent45"] as IBrush)} selectionBg={BrushText(res?["CoaxSelectionBg"] as IBrush)} " +
                $"highlight={BrushText(res?["CoaxHighlight"] as IBrush)} agentBg={BrushText(res?["CoaxAgentBg"] as IBrush)} " +
                $"textSelection={BrushText(res?["CoaxTextSelection"] as IBrush)} " +
                $"blockSelBrush={BrushText(blocks.Count > 0 ? blocks[0].SelectionBrush : null)}\n");
            foreach (var b in blocks.Take(12))
            {
                var cls = b.Classes.Count == 0 ? "<none>" : string.Join('.', b.Classes);
                var fg = b.Foreground is Avalonia.Media.ISolidColorBrush brush ? brush.Color.ToString() : "<null>";
                var text = (b.Text ?? (b.Inlines is { Count: > 0 } inl ? inl.Text : null) ?? "")
                    .Replace("\r", "").Replace("\n", "\\n");
                if (text.Length > 40) text = text[..40] + "…";
                report.Append($"  {cls}\t{fg}\t{text}\n");
            }

            // MarkdownView 内部块优先（跨段 + 中间块整块）；没有足够块时退回 SelectableTextBlock。
            var view = views.FirstOrDefault(v => v.BlockCount >= 3);
            Point from;
            Point to;
            if (view is not null)
            {
                static Point PointOf(Rect rect, double fx, double fy) =>
                    new(rect.X + rect.Width * fx, rect.Y + rect.Height * fy);
                from = PointOf(view.GetBlockRect(0)!.Value, 0.1, 0.5);
                to = PointOf(view.GetBlockRect(2)!.Value, 0.6, 0.5);
            }
            else
            {
                if (blocks.Count < 3) return false;
                Point PointOf(SelectableTextBlock block, double fx, double fy)
                {
                    var origin = block.TranslatePoint(new Point(0, 0), _scroll) ?? new Point();
                    return new Point(origin.X + block.Bounds.Width * fx, origin.Y + block.Bounds.Height * fy);
                }
                from = PointOf(blocks[0], 0.1, 0.5);
                to = PointOf(blocks[2], 0.6, 0.5);
            }
            report.Append($"from={from.X:0.#},{from.Y:0.#} to={to.X:0.#},{to.Y:0.#}\n");
            return _transcriptSelection.SelectForProbe(from, to);
        });

        var selectedText = await Dispatcher.UIThread.InvokeAsync(() => _transcriptSelection?.SelectedText ?? "");
        report.Append($"applied={selected} selectedChars={selectedText.Length}\n");
        var oneLine = selectedText.Replace("\r", "").Replace("\n", "\\n");
        if (oneLine.Length > 300) oneLine = oneLine[..300] + "…";
        report.Append("selectedText=" + oneLine + "\n");

        // 先把块数与色值落盘：剪贴板在隐藏桌面上可能拿不到（CLIPBRD_E_CANT_OPEN），
        // 不能让那一步失败吞掉前面的取证结果。
        void Flush() => File.WriteAllText(Path.Combine(dir, "60-selection.probe.txt"), report.ToString());
        await Dispatcher.UIThread.InvokeAsync(Flush);

        // Clipboard round-trip: proves the Ctrl+C path actually reaches the system clipboard.
        var copied = false;
        try
        {
            copied = _transcriptSelection is not null &&
                await Dispatcher.UIThread.InvokeAsync<bool>(async () => await _transcriptSelection.CopyAsync());
        }
        catch (Exception ex) { report.Append($"copyError={ex.GetType().Name}:{ex.Message}\n"); }
        string clip;
        try
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            clip = cb is null ? "<no-clipboard>" : (await cb.TryGetTextAsync() ?? "<empty>");
        }
        catch (Exception ex) { clip = "<error:" + ex.GetType().Name + ">"; }
        var clipLine = clip.Replace("\r", "").Replace("\n", "\\n");
        if (clipLine.Length > 120) clipLine = clipLine[..120] + "…";
        report.Append($"copied={copied} clipChars={clip.Length} clip={clipLine}\n");

        var textPress = await ProbeTextSelectionPressAsync();
        report.Append(textPress.Diag);

        await Dispatcher.UIThread.InvokeAsync(Flush);

        var scrollbar = await ProbeScrollbarPressAsync();
        report.Append(scrollbar.Diag);
        await Dispatcher.UIThread.InvokeAsync(Flush);

        await ShotAsync(dir, "60-selection");
    }

    /// <summary>10 ms 步进轮询 UI 事实，上限 300 ms；不做固定 60 ms 等待。</summary>
    private async Task<bool> WaitForUiAsync(Func<bool> condition, int timeoutMs = 300, int stepMs = 10)
    {
        var started = Environment.TickCount64;
        do
        {
            if (await Dispatcher.UIThread.InvokeAsync(condition)) return true;
            await Task.Delay(stepMs);
        } while (Environment.TickCount64 - started < timeoutMs);

        return await Dispatcher.UIThread.InvokeAsync(condition);
    }

    /// <summary>
    /// 文本按下探针（回归护栏）：按下落在普通段落上时选区控制器仍要接管并捕获宿主，
    /// 拖选要能产出非空文本。防止滚动条豁免把真实的拖选入口一起关掉。
    /// </summary>
    private async Task<(bool Ok, string Diag)> ProbeTextSelectionPressAsync()
    {
        if (_scroll is null || _transcriptSelection is null)
            return (false, "textselection.press ok=False reason=no-host\n");

        var setup = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // Markdown 正文已由 MarkdownView 自绘：优先找旧的可选中文本块，找不到就落在自绘目标上。
            var block = (Control?)_scroll.GetVisualDescendants().OfType<SelectableTextBlock>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0);
            block ??= _scroll.GetVisualDescendants().OfType<MarkdownView>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Bounds.Width > 0 && b.Bounds.Height > 0);
            if (block is null)
                return (Block: (Control?)null, From: default(Point), To: default(Point),
                    Reason: "no-block");
            if (block.TranslatePoint(default, this) is not { } origin)
                return (Block: block, From: default(Point), To: default(Point), Reason: "no-origin");
            // 自绘 MarkdownView 按控件宽度取 25% / 75% 时，短行（如用户消息「列出当前目录文件」）两端点
            // 都会钳到行尾，命中同一字符得到空选区；按下 / 移动改落在块文本的实际矩形内。
            if (block is MarkdownView view && view.GetBlockRect(0) is { Width: > 0, Height: > 0 } rect &&
                _scroll.TranslatePoint(new Point(rect.X + rect.Width * 0.1, rect.Y + rect.Height * 0.5), this) is { } fromPoint &&
                _scroll.TranslatePoint(new Point(rect.X + rect.Width * 0.75, rect.Y + rect.Height * 0.5), this) is { } toPoint)
                return (Block: block, From: fromPoint, To: toPoint, Reason: "ok");
            var from = new Point(origin.X + block.Bounds.Width * 0.25, origin.Y + block.Bounds.Height * 0.5);
            var to = new Point(origin.X + block.Bounds.Width * 0.75, origin.Y + block.Bounds.Height * 0.5);
            return (Block: block, From: from, To: to, Reason: "ok");
        });
        if (setup.Block is null)
            return (false, $"textselection.press ok=False reason={setup.Reason}\n");

        var block = setup.Block;
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var ts = (ulong)Environment.TickCount64;
        await Dispatcher.UIThread.InvokeAsync(() =>
            block.RaiseEvent(new PointerPressedEventArgs(block, pointer, this, setup.From, ts,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None)));
        await WaitForUiAsync(() => pointer.Captured is not null);
        var pressed = await Dispatcher.UIThread.InvokeAsync(() => (
            Captured: pointer.Captured, Selecting: TranscriptSelection.PointerSelecting,
            Dragging: _transcriptSelection.DraggingForProbe));
        await Dispatcher.UIThread.InvokeAsync(() =>
            block.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, block, pointer, this, setup.To, ts + 16,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                KeyModifiers.None)));
        await WaitForUiAsync(() => _transcriptSelection.SelectedText.Length > 0);
        // PointerSelecting 的语义是「指针拖拽已接管」（移动超过 4px 才置位）；
        // 按下瞬间恒为 false，采样必须放在移动之后。
        var selectingAfterMove = await Dispatcher.UIThread.InvokeAsync(() => TranscriptSelection.PointerSelecting);
        var selected = await Dispatcher.UIThread.InvokeAsync(() => _transcriptSelection.SelectedText.Length);
        await Dispatcher.UIThread.InvokeAsync(() =>
            block.RaiseEvent(new PointerReleasedEventArgs(block, pointer, this, setup.To, ts + 32,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left)));
        await Dispatcher.UIThread.InvokeAsync(() => _transcriptSelection.Clear());

        var capturedHost = pressed.Captured is not null && ReferenceEquals(pressed.Captured, _scroll);
        var ok = capturedHost && pressed.Dragging && selectingAfterMove && selected > 0;
        var diag =
            $"textselection.press capturedHost={capturedHost} selecting={selectingAfterMove} " +
            $"dragging={pressed.Dragging} selectedChars={selected}\n" +
            $"textselection.press ok={ok}\n";
        return (ok, diag);
    }

    /// <summary>
    /// 滚动条按下探针：在宿主自己的纵向滚动条 Thumb 上合成按下 + 拖动，验证选区控制器
    /// 不抢指针捕获，且 Track → ScrollBar.Value → ScrollViewer.Offset 的生产链路仍能带动偏移。
    /// </summary>
    private async Task<(bool Ok, string Diag)> ProbeScrollbarPressAsync()
    {
        if (_scroll is null || _transcriptSelection is null)
            return (false, "scrollbar.drag ok=False reason=no-host\n");

        bool OwnedByHost(Visual visual)
        {
            foreach (var ancestor in visual.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, _scroll)) return true;
                if (ancestor is ScrollViewer) return false;
            }
            return false;
        }

        var bar = await Dispatcher.UIThread.InvokeAsync(() =>
            _scroll.GetVisualDescendants().OfType<ScrollBar>()
                .FirstOrDefault(b => b.Orientation == Orientation.Vertical &&
                                     b.Name == "PART_VerticalScrollBar" && OwnedByHost(b)));
        if (bar is null) return (false, "scrollbar.drag ok=False reason=no-bar\n");

        var wasAutoHide = bar.AllowAutoHide;
        var originalHeight = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Height);
        var originalOffset = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset);
        var autoScrollWasEnabled = await Dispatcher.UIThread.InvokeAsync(() => TranscriptAutoScroll.GetEnabled(_scroll));

        async Task<double> WaitOffsetAsync()
        {
            var last = double.NaN;
            var started = Environment.TickCount64;
            while (Environment.TickCount64 - started < 300)
            {
                var now = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y);
                if (!double.IsNaN(last) && Math.Abs(now - last) < 0.5) return now;
                last = now;
                await Task.Delay(10);
            }
            return last;
        }

        try
        {
            // 探针场景的会话可能短于视口：临时压低宿主高度，逼出真实滚动范围与 Thumb。
            // 点击命中 / 指针捕获与视口高度无关，这段只负责让 Thumb 存在且可拖出偏移。
            // 跟随态会持续把 Offset 拉回底部，测试期间关掉它，否则拖动的读数被写回盖住。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TranscriptAutoScroll.SetEnabled(_scroll, false);
                bar.AllowAutoHide = false;
                bar.ApplyTemplate();
                _scroll.Height = Math.Min(_scroll.Bounds.Height, 72);
            });
            await WaitOffsetAsync();
            // 落到中段再拖：底/顶边界会把偏移夹住，读数就分不清是拖动还是布局落位。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
                _scroll.Offset = new Vector(0, max * 0.5);
            });
            await Task.Delay(120);
            await WaitOffsetAsync();

            var setup = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _scroll.UpdateLayout();
                bar.UpdateLayout();
                var track = bar.GetVisualDescendants().OfType<Track>().FirstOrDefault();
                var thumb = track?.Thumb ?? bar.GetVisualDescendants().OfType<Thumb>().FirstOrDefault();
                if (thumb is null)
                    return (Thumb: (Thumb?)null, Point: default(Point), Travel: 0.0, Reason: "no-thumb");
                var origin = thumb.TranslatePoint(default, this);
                if (origin is null)
                    return (Thumb: thumb, Point: default(Point), Travel: 0.0, Reason: "no-origin");
                var span = Math.Max(1, (track?.Bounds.Height ?? bar.Bounds.Height) - thumb.Bounds.Height);
                var range = Math.Max(0, bar.Maximum - bar.Minimum);
                var density = span <= 1 || range <= 0 ? 1 : range / span;
                var travel = Math.Clamp(240 / Math.Max(0.01, density), 8, 96);
                var point = new Point(origin.Value.X + Math.Max(2, thumb.Bounds.Width / 2),
                    origin.Value.Y + Math.Max(2, thumb.Bounds.Height / 2));
                return (Thumb: thumb, Point: point, Travel: travel,
                    Reason: $"barMax={bar.Maximum:0.#} range={range:0.#} thumbH={thumb.Bounds.Height:0.#} " +
                            $"thumbVisible={thumb.IsEffectivelyVisible} density={density:0.##} travel={travel:0.#}");
            });
            if (setup.Thumb is null)
                return (false, $"scrollbar.drag ok=False reason={setup.Reason}\n");

            var thumb = setup.Thumb;
            var dragEvents = 0;
            await Dispatcher.UIThread.InvokeAsync(() => thumb.DragDelta += (_, _) => dragEvents++);
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
            var ts = (ulong)Environment.TickCount64;
            var start = await Dispatcher.UIThread.InvokeAsync(() => _scroll.Offset.Y);
            await Dispatcher.UIThread.InvokeAsync(() =>
                thumb.RaiseEvent(new PointerPressedEventArgs(thumb, pointer, this, setup.Point, ts,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None)));
            await WaitForUiAsync(() => pointer.Captured is not null);

            var pressed = await Dispatcher.UIThread.InvokeAsync(() => (
                Captured: pointer.Captured, Selecting: TranscriptSelection.PointerSelecting,
                Dragging: _transcriptSelection.DraggingForProbe, Offset: _scroll.Offset.Y,
                ThumbPressed: thumb.Classes.Contains(":pressed")));

            const int steps = 6;
            for (var i = 1; i <= steps; i++)
            {
                var at = new Point(setup.Point.X, setup.Point.Y - setup.Travel * i / steps);
                await Dispatcher.UIThread.InvokeAsync(() =>
                    thumb.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, thumb, pointer, this, at,
                        ts + (ulong)i * 16,
                        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                        KeyModifiers.None)));
                await Task.Delay(30);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
                thumb.RaiseEvent(new PointerReleasedEventArgs(thumb, pointer, this,
                    new Point(setup.Point.X, setup.Point.Y - setup.Travel), ts + 200,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left)));
            var end = await WaitOffsetAsync();
            var drags = await Dispatcher.UIThread.InvokeAsync(() => dragEvents);

            var capturedByHost = pressed.Captured is not null && ReferenceEquals(pressed.Captured, _scroll);
            var capturedName = pressed.Captured switch
            {
                Control c => c.GetType().Name + (string.IsNullOrEmpty(c.Name) ? "" : "#" + c.Name),
                null => "<null>",
                var other => other.GetType().Name,
            };
            var moved = Math.Abs(end - start);
            var ok = !capturedByHost && !pressed.Selecting && !pressed.Dragging &&
                     pressed.ThumbPressed && drags > 0 && moved >= 1;
            var diag =
                $"scrollbar.press captured={capturedName} capturedHost={capturedByHost} " +
                $"selecting={pressed.Selecting} dragging={pressed.Dragging} thumbPressed={pressed.ThumbPressed}\n" +
                $"scrollbar.drag offset={start:0.#}→{end:0.#} moved={moved:0.#} dragEvents={drags} {setup.Reason}\n" +
                $"scrollbar.drag ok={ok}\n";
            return (ok, diag);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                bar.AllowAutoHide = wasAutoHide;
                _scroll.Height = originalHeight;
                _scroll.Offset = originalOffset;
                TranscriptAutoScroll.SetEnabled(_scroll, autoScrollWasEnabled);
            });
        }
    }
}
#endif
