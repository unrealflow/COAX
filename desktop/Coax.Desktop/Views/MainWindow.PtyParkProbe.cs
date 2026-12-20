#if COAX_PROBE
using System.Diagnostics;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// A1 独立终端宿主 / 暖附着取证（<c>COAX_PROBE_PTY_PARK=1</c>）：
/// 起一条终端 → 发一条延迟命令 → 关页签（进程保留、输出进日志）→
/// 重新打开同一页签（pid 不变、输出回放）→ 再发命令（实时流仍通）。
/// </summary>
public partial class MainWindow
{
    private async Task RunPtyParkProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        void Add(string text) => lines.Add(text);

        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Add("[PP0] setup ok=False vm=null");
            WriteProbe(dir, "81-pty-park.probe.txt", lines);
            return;
        }

        // 布局恢复出来的页签先清掉，保证本探针只量一条终端的分离 / 接回。
        foreach (var open in vm.Terminals.ToList())
            await Dispatcher.UIThread.InvokeAsync(() => ((IDetailsTabsHost)vm).ForceCloseTerminalTab(open));
        await Task.Delay(200);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            vm.DetailsOpen = true;
            vm.DetailsMaximized = false;
            vm.NewTerminalTabCommand.Execute(null);
        });
        for (var i = 0; i < 50 && vm.Terminals.Count == 0; i++) await Task.Delay(100);

        var row = vm.Terminals.Count > 0 ? vm.Terminals[^1] : null;
        if (row is null)
        {
            Add("[PP0] setup ok=False tabs=0");
            WriteProbe(dir, "81-pty-park.probe.txt", lines);
            return;
        }

        var key = row.Id;
        await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.EnsureStarted());
        var pidBefore = 0;
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(100);
            pidBefore = await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.ChildPid);
            if (pidBefore > 0) break;
        }
        var promptOk = await WaitTerminalTextAsync(row.Terminal, text => text.Length > 0, 15000);
        Add($"[PP0] setup ok={promptOk && pidBefore > 0} tabs={vm.Terminals.Count} key='{key}' pid={pidBefore}");

        // 先留一条已经出现过的标记，再发一条延迟命令：延迟命令的输出只可能落在「分离期间」。
        await Dispatcher.UIThread.InvokeAsync(() => row.Terminal.SendRaw("Write-Output COAX_PARK_ONE\r"));
        var oneOk = await WaitTerminalTextAsync(row.Terminal, text => text.Contains("COAX_PARK_ONE"), 15000);

        // 附着状态下延迟输出必须先能到达：这条不通就与分离无关。
        await Dispatcher.UIThread.InvokeAsync(() =>
            row.Terminal.SendRaw("Start-Sleep -Seconds 1; Write-Output COAX_ATTACHED_LATE\r"));
        var attachedLate = await WaitTerminalTextAsync(row.Terminal, text => text.Contains("COAX_ATTACHED_LATE"), 15000);
        Add($"[PP0b] attached-late ok={attachedLate} one={oneOk}");

        await Dispatcher.UIThread.InvokeAsync(() =>
            row.Terminal.SendRaw("Start-Sleep -Seconds 2; Write-Output COAX_PARK_LATE\r"));
        // 控件写端是异步的：先等回显确认命令已落到 shell，再分离。否则「分离前输入还没写完」
        // 会被误判成「分离期间丢输出」。
        _ = await WaitTerminalTextAsync(row.Terminal, text => text.Contains("COAX_PARK_LATE"), 5000);

        // 关页签：parkOnClose 默认开，进程交回会话表。
        await Dispatcher.UIThread.InvokeAsync(() => ((IDetailsTabsHost)vm).ForceCloseTerminalTab(row));
        await Task.Delay(200);
        var parked = TerminalSessionRegistry.Shared.Parked;
        var parkedEntry = parked.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));
        var alive = pidBefore > 0 && IsProcessAlive(pidBefore);
        var parkOk = parkedEntry is not null && alive &&
                     parkedEntry.Pid == pidBefore && vm.Terminals.Count == 0;
        Add($"[PP1] park ok={parkOk} parked={parked.Count} keyMatch={parkedEntry is not null} " +
            $"pid={parkedEntry?.Pid ?? -1} pidBefore={pidBefore} alive={alive} tabs={vm.Terminals.Count}");

        // 分离期间命令结束：日志必须出现这条输出本身（命令回显也含同一串，按两次命中判定）。
        var lateSeen = false;
        for (var i = 0; i < 90 && !lateSeen; i++)
        {
            await Task.Delay(150);
            var journal = TerminalSessionRegistry.Shared.JournalOf(key);
            lateSeen = CountOccurrences(journal, "COAX_PARK_LATE") >= 2;
        }
        var journalChars = TerminalSessionRegistry.Shared.JournalOf(key).Length;
        Add($"[PP2] detached-output ok={lateSeen} journalChars={journalChars} " +
            $"reads={TerminalHost.TotalPumpReads} pushes={PtyOutputFanout.TotalPushes} " +
            $"bytes={PtyOutputFanout.TotalBytes} text={PtyOutputFanout.TotalTextChars} " +
            $"empties={PtyOutputFanout.TotalEmptyDecodes}");

        // 重新打开：同一个 pid（接回而非新起），回放里两条标记都在。
        var journalAtReopen = TerminalSessionRegistry.Shared.JournalOf(key);
        Add("[PP2b] journalTail='" + journalAtReopen.Replace("\r", "").Replace("\n", "|")[^Math.Min(200, journalAtReopen.Length)..] +
            $"' len={journalAtReopen.Length} reads={TerminalHost.TotalPumpReads} pushes={PtyOutputFanout.TotalPushes} " +
            $"bytes={PtyOutputFanout.TotalBytes} fanErr='{PtyOutputFanout.LastError}' pumpErr='{TerminalHost.LastPumpError}' " +
            $"attaches={PtyOutputFanout.TotalAttaches}/{PtyOutputFanout.CurrentReaderId} " +
            $"ctxReads={PtyOutputFanout.TotalConsumerReads} ctxBytes={PtyOutputFanout.TotalConsumerBytes} " +
            $"completes={PtyOutputFanout.TotalConsumerCompletes}");
        await Dispatcher.UIThread.InvokeAsync(() => vm.ReopenClosedTerminalCommand.Execute(null));
        for (var i = 0; i < 80 && vm.Terminals.Count == 0; i++) await Task.Delay(100);
        var reopened = vm.Terminals.FirstOrDefault(t => string.Equals(t.Id, key, StringComparison.Ordinal));
        if (reopened is not null)
            await Dispatcher.UIThread.InvokeAsync(() => reopened.Terminal.EnsureStarted());
        var pidAfter = reopened is null ? -1 : await Dispatcher.UIThread.InvokeAsync(() => reopened.Terminal.ChildPid);
        // 回放不是一拍到位：读端首块（整份日志）由控件读循环解析，等文本真的出现再判定。
        var replaySeen = reopened is not null && await WaitTerminalTextAsync(reopened.Terminal,
            text => text.Contains("COAX_PARK_ONE") && text.Contains("COAX_PARK_LATE"), 15000);
        var replayText = reopened is null
            ? ""
            : await Dispatcher.UIThread.InvokeAsync(() =>
                reopened.Terminal.SnapshotText(true, 4000, 1 << 24).Text);
        var reattachOk = reopened is not null && pidAfter == pidBefore && replaySeen;
        Add($"[PP3] reattach ok={reattachOk} reopened={reopened is not null} pidAfter={pidAfter} " +
            $"pidBefore={pidBefore} replayOne={replayText.Contains("COAX_PARK_ONE")} " +
            $"replayLate={replayText.Contains("COAX_PARK_LATE")} replayChars={replayText.Length} " +
            $"journalChars={TerminalSessionRegistry.Shared.JournalOf(key).Length} " +
            $"attaches={PtyOutputFanout.TotalAttaches}/{PtyOutputFanout.CurrentReaderId} " +
            $"ctxReads={PtyOutputFanout.TotalConsumerReads} ctxBytes={PtyOutputFanout.TotalConsumerBytes} " +
            $"completes={PtyOutputFanout.TotalConsumerCompletes}");
        Add("[PP3s] sample=" + replayText.Replace("\r", "").Replace("\n", "|"));

        // 接回后实时流仍然通：再发一条命令，控件缓冲里能看到。
        var liveOk = false;
        if (reopened is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() => reopened.Terminal.SendRaw("Write-Output COAX_PARK_LIVE\r"));
            liveOk = await WaitTerminalTextAsync(reopened.Terminal,
                text => CountOccurrences(text, "COAX_PARK_LIVE") >= 2, 15000);
        }
        var liveText = reopened is null
            ? ""
            : await Dispatcher.UIThread.InvokeAsync(() =>
                reopened.Terminal.SnapshotText(true, 4000, 1 << 24).Text);
        Add($"[PP4] realtime-after-reattach ok={liveOk} reads={TerminalHost.TotalPumpReads} " +
            $"pushes={PtyOutputFanout.TotalPushes} bytes={PtyOutputFanout.TotalBytes} " +
            $"text={PtyOutputFanout.TotalTextChars} empties={PtyOutputFanout.TotalEmptyDecodes} " +
            $"journalChars={TerminalSessionRegistry.Shared.JournalOf(key).Length} " +
            $"attaches={PtyOutputFanout.TotalAttaches}/{PtyOutputFanout.CurrentReaderId} " +
            $"ctxReads={PtyOutputFanout.TotalConsumerReads} ctxBytes={PtyOutputFanout.TotalConsumerBytes} " +
            $"completes={PtyOutputFanout.TotalConsumerCompletes} liveChars={liveText.Length} " +
            $"liveHits={CountOccurrences(liveText, "COAX_PARK_LIVE")}");
        Add("[PP4s] liveTail='" + liveText.Replace("\r", "").Replace("\n", "|")[^Math.Min(240, liveText.Length)..] + "'");

        if (!ProbeSummary.Fast)
        {
            await ShotAsync(dir, "81-pty-park");
            await DumpTreeAsync(dir, "81-pty-park");
        }

        // 收尾：真正结束进程，避免探针留下的 shell 跟着应用退出。
        TerminalSessionRegistry.Shared.Kill(key);
        WriteProbe(dir, "81-pty-park.probe.txt", lines);
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitTerminalTextAsync(TerminalViewModel terminal, Func<string, bool> predicate,
        int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var text = await Dispatcher.UIThread.InvokeAsync(() =>
                terminal.SnapshotText(true, 4000, 1 << 24).Text);
            if (predicate(text)) return true;
            await Task.Delay(150);
        }
        return false;
    }
}
#endif
