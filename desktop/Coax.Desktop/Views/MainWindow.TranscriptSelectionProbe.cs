using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
            report.Append($"blocks={blocks.Count} controllerBlocks={_transcriptSelection.BlockCountForProbe}\n");
            static string BrushText(IBrush? brush) =>
                brush is Avalonia.Media.ISolidColorBrush solid ? solid.Color.ToString() : (brush?.ToString() ?? "<null>");
            var res = Application.Current?.Resources;
            report.Append(
                $"res accent={BrushText(res?["CoaxAccent"] as IBrush)} accent30={BrushText(res?["CoaxAccent30"] as IBrush)} " +
                $"accent45={BrushText(res?["CoaxAccent45"] as IBrush)} selectionBg={BrushText(res?["CoaxSelectionBg"] as IBrush)} " +
                $"highlight={BrushText(res?["CoaxHighlight"] as IBrush)} agentBg={BrushText(res?["CoaxAgentBg"] as IBrush)} " +
                $"textSelection={BrushText(res?["CoaxTextSelection"] as IBrush)} " +
                $"blockSelBrush={BrushText(blocks[0].SelectionBrush)}\n");
            foreach (var b in blocks.Take(12))
            {
                var cls = b.Classes.Count == 0 ? "<none>" : string.Join('.', b.Classes);
                var fg = b.Foreground is Avalonia.Media.ISolidColorBrush brush ? brush.Color.ToString() : "<null>";
                var text = (b.Text ?? (b.Inlines is { Count: > 0 } inl ? inl.Text : null) ?? "")
                    .Replace("\r", "").Replace("\n", "\\n");
                if (text.Length > 40) text = text[..40] + "…";
                report.Append($"  {cls}\t{fg}\t{text}\n");
            }

            if (blocks.Count < 3) return false;
            // 起点在第一块左 10%，终点在第三块 60%：跨段 + 中间块整块选中。
            Point PointOf(SelectableTextBlock block, double fx, double fy)
            {
                var origin = block.TranslatePoint(new Point(0, 0), _scroll) ?? new Point();
                return new Point(origin.X + block.Bounds.Width * fx, origin.Y + block.Bounds.Height * fy);
            }

            var from = PointOf(blocks[0], 0.1, 0.5);
            var to = PointOf(blocks[2], 0.6, 0.5);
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
        await Dispatcher.UIThread.InvokeAsync(Flush);
        await ShotAsync(dir, "60-selection");
    }
}
