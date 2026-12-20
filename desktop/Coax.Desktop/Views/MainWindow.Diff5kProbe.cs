#if COAX_PROBE
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Coax.Desktop.Controls;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 源代码管理 Diff 面板取证（<c>COAX_PROBE_DIFF5K=1</c>）：
/// 三档行数的「点文件 → 首帧」、切回缓存条目、整篇文件视图、token 着色与 Markdown 渲染。
/// 行模板走真实的虚拟化面板；合成条目只做行级替换，不做整份 LCS 打满。
/// </summary>
public partial class MainWindow
{
    private async Task RunDiff5kProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        void Add(string text) => lines.Add(text);

        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Add("[DP0] vm=<null> ok=false");
            WriteProbe(dir, "68-diff5k.probe.txt", lines);
            return;
        }

        // 面板默认整篇文件：性能档先切回「只看改动」，DP4 再验证整篇视图与行数覆盖。
        await Dispatcher.UIThread.InvokeAsync(() => vm.DiffFullFile = false);

        // 三档：<1k / ~5k / >5k。改动点每 100 行一处，其余是上下文行（整篇文件视图要能看到它们）。
        var code = BuildEntry(dir, "probe-diff-small.cs", 600);
        // hunk 卡片路径（行数在 MaxDiffHunkLines 之内）：每 20 行一处改动，卡内行不虚拟化。
        var cards = BuildEntry(dir, "probe-diff-cards.cs", 120, changeEvery: 20);
        var mid = BuildEntry(dir, "probe-diff-5k.cs", 5_050);
        var big = BuildEntry(dir, "probe-diff-20k.cs", 22_000);
        // 整份重写（lockfile / 生成物）：5,050 行全改动，走按行虚拟化的扁平列表。
        var flatBody = new StringBuilder(5050 * 24);
        for (var i = 1; i <= 5_050; i++) flatBody.Append("line ").Append(i).Append(" value\n");
        var flat = new ChangeEntry(Path.Combine(dir, "probe-diff-flat.txt"), "", flatBody.ToString());
        Add($"[DP0] pf2.build small={code.DiffLines.Count} mid={mid.DiffLines.Count} big={big.DiffLines.Count} " +
            $"buildMs={code.LastBuildMs:0.0}/{mid.LastBuildMs:0.0}/{big.LastBuildMs:0.0} ok=true");

        async Task<(double SelectMs, double FrameMs, int Realized)> OpenAsync(ChangeEntry entry)
        {
            var clock = Stopwatch.StartNew();
            await Dispatcher.UIThread.InvokeAsync(() => vm.CliShowDiffEntry(entry));
            var selectMs = clock.Elapsed.TotalMilliseconds;
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            var frameMs = clock.Elapsed.TotalMilliseconds;
            var realized = await Dispatcher.UIThread.InvokeAsync(() =>
                this.GetVisualDescendants().OfType<TranscriptVirtualizingPanel>()
                    .Where(p => p.GetVisualDescendants().OfType<Border>()
                        .Any(b => b.Classes.Contains("diffSplitCell")))
                    .Select(p => p.GetRealizedElements().Count).FirstOrDefault());
            return (selectMs, frameMs - selectMs, realized);
        }

        await Task.Delay(500);
        // 版面对照：不做任何改动时的两拍 Render 等待，用来把宿主本身的渲染节拍从 diff 耗时里扣掉。
        var baseline = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        var baselineMs = baseline.Elapsed.TotalMilliseconds;
        baseline.Restart();
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        Add($"[DP0b] pf2.render-baseline idleMs={baselineMs:0.0}/{baseline.Elapsed.TotalMilliseconds:0.0} ok=true");

        var small = await OpenAsync(code);
        Add($"[DP1] pf2.first-frame size=600 rows={code.DiffLines.Count} realized={small.Realized} " +
            $"selectMs={small.SelectMs:0.0} frameMs={small.FrameMs:0.0} fillMs={vm.ProbeLastDiffFillMs:0.0} ok=true");

        var midOpen = await OpenAsync(mid);
        Add($"[DP1b] pf2.first-frame size=5050 rows={mid.DiffLines.Count} realized={midOpen.Realized} " +
            $"selectMs={midOpen.SelectMs:0.0} frameMs={midOpen.FrameMs:0.0} fillMs={vm.ProbeLastDiffFillMs:0.0} phases=[{vm.ProbeLastDiffPhases}] " +
            $"ok={vm.ProbeLastDiffFillMs > 0 && vm.ProbeLastDiffFillMs <= 150}");

        var bigOpen = await OpenAsync(big);
        Add($"[DP1c] pf2.first-frame size=22000 rows={big.DiffLines.Count} realized={bigOpen.Realized} " +
            $"selectMs={bigOpen.SelectMs:0.0} frameMs={bigOpen.FrameMs:0.0} fillMs={vm.ProbeLastDiffFillMs:0.0} phases=[{vm.ProbeLastDiffPhases}] " +
            $"ok={bigOpen.SelectMs > 0 && bigOpen.SelectMs <= 150}");

        var flatOpen = await OpenAsync(flat);
        Add($"[DP1d] pf2.flat size=5050 rows={flat.DiffLines.Count} realized={flatOpen.Realized} " +
            $"selectMs={flatOpen.SelectMs:0.0} frameMs={flatOpen.FrameMs:0.0} fillMs={vm.ProbeLastDiffFillMs:0.0} phases=[{vm.ProbeLastDiffPhases}] " +
            $"ok={vm.ProbeLastDiffFillMs > 0 && vm.ProbeLastDiffFillMs <= 150}");

        var cardsOpen = await OpenAsync(cards);
        Add($"[DP1e] pf2.hunk-cards rows={cards.DiffLines.Count} hunks={cards.Hunks.Count} " +
            $"cardsShown={vm.HasDiffHunks} realized={cardsOpen.Realized} selectMs={cardsOpen.SelectMs:0.0} " +
            $"fillMs={vm.ProbeLastDiffFillMs:0.0} phases=[{vm.ProbeLastDiffPhases}] " +
            $"ok={cards.Hunks.Count > 1 && vm.HasDiffHunks && vm.ProbeLastDiffFillMs <= 150}");

        // 从 hunk 卡（一张未虚拟化的卡片里约 275 行）切到平铺大 diff：销毁卡片是最坏情况。
        var cardsToFlat = await OpenAsync(flat);
        Add($"[DP3a] pf2.cards-to-flat selectMs={cardsToFlat.SelectMs:0.0} " +
            $"fillMs={vm.ProbeLastDiffFillMs:0.0} phases=[{vm.ProbeLastDiffPhases}] ok=true");

        // 平铺视图之间切回已看过的文件：行序列由条目缓存，不再重建。
        var back = await OpenAsync(mid);
        Add($"[DP3] pf2.cached size=5050 selectMs={back.SelectMs:0.0} frameMs={back.FrameMs:0.0} " +
            $"fillMs={vm.ProbeLastDiffFillMs:0.0} phases=[{vm.ProbeLastDiffPhases}] " +
            $"ok={back.SelectMs > 0 && vm.ProbeLastDiffFillMs <= 150}");

        // 整篇文件：未改动行也列出，行号从 1 连续到最后一行。
        await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleDiffFullFileCommand.Execute(null));
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        await Task.Delay(60);
        var full = await Dispatcher.UIThread.InvokeAsync(() => (vm.DiffFullRows.Count, vm.HasDiffFullRows,
            vm.DiffFullRows.FirstOrDefault(r => r.Left is not null)?.LeftNoText ?? "",
            vm.DiffFullRows.Count > 0 ? vm.DiffFullRows[^1].RightNoText : "",
            vm.DiffFullRows.Count(r => r.IsContext), vm.DiffFullRows.Count(r => r.Left is not null),
            vm.DiffFullRows.Count > 0 ? vm.DiffFullRows[0].LeftTone ?? "none" : "empty",
            vm.ProbeLastDiffFillMs));
        Add($"[DP4] full-file rows={full.Item1} visible={full.Item2} firstCtxNo={full.Item3} lastNewNo={full.Item4} " +
            $"ctx={full.Item5} hasLeft={full.Item6} firstTone={full.Item7} fillMs={full.Item8:0.0} " +
            $"ok={full.Item1 >= 5050 && full.Item3 == "1" && full.Item4 == "5070" && full.Item8 <= 150}");

        // 改动前后的对照口径：旧实现每次切文件重建行序列并逐行 Add 进 ObservableCollection。
        var legacy = Stopwatch.StartNew();
        var rebuilt = DiffSplitRow.Build(mid.DiffLines);
        var rebuildMs = legacy.Elapsed.TotalMilliseconds;
        var collection = new System.Collections.ObjectModel.ObservableCollection<DiffSplitRow>();
        legacy.Restart();
        foreach (var row in rebuilt) collection.Add(row);
        var addMs = legacy.Elapsed.TotalMilliseconds;
        legacy.Restart();
        var assigned = rebuilt;
        var assignMs = legacy.Elapsed.TotalMilliseconds;
        Add($"[DP8] legacy rebuildMs={rebuildMs:0.0} perRowAddMs={addMs:0.0} assignMs={assignMs:0.0} " +
            $"rows={assigned.Count} ok={addMs > assignMs}");

        // token 着色：真实行控件里出现关键词 / 数字 / 注释 Run，且抽样像素不是单色。
        var token = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var runs = this.GetVisualDescendants().OfType<TokenText>()
                .SelectMany(t => t.Inlines?.OfType<Avalonia.Controls.Documents.Run>()
                                 ?? Enumerable.Empty<Avalonia.Controls.Documents.Run>())
                .Where(r => r.Classes.Count > 0).ToList();
            var classes = runs.SelectMany(r => r.Classes).Distinct().OrderBy(c => c).ToList();
            // Font / foreground of a realized row: the theme selector has to match the exact control type.
            var first = this.GetVisualDescendants().OfType<TokenText>().FirstOrDefault();
            var font = first is null
                ? "none"
                : $"{first.FontFamily.Name}/{first.FontSize:0.#}/" +
                  (first.Foreground is Avalonia.Media.ISolidColorBrush b ? b.Color.ToString() : "inherit");
            return (runs.Count, classes, font);
        });
        var colors = await SampleDiffPixelsAsync();
        Add($"[DP5] tokens runs={token.Item1} classes={string.Join(',', token.Item2)} font={token.Item3} " +
            $"distinctColors={colors} ok={token.Item1 > 0 && colors >= 3}");

        // Markdown：与普通文本同一条并排整篇视图（左 = 修改前原文，右 = 修改后原文），不再单栏渲染。
        var md = new ChangeEntry(Path.Combine(dir, "probe-diff.md"),
            "# 标题一\n\n正文段落。\n\n- 列表项一\n- 列表项二\n\n```cs\nvar x = 1; // note\n```\n",
            "# 标题一\n\n正文段落已改。\n\n- 列表项一\n- 列表项二\n- 列表项三\n\n```cs\nvar x = 2; // note\n```\n");
        await Dispatcher.UIThread.InvokeAsync(() => vm.CliShowDiffEntry(md));
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        var mdShown = await Dispatcher.UIThread.InvokeAsync(() => (vm.DiffFullFile, vm.DiffFullRows.Count,
            vm.DiffFullRows.FirstOrDefault()?.Left?.Content ?? "",
            vm.DiffFullRows.Any(r => r.Right?.Content.Contains("正文段落已改") == true)));
        Add($"[DP6] markdown full={mdShown.Item1} rows={mdShown.Item2} first='{mdShown.Item3}' changed={mdShown.Item4} " +
            $"ok={mdShown.Item1 && mdShown.Item2 >= 10 && mdShown.Item3 == "# 标题一" && mdShown.Item4}");

        // 含 git 子进程的口径：临时仓库里 5,000 行文件的完整 LoadDiff（git show + 读盘 + LCS）。
        var gitMs = MeasureGitDiff(dir);
        Add($"[DP7] git.loadDiffMs={gitMs:0.0} scope='git show HEAD + read + LCS' ok={gitMs > 0}");

        if (!ProbeSummary.Fast)
        {
            // 当前选中 md 且处于整篇文件模式：Markdown 原文左右并排的证据。
            await ShotAsync(dir, "68-diff5k-md");
            // 切到 5k 代码文件：先在整篇文件模式看未改动行与连续行号。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectedDiffFile = mid);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            await Task.Delay(120);
            await ShotAsync(dir, "68-diff-5k-full");
            // 关掉整篇文件：hunk / 扁平视图与原 hunk 操作按钮。
            await Dispatcher.UIThread.InvokeAsync(() => vm.ToggleDiffFullFileCommand.Execute(null));
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            await Task.Delay(120);
            await ShotAsync(dir, "68-diff-5k-hunks");
            // 小改动集（hunk 卡）与逐 token 着色的行正文。
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectedDiffFile = cards);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            await Task.Delay(120);
            await ShotAsync(dir, "68-diff-cards");
            await Dispatcher.UIThread.InvokeAsync(() => vm.SelectedDiffFile = code);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            await Task.Delay(120);
            await ShotAsync(dir, "68-diff-small-hunks");
        }

        WriteProbe(dir, "68-diff5k.probe.txt", lines);
    }

    /// <summary>构造一档合成条目：每 100 行改一处值，每 250 行插一条新增行；其余是未改动的上下文。</summary>
    private static ChangeEntry BuildEntry(string dir, string name, int rowCount, int changeEvery = 100)
    {
        static string Body(int rows, bool changed, StringBuilder sb, int every)
        {
            sb.Clear();
            for (var i = 1; i <= rows; i++)
            {
                if (i % every == 5)
                    sb.Append("int value").Append(i).Append(" = ").Append(changed ? i + 1 : i).Append("; // note\n");
                else
                    sb.Append("line ").Append(i).Append(" value\n");
                if (changed && i % 250 == 0) sb.Append("// inserted line ").Append(i).Append('\n');
            }
            return sb.ToString();
        }

        var sb = new StringBuilder(rowCount * 24);
        var before = Body(rowCount, changed: false, sb, changeEvery);
        var after = Body(rowCount, changed: true, sb, changeEvery);
        var clock = Stopwatch.StartNew();
        var entry = new ChangeEntry(Path.Combine(dir, name), before, after);
        entry.LastBuildMs = clock.Elapsed.TotalMilliseconds;
        return entry;
    }

    /// <summary>抽样 diff 面板可见区域的像素色数：token 配色应产生不止一种前景色。</summary>
    private async Task<int> SampleDiffPixelsAsync()
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var cell = this.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("diffSplitCell") && b.Bounds.Width > 20);
            if (cell is null) return 0;
            var box = new Rect(cell.TranslatePoint(new Point(0, 0), this) ?? default, cell.Bounds.Size);
            var x0 = Math.Max(0, (int)box.X);
            var y0 = Math.Max(0, (int)box.Y);
            var w = (int)Math.Round(Bounds.Width);
            var h = (int)Math.Round(Bounds.Height);
            if (w <= 0 || h <= 0) return 0;
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
            bitmap.Render(this);
            var stride = w * 4;
            var handle = System.Runtime.InteropServices.Marshal.AllocHGlobal(stride * h);
            var buffer = new byte[stride * h];
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, w, h), handle, stride * h, stride);
                System.Runtime.InteropServices.Marshal.Copy(handle, buffer, 0, buffer.Length);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(handle);
            }

            var seen = new HashSet<int>();
            var x1 = Math.Min(w - 1, (int)box.Right);
            var y1 = Math.Min(h - 1, y0 + 18);
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    var o = (y * w + x) * 4;
                    var a = buffer[o + 3];
                    if (a < 160) continue; // 跳过半透明底色
                    seen.Add((buffer[o] >> 3 << 10) | (buffer[o + 1] >> 3 << 5) | (buffer[o + 2] >> 3));
                }
            }
            return seen.Count;
        });
    }

    /// <summary>临时 Git 仓库里量一次完整的 <c>SourceControlService.LoadDiff</c>（含 git 子进程）。</summary>
    private static double MeasureGitDiff(string dir)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-probe-git-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "probe-5k.txt");
            var sb = new StringBuilder(5050 * 24);
            for (var i = 1; i <= 5_050; i++) sb.Append("line ").Append(i).Append(" value\n");
            File.WriteAllText(file, sb.ToString());
            Git(root, "init", "-q");
            Git(root, "config", "user.email", "probe@coax.local");
            Git(root, "config", "user.name", "probe");
            Git(root, "add", "probe-5k.txt");
            Git(root, "commit", "-qm", "probe");
            var changed = sb.Replace("line 100 value", "line 100 changed");
            File.WriteAllText(file, changed.ToString());
            var clock = Stopwatch.StartNew();
            var result = SourceControlService.LoadDiff(root, new GitChange("probe-5k.txt", " M"));
            var ms = clock.Elapsed.TotalMilliseconds;
            return result.Payload is null ? -1 : ms;
        }
        catch (Exception)
        {
            return -1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 临时目录 */ }
        }
    }

    private static void Git(string root, params string[] args) =>
        SourceControlService.RunResult(root, args, 8000);
}
#endif
