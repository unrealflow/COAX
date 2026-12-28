using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;

namespace Coax.Spike;

/// <summary>
/// agent 终端可见性场景（<c>docs/design/done/2026-11-20-coax-agent-terminal-visibility.md</c>）：
/// 注册表状态机与 100 ms / 4 KB 合批、64 KB 保尾与 UTF-8 边界、用户停止 / 超时、
/// 宿主 <c>run_terminal</c> 的 1 MB 截断、ACP <c>terminal/*</c> 进同一注册表、
/// 快照 / 历史读侧的工作区归属、以及工具开关对白名单的影响。
/// 零额度：只跑本地进程。
/// </summary>
public static class AgentTerminalScenario
{
    public static async Task RunAsync(string cwd, List<string> failures)
    {
        var root = Path.Combine(Path.GetTempPath(), "coax-at-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            RegistryAssertions(failures);
            await HostRunTerminalAssertionsAsync(root, failures);
            await AcpTerminalAssertionsAsync(root, failures);
            await ToolGateAssertionsAsync(failures);
            Osc133Assertions(failures);
            await SnapshotReaderAssertions(root, failures);
            await OscLiveDumpAsync(root);
            await LiveTerminalAssertionsAsync(root, failures);
            await WindowsPowerShellAssertionsAsync(root, failures);
        }
        catch (Exception ex)
        {
            failures.Add($"agent-terminal: 场景异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { /* 取证残留不致命 */ }
        }
    }

    // ─────────────────────── §4.1 / §4.2 注册表 ───────────────────────

    private static void RegistryAssertions(List<string> failures)
    {
        Console.WriteLine("== AgentTerminals（§4.1 / §4.2）==");

        var reg = new AgentTerminals(action => action());
        var handle = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "echo hi",
            Cwd = @"C:\work\demo",
            WorkspaceId = "ws-1",
            WorkspaceName = "demo",
        });
        if (handle is null)
        {
            failures.Add("agent-terminal: Begin 返回 null");
            return;
        }

        var entry = reg.Entries.FirstOrDefault();
        Check(failures, "AT-REG-BEGIN",
            entry is not null && entry.Origin == "run_terminal" && entry.Id.StartsWith("run-", StringComparison.Ordinal)
            && reg.Count == 1 && reg.RunningCount == 1 && entry!.WorkspaceLabel == "demo",
            $"count={reg.Count} running={reg.RunningCount} id='{entry?.Id}' label='{entry?.WorkspaceLabel}'");

        // 小块输出走 100 ms 合批：断言点之前不该落 UI。
        handle.Append("small");
        var beforeFlush = entry!.OutputTail;
        reg.FlushPending();
        Check(failures, "AT-REG-BATCH",
            beforeFlush.Length == 0 && entry.OutputTail == "small" && entry.OutputBytes == 5,
            $"before='{beforeFlush}' after='{entry.OutputTail}' bytes={entry.OutputBytes}");

        // 单块达到 4 KB 阈值立即落 UI。
        handle.Append(new string('x', 5000));
        Check(failures, "AT-REG-BATCH-BIG",
            entry.OutputTail.Length == 5005 && entry.OutputTail.StartsWith("small", StringComparison.Ordinal),
            $"len={entry.OutputTail.Length}");

        handle.Complete(0, AgentTerminalOutcome.Exited);
        Check(failures, "AT-REG-COMPLETE",
            entry.State == AgentTerminalState.Exited && entry.ExitCode == 0 && !entry.IsRunning
            && entry.Glyph == "✓" && entry.StatusText.StartsWith("Exited 0", StringComparison.Ordinal)
            && reg.RunningCount == 0,
            $"state={entry.State} exit={entry.ExitCode} glyph='{entry.Glyph}' text='{entry.StatusText}'");

        // ACP 路径的 id 前缀与来源标签。
        var acp = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "terminal_create",
            Command = "cmd.exe /c dir",
            Cwd = @"C:\work\demo",
            AcpTerminalId = "term-9",
        });
        var acpEntry = reg.Entries.First();
        Check(failures, "AT-REG-ACP-PREFIX",
            acpEntry.Id.StartsWith("acp-", StringComparison.Ordinal) && acpEntry.AcpTerminalId == "term-9"
            && acpEntry.OriginLabel == "ACP" && acp!.Id == acpEntry.Id,
            $"id='{acpEntry.Id}' acp='{acpEntry.AcpTerminalId}' label='{acpEntry.OriginLabel}'");

        // 停止只下发一次；状态在采集端确认退出后才变「已中止」。
        var stops = 0;
        var stoppable = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "ping -t 127.0.0.1",
            Cwd = @"C:\work\demo",
        })!;
        stoppable.SetStop(() => { stops++; return true; });
        var stoppableEntry = reg.Entries.First();
        var firstStop = reg.Stop(stoppableEntry.Id);
        var secondStop = reg.Stop(stoppableEntry.Id);
        Check(failures, "AT-REG-STOP-ONCE",
            firstStop && secondStop && stops == 1 && stoppableEntry.StopRequested
            && stoppableEntry.State == AgentTerminalState.Running && stoppableEntry.Glyph == "◐",
            $"stops={stops} requested={stoppableEntry.StopRequested} state={stoppableEntry.State}");

        stoppable.Complete(-1, AgentTerminalOutcome.Killed);
        Check(failures, "AT-REG-KILLED",
            stoppableEntry.State == AgentTerminalState.Killed && !stoppableEntry.StopRequested
            && stoppableEntry.Glyph == "✕" && stoppableEntry.IsAborted && !stoppableEntry.IsOk,
            $"state={stoppableEntry.State} requested={stoppableEntry.StopRequested}");

        // 失败 / 超时的投影与状态色开关（IsFailed / IsTimedOut → XAML Classes）。
        var failed = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "no-such-binary",
            Cwd = @"C:\work\demo",
        })!;
        var failedEntry = reg.Entries.First();
        failed.Complete(null, AgentTerminalOutcome.Failed);
        var slow = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "sleep",
            Cwd = @"C:\work\demo",
        })!;
        var slowEntry = reg.Entries.First();
        slow.Complete(null, AgentTerminalOutcome.TimedOut);
        Check(failures, "AT-REG-STATES",
            failedEntry.IsFailed && failedEntry.Glyph == "!" && failedEntry.StateLabel == "Failed"
            && slowEntry.IsTimedOut && slowEntry.Glyph == "⏱" && !slowEntry.IsOk && !slowEntry.IsAborted,
            $"failed={failedEntry.State}/{failedEntry.Glyph} timeout={slowEntry.State}/{slowEntry.Glyph}");

        // 停止先到、回调后挂：SetStop 必须立刻补发。
        var lateStops = 0;
        var late = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "late",
            Cwd = @"C:\work\demo",
        })!;
        reg.Stop(late.Id);
        late.SetStop(() => { lateStops++; return true; });
        Check(failures, "AT-REG-STOP-LATE", lateStops == 1, $"stops={lateStops}");
        late.Complete(-1, AgentTerminalOutcome.Killed);

        // 停止先到、回调后挂且补发失败：StopRequested 必须撤回，条目仍可重试。
        var lateFail = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "late-fail",
            Cwd = @"C:\work\demo",
        })!;
        reg.Stop(lateFail.Id);
        var lateFailEntry = reg.Entries.First();
        lateFail.SetStop(() => false);
        Check(failures, "AT-REG-STOP-LATE-FAIL",
            !lateFailEntry.StopRequested && lateFailEntry.IsRunning && lateFailEntry.CanStop,
            $"requested={lateFailEntry.StopRequested} state={lateFailEntry.State}");
        lateFail.Complete(-1, AgentTerminalOutcome.Failed);

        // 杀不动（回调返回 false）：Stop 报失败、撤回「正在停止」、条目仍可控并可重试。
        var stuck = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "stuck",
            Cwd = @"C:\work\demo",
        })!;
        stuck.SetStop(() => false);
        var stuckEntry = reg.Entries.First();
        var stuckStop = reg.Stop(stuckEntry.Id);
        Check(failures, "AT-REG-STOP-FAILED",
            !stuckStop && !stuckEntry.StopRequested && stuckEntry.IsRunning && stuckEntry.Glyph == "●",
            $"stop={stuckStop} requested={stuckEntry.StopRequested} state={stuckEntry.State}");
        var retried = false;
        stuck.SetStop(() => { retried = true; return true; });
        var retryStop = reg.Stop(stuckEntry.Id);
        Check(failures, "AT-REG-STOP-RETRY",
            retried && retryStop && stuckEntry.StopRequested,
            $"retried={retried} stop={retryStop} requested={stuckEntry.StopRequested}");
        stuck.Complete(-1, AgentTerminalOutcome.Killed);

        // 清除只删已完成；迟到输出不复活条目。
        var running = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "still running",
            Cwd = @"C:\work\demo",
        })!;
        reg.ClearCompleted();
        var keptRunning = reg.Entries.Any(e => e.Id == running.Id);
        var clearedKept = reg.Entries.Contains(entry);
        handle.Append("late-after-clear");
        reg.FlushPending();
        Check(failures, "AT-REG-CLEAR",
            keptRunning && !clearedKept && entry.OutputTail.EndsWith("xxxxx", StringComparison.Ordinal),
            $"runningKept={keptRunning} clearedKept={clearedKept} tailLen={entry.OutputTail.Length}");
        running.Complete(0, AgentTerminalOutcome.Exited);

        // 条目上限 200：超出后淘汰最早的已完成条目。
        for (var i = 0; i < AgentTerminals.MaxEntries + 5; i++)
        {
            var h = reg.Begin(new AgentTerminalStartInfo
            {
                Origin = "run_terminal",
                Command = "cap-" + i,
                Cwd = @"C:\work\demo",
            })!;
            h.Complete(0, AgentTerminalOutcome.Exited);
        }
        Check(failures, "AT-REG-ENTRY-CAP",
            reg.Count == AgentTerminals.MaxEntries,
            $"count={reg.Count} max={AgentTerminals.MaxEntries}");
        reg.Dispose();

        // 201 个运行项：裁剪时只能「全部运行中：保留」；其中一个结束后必须立刻收敛回 200。
        var capReg = new AgentTerminals(action => action());
        var capHandles = new List<IAgentTerminalHandle>();
        for (var i = 0; i < AgentTerminals.MaxEntries + 1; i++)
        {
            capHandles.Add(capReg.Begin(new AgentTerminalStartInfo
            {
                Origin = "run_terminal",
                Command = "run-cap-" + i,
                Cwd = @"C:\work\demo",
            })!);
        }
        var beforeComplete = capReg.Count;
        capHandles[^1].Complete(0, AgentTerminalOutcome.Exited);
        Check(failures, "AT-REG-CAP-AFTER-COMPLETE",
            beforeComplete == AgentTerminals.MaxEntries + 1 && capReg.Count == AgentTerminals.MaxEntries,
            $"before={beforeComplete} after={capReg.Count}");
        capReg.Dispose();

        TailAssertions(failures);
        DisplayAssertions(failures);
    }

    /// <summary>64 KB 保尾 + UTF-8 字符边界 + 200 行抽屉 + 全局 2 MB 上限。</summary>
    private static void TailAssertions(List<string> failures)
    {
        var reg = new AgentTerminals(action => action());
        var handle = reg.Begin(new AgentTerminalStartInfo
        {
            Origin = "run_terminal",
            Command = "big",
            Cwd = @"C:\work\demo",
        })!;
        var entry = reg.Entries.First();

        var chunk = new string('中', 100_000);       // 300 000 字节
        handle.Append(chunk);
        reg.FlushPending();
        var tailBytes = Encoding.UTF8.GetByteCount(entry.OutputTail);
        Check(failures, "AT-TAIL-UTF8",
            tailBytes <= AgentTerminals.MaxTailBytes && entry.OutputTruncated
            && entry.OutputTail.Length > 0 && entry.OutputTail.All(c => c == '中')
            && entry.OutputBytes == 300_000,
            $"tailBytes={tailBytes} chars={entry.OutputTail.Length} bytes={entry.OutputBytes}");

        // 抽屉只取最近 200 行。
        var lines = new StringBuilder();
        for (var i = 0; i < 260; i++) lines.Append("line-").Append(i).Append('\n');
        handle.Append(lines.ToString());
        reg.FlushPending();
        var drawerLines = entry.DrawerText.Split('\n');
        Check(failures, "AT-TAIL-DRAWER",
            drawerLines.Length <= 200 && drawerLines[^1].StartsWith("line-259", StringComparison.Ordinal),
            $"lines={drawerLines.Length} last='{drawerLines[^1]}'");
        handle.Complete(0, AgentTerminalOutcome.Exited);
        reg.Dispose();

        // 全局 2 MB：40 条各 60 KB，超出后注册表必须把总 tail 收回来。
        var global = new AgentTerminals(action => action());
        for (var i = 0; i < 40; i++)
        {
            var h = global.Begin(new AgentTerminalStartInfo
            {
                Origin = "run_terminal",
                Command = "tail-" + i,
                Cwd = @"C:\work\demo",
            })!;
            h.Append(new string('y', 60_000));
            global.FlushPending();
        }
        long total = global.Entries.Sum(e => (long)Encoding.UTF8.GetByteCount(e.OutputTail));
        Check(failures, "AT-TAIL-GLOBAL",
            total <= AgentTerminals.MaxTotalTailBytes,
            $"total={total} max={AgentTerminals.MaxTotalTailBytes} entries={global.Count}");
        global.Dispose();
    }

    private static void DisplayAssertions(List<string> failures)
    {
        var entry = new AgentTerminalEntry
        {
            Id = "run-1",
            Origin = "run_terminal",
            Command = "pwsh -NoProfile -Command \"\n  Get-ChildItem\n  | Sort-Object Name\n\"",
            Cwd = @"C:\work\a-very-long-workspace-name",
            StartedAt = DateTimeOffset.Now,
            WorkspaceName = "long-ws",
        };
        var display = entry.CommandDisplay;
        Check(failures, "AT-ENTRY-DISPLAY",
            !display.Contains('\n') && display.Contains("Get-ChildItem") && entry.WorkspaceLabel == "long-ws"
            && entry.Glyph == "●" && entry.StateLabel == "Running" && entry.OutputBytesText == "0 B",
            $"display='{display}' label='{entry.WorkspaceLabel}' glyph='{entry.Glyph}'");

        var longEntry = new AgentTerminalEntry
        {
            Id = "run-2",
            Origin = "run_terminal",
            Command = new string('z', 300),
            Cwd = @"C:\work\x",
            StartedAt = DateTimeOffset.Now,
        };
        Check(failures, "AT-ENTRY-CLIP",
            longEntry.CommandDisplay.Length == 121 && longEntry.CommandDisplay.EndsWith("…", StringComparison.Ordinal)
            && longEntry.WorkspaceLabel == "x",
            $"len={longEntry.CommandDisplay.Length} label='{longEntry.WorkspaceLabel}'");

        // 非零退出码不能画成成功（正例：exit 0 仍是 ✓）。
        var nonZero = new AgentTerminalEntry
        {
            Id = "run-3", Origin = "run_terminal", Command = "cmd /c exit 3",
            Cwd = @"C:\work\x", StartedAt = DateTimeOffset.Now,
            State = AgentTerminalState.Exited, ExitCode = 3,
        };
        var zero = new AgentTerminalEntry
        {
            Id = "run-4", Origin = "run_terminal", Command = "echo ok",
            Cwd = @"C:\work\x", StartedAt = DateTimeOffset.Now,
            State = AgentTerminalState.Exited, ExitCode = 0,
        };
        Check(failures, "AT-ENTRY-EXITCODE",
            !nonZero.IsOk && nonZero.IsFailed && nonZero.Glyph == "✕" && nonZero.StateLabel == "Exited with a non-zero code"
            && zero.IsOk && !zero.IsFailed && zero.Glyph == "✓",
            $"exit3: isOk={nonZero.IsOk} failed={nonZero.IsFailed} glyph='{nonZero.Glyph}' label='{nonZero.StateLabel}' | exit0 glyph='{zero.Glyph}'");

        // 抽屉文本必须清 ANSI（SelectableTextBlock 不解析颜色序列）。
        var colored = new AgentTerminalEntry
        {
            Id = "run-5", Origin = "run_terminal", Command = "color",
            Cwd = @"C:\work\x", StartedAt = DateTimeOffset.Now,
            OutputTail = "\u001b[31mred\u001b[0m\r\n\u001b[32mgreen\u001b[0m\n",
        };
        Check(failures, "AT-ENTRY-ANSI",
            colored.DrawerText == "red\ngreen" && !colored.DrawerText.Contains('\u001b'),
            $"drawer='{Compact(colored.DrawerText, 40)}'");
    }

    // ─────────────────────── §5.1 宿主 run_terminal ───────────────────────

    private static async Task HostRunTerminalAssertionsAsync(string root, List<string> failures)
    {
        Console.WriteLine("== run_terminal（§5.1 / §6）==");
        var reg = new AgentTerminals(action => action());
        await using var bridge = new HostToolBridge(() => null, root, null, reg, "ws-at", "at-ws");
        var ct = CancellationToken.None;

        // 退出码 + 原文进注册表。
        var ok = await bridge.DispatchAsync("run_terminal", new JsonObject
        {
            ["command"] = "echo COAX-AT-RUN & exit /b 3",
            ["cwd"] = root,
        }, ct);
        var okEntry = reg.Entries.FirstOrDefault();
        reg.FlushPending();
        Check(failures, "AT-RUN-EXIT",
            ok["exitCode"]?.GetValue<int>() == 3 && ok["timedOut"]?.GetValue<bool>() == false
            && ok["stdout"]?.GetValue<string>().Contains("COAX-AT-RUN", StringComparison.Ordinal) == true
            && ok["truncated"] is null && ok["killed"] is null
            && okEntry?.State == AgentTerminalState.Exited && okEntry.ExitCode == 3
            && okEntry.OutputTail.Contains("COAX-AT-RUN", StringComparison.Ordinal)
            && okEntry.Origin == "run_terminal" && okEntry.WorkspaceId == "ws-at",
            $"exit={ok["exitCode"]} state={okEntry?.State} tail='{Compact(okEntry?.OutputTail ?? "", 60)}'");

        // 1 MB 上限：超出部分不保留，但仍排空管道；注册表只留 64 KB 尾。
        var big = await bridge.DispatchAsync("run_terminal", new JsonObject
        {
            ["command"] = "powershell -NoProfile -Command \"[Console]::Out.Write(('x'*1100000))\"",
            ["cwd"] = root,
            ["timeoutMs"] = 120_000,
        }, ct);
        var bigOut = big["stdout"]?.GetValue<string>() ?? "";
        var bigBytes = Encoding.UTF8.GetByteCount(bigOut);
        var bigEntry = reg.Entries.First();
        Check(failures, "AT-RUN-CAP",
            big["truncated"]?.GetValue<bool>() == true && bigBytes <= 1024 * 1024 && bigBytes > 900_000
            && bigEntry.OutputTruncated && bigEntry.OutputBytes >= 1_000_000
            && Encoding.UTF8.GetByteCount(bigEntry.OutputTail) <= AgentTerminals.MaxTailBytes,
            $"bytes={bigBytes} truncated={big["truncated"]} entryBytes={bigEntry.OutputBytes}");

        // 用户停止：killed=true、exitCode=-1、条目「已中止」。
        var pending = bridge.DispatchAsync("run_terminal", new JsonObject
        {
            ["command"] = "powershell -NoProfile -Command \"Start-Sleep -Seconds 30\"",
            ["cwd"] = root,
            ["timeoutMs"] = 60_000,
        }, ct);
        var running = await WaitForEntryAsync(reg, e => e.IsRunning && e.Command.Contains("Start-Sleep"), 20);
        if (running is null)
        {
            failures.Add("agent-terminal: AT-RUN-STOP 未等到运行中的条目");
        }
        else
        {
            var requested = reg.Stop(running.Id);
            var stopped = await pending.WaitAsync(TimeSpan.FromSeconds(30));
            Check(failures, "AT-RUN-STOP",
                requested && stopped["killed"]?.GetValue<bool>() == true
                && stopped["exitCode"]?.GetValue<int>() == -1
                && running.State == AgentTerminalState.Killed && !running.StopRequested,
                $"requested={requested} killed={stopped["killed"]} exit={stopped["exitCode"]} state={running.State}");
        }

        // 超时：timedOut=true，且不算「用户中止」。
        var timedOut = await bridge.DispatchAsync("run_terminal", new JsonObject
        {
            ["command"] = "powershell -NoProfile -Command \"Start-Sleep -Seconds 30\"",
            ["cwd"] = root,
            ["timeoutMs"] = 800,
        }, ct);
        var timedOutEntry = reg.Entries.First();
        Check(failures, "AT-RUN-TIMEOUT",
            timedOut["timedOut"]?.GetValue<bool>() == true && timedOut["killed"] is null
            && timedOutEntry.State == AgentTerminalState.TimedOut,
            $"timedOut={timedOut["timedOut"]} killed={timedOut["killed"]} state={timedOutEntry.State}");

        // 没有注册表（= 旧行为）：结果形状不变。
        await using var bare = new HostToolBridge(() => null, root);
        var bareResult = await bare.DispatchAsync("run_terminal", new JsonObject
        {
            ["command"] = "echo COAX-AT-BARE",
            ["cwd"] = root,
        }, ct);
        Check(failures, "AT-RUN-NOSINK",
            bareResult["exitCode"]?.GetValue<int>() == 0
            && bareResult["stdout"]?.GetValue<string>().Contains("COAX-AT-BARE", StringComparison.Ordinal) == true,
            $"exit={bareResult["exitCode"]}");
    }

    // ─────────────────────── §5.2 ACP terminal/* ───────────────────────

    private static async Task AcpTerminalAssertionsAsync(string root, List<string> failures)
    {
        Console.WriteLine("== terminal/*（§5.2）==");
        var reg = new AgentTerminals(action => action());
        await using var bridge = new GrokTerminalBridge
        {
            Cwd = root,
            Sink = reg,
            WorkspaceId = "ws-acp",
            WorkspaceName = "acp-ws",
            SessionId = "sess-at",
            Log = msg => Console.WriteLine("  [acp-term] " + msg),
        };
        var ct = CancellationToken.None;

        var created = await bridge.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "echo COAX-AT-ACP"),
            ["shell"] = false,
        }, ct);
        var terminalId = created["terminalId"]!.GetValue<string>();
        var status = await bridge.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = terminalId,
            ["timeoutMs"] = 20_000,
        }, ct);
        var entry = reg.Entries.FirstOrDefault(e => e.AcpTerminalId == terminalId);
        reg.FlushPending();
        Check(failures, "AT-ACP-CREATE",
            entry is not null && entry.Origin == "terminal_create" && entry.Id.StartsWith("acp-", StringComparison.Ordinal)
            && entry.WorkspaceId == "ws-acp" && entry.SessionId == "sess-at"
            && status["exitCode"]?.GetValue<int>() == 0 && status["killed"] is null
            && entry.State == AgentTerminalState.Exited && entry.ExitCode == 0
            && entry.OutputTail.Contains("COAX-AT-ACP", StringComparison.Ordinal),
            $"entry={entry?.Id} acp='{terminalId}' exit={status["exitCode"]} state={entry?.State}");

        // kill：exitStatus.killed=true，注册表「已中止」。
        var slow = await bridge.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "ping -n 30 127.0.0.1"),
            ["shell"] = false,
        }, ct);
        var slowId = slow["terminalId"]!.GetValue<string>();
        var slowEntry = reg.Entries.First(e => e.AcpTerminalId == slowId);
        var sawOutput = await WaitAsync(() =>
            bridge.HandleAsync("terminal/output", new JsonObject { ["terminalId"] = slowId }, ct)
                .GetAwaiter().GetResult()["output"]?.GetValue<string>().Length > 0, TimeSpan.FromSeconds(10));
        var killed = await bridge.HandleAsync("terminal/kill", new JsonObject { ["terminalId"] = slowId }, ct);
        var slowStatus = await bridge.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = slowId,
            ["timeoutMs"] = 20_000,
        }, ct);
        Check(failures, "AT-ACP-KILL",
            sawOutput && killed["killed"]?.GetValue<bool>() == true
            && slowStatus["killed"]?.GetValue<bool>() == true && slowEntry.State == AgentTerminalState.Killed,
            $"sawOutput={sawOutput} kill={killed["killed"]} status.killed={slowStatus["killed"]} state={slowEntry.State}");

        // release：注册表条目保留；迟到轮询拿到最后一帧而不是 unknown terminal（F-TRM-2）。
        await bridge.HandleAsync("terminal/release", new JsonObject { ["terminalId"] = terminalId }, ct);
        var released = reg.Entries.Any(e => e.AcpTerminalId == terminalId);
        var afterRelease = await bridge.HandleAsync("terminal/output",
            new JsonObject { ["terminalId"] = terminalId }, ct);
        var reReleased = await bridge.HandleAsync("terminal/release",
            new JsonObject { ["terminalId"] = terminalId }, ct);
        var lateStatus = await bridge.HandleAsync("terminal/wait_for_exit",
            new JsonObject { ["terminalId"] = terminalId, ["timeoutMs"] = 1000 }, ct);
        Check(failures, "AT-ACP-RELEASE",
            released
            && (afterRelease["output"]?.GetValue<string>() ?? "").Contains("COAX-AT-ACP", StringComparison.Ordinal)
            && afterRelease["exitStatus"]?["exitCode"]?.GetValue<int>() == 0
            && reReleased["error"] is null
            && lateStatus["exitCode"]?.GetValue<int>() == 0,
            $"entryKept={released} out='{afterRelease["output"]?.GetValue<string>()?.Trim()}' " +
            $"exit={afterRelease["exitStatus"]?["exitCode"]} late={lateStatus["exitCode"]}");

        // P1-8：高输出 + 退出竞态 —— Exited 之后晚到的 OutputDataReceived 不能再丢最后一行。
        // Complete 之前无参 WaitForExit() 会等异步输出事件收束；漏掉这一步时尾行会缺失。
        var bulk = await bridge.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "for /l %i in (1,1,3000) do @echo bulk-%i"),
            ["shell"] = false,
        }, ct);
        var bulkId = bulk["terminalId"]!.GetValue<string>();
        var bulkStatus = await bridge.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = bulkId,
            ["timeoutMs"] = 30_000,
        }, ct);
        reg.FlushPending();
        var bulkEntry = reg.Entries.FirstOrDefault(e => e.AcpTerminalId == bulkId);
        var drainTail = bulkEntry?.OutputTail ?? "";
        Check(failures, "AT-ACP-DRAIN",
            bulkStatus["exitCode"]?.GetValue<int>() == 0
            && drainTail.Contains("bulk-2999", StringComparison.Ordinal)
            && drainTail.Contains("bulk-3000", StringComparison.Ordinal),
            $"exit={bulkStatus["exitCode"]} tailLen={drainTail.Length} " +
            $"last='{(drainTail.Length > 0 ? drainTail.TrimEnd('\n').Split('\n')[^1] : "-")}'");

        // 壳退出后 detached 孙进程仍占着 stdout：wait_for_exit 必须及时回退出码、条目必须收尾，
        // 不能等孙进程结束（Playwright CLI 的 daemon 会一直活着，无参 WaitForExit 就卡在这里）。
        var detachedCreated = await bridge.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "powershell.exe",
            ["args"] = new JsonArray("-NoProfile", "-Command",
                "Start-Process -NoNewWindow -FilePath ping -ArgumentList '-n','20','127.0.0.1'"),
            ["shell"] = false,
        }, ct);
        var detachedId = detachedCreated["terminalId"]!.GetValue<string>();
        var detachedWatch = Stopwatch.StartNew();
        var detachedStatus = await bridge.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = detachedId,
            ["timeoutMs"] = 10_000,
        }, ct);
        detachedWatch.Stop();
        reg.FlushPending();
        var detachedEntry = reg.Entries.FirstOrDefault(e => e.AcpTerminalId == detachedId);
        Check(failures, "AT-ACP-DETACHED-COMPLETE",
            detachedStatus["exitCode"]?.GetValue<int>() == 0
            && detachedWatch.Elapsed < TimeSpan.FromSeconds(6)
            && detachedEntry is { State: AgentTerminalState.Exited },
            $"exit={detachedStatus["exitCode"]} ms={detachedWatch.ElapsedMilliseconds} state={detachedEntry?.State}");

        // 长命令 + 小超时：到点必须回包（无 exitCode、条目仍在跑），控制权交回 Agent，不杀进程。
        var longCreated = await bridge.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "ping -n 30 127.0.0.1"),
            ["shell"] = false,
        }, ct);
        var longId = longCreated["terminalId"]!.GetValue<string>();
        var longEntry = reg.Entries.First(e => e.AcpTerminalId == longId);
        var waitWatch = Stopwatch.StartNew();
        var longStatus = await bridge.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = longId,
            ["timeoutMs"] = 700,
        }, ct);
        waitWatch.Stop();
        var stillRunning = longStatus["exitCode"] is null && longEntry.State == AgentTerminalState.Running;
        var longKill = await bridge.HandleAsync("terminal/kill", new JsonObject { ["terminalId"] = longId }, ct);
        var longAfter = await bridge.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = longId,
            ["timeoutMs"] = 10_000,
        }, ct);
        Check(failures, "AT-ACP-WAIT-TIMEOUT",
            stillRunning && waitWatch.Elapsed < TimeSpan.FromSeconds(5)
            && waitWatch.Elapsed >= TimeSpan.FromMilliseconds(500)
            && longKill["killed"]?.GetValue<bool>() == true
            && longAfter["killed"]?.GetValue<bool>() == true
            && longEntry.State == AgentTerminalState.Killed,
            $"running={stillRunning} ms={waitWatch.ElapsedMilliseconds} kill={longKill["killed"]} " +
            $"state={longEntry.State}");

        // timeoutMs=0（等到退出）也必须被 MaxWaitMs 截断：反向请求不能永久挂住。
        await using var waitCapBridge = new GrokTerminalBridge { Cwd = root, Sink = reg, MaxWaitMs = 800 };
        var capCreated = await waitCapBridge.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "ping -n 30 127.0.0.1"),
            ["shell"] = false,
        }, ct);
        var capId = capCreated["terminalId"]!.GetValue<string>();
        var capWatch = Stopwatch.StartNew();
        var capStatus = await waitCapBridge.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = capId,
            ["timeoutMs"] = 0,
        }, ct);
        capWatch.Stop();
        await waitCapBridge.HandleAsync("terminal/kill", new JsonObject { ["terminalId"] = capId }, ct);
        Check(failures, "AT-ACP-WAIT-CAP",
            capStatus["exitCode"] is null && capWatch.Elapsed < TimeSpan.FromSeconds(5),
            $"exit={capStatus["exitCode"]} ms={capWatch.ElapsedMilliseconds}");

        // sink=null：旧行为不变。
        await using var bare = new GrokTerminalBridge { Cwd = root };
        var bareCreated = await bare.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "echo COAX-AT-ACP-BARE"),
            ["shell"] = false,
        }, ct);
        var bareId = bareCreated["terminalId"]!.GetValue<string>();
        var bareStatus = await bare.HandleAsync("terminal/wait_for_exit", new JsonObject
        {
            ["terminalId"] = bareId,
            ["timeoutMs"] = 20_000,
        }, ct);
        Check(failures, "AT-ACP-NOSINK", bareStatus["exitCode"]?.GetValue<int>() == 0 && bareStatus["killed"] is null,
            $"exit={bareStatus["exitCode"]}");

        // 资源闸门与闲置回收（ChatACP 终端池的全局上限 / TTL 清扫）：COAX 的 ACP 终端是命令级进程，
        // 没有可复用的交互式 shell；这里保证「进程句柄与缓冲不会无限累积」这一半语义。
        await using var bounded = new GrokTerminalBridge
        {
            Cwd = root,
            MaxLiveTerminals = 2,
            IdleTerminalTtlMs = 60_000,
            SweepIntervalMs = 3_600_000,
        };
        async Task<string> CreateEchoAsync(string tag)
        {
            var r = await bounded.HandleAsync("terminal/create", new JsonObject
            {
                ["command"] = "cmd.exe",
                ["args"] = new JsonArray("/c", "echo " + tag),
                ["shell"] = false,
            }, ct);
            var id = r["terminalId"]!.GetValue<string>();
            await bounded.HandleAsync("terminal/wait_for_exit",
                new JsonObject { ["terminalId"] = id, ["timeoutMs"] = 20_000 }, ct);
            return id;
        }
        await CreateEchoAsync("COAX-CAP-1");
        await CreateEchoAsync("COAX-CAP-2");
        var capped = await CodeOfAsync(() => bounded.HandleAsync("terminal/create", new JsonObject
        {
            ["command"] = "cmd.exe",
            ["args"] = new JsonArray("/c", "echo COAX-CAP-3"),
            ["shell"] = false,
        }, ct));
        var trimmed = bounded.TrimIdle(forceExited: true);
        var afterTrim = await CreateEchoAsync("COAX-CAP-4");
        Check(failures, "AT-ACP-CAP",
            capped?.Contains("上限", StringComparison.Ordinal) == true && trimmed == 2 && afterTrim.Length > 0,
            $"capped='{capped}' trimmed={trimmed} after='{afterTrim}'");
    }

    // ─────────────────────── §8.1 / §8.3 工具开关 ───────────────────────

    private static async Task ToolGateAssertionsAsync(List<string> failures)
    {
        Console.WriteLine("== 工具白名单（§8.1 / §8.3 / §9）==");
        // 「全开」必须真的全开：todo 工具只在有 todo handler 时广告，缺省构造会少 3 个。
        await using var bridge = new HostToolBridge(() => null, ".",
            todo: (_, _, _) => Task.FromResult(new JsonObject()));
        var ct = CancellationToken.None;

        var names = bridge.EffectiveToolNames;
        Check(failures, "AT-GATE-DEFAULT",
            names.Contains("terminal_snapshot") && !names.Contains("terminal_history")
            && HostToolBridge.ToolNames.Contains("terminal_history"),
            $"snapshot={names.Contains("terminal_snapshot")} history={names.Contains("terminal_history")}");

        var snapshotCode = await CodeOfAsync(() => bridge.DispatchAsync("terminal_snapshot", [], ct));
        var historyCode = await CodeOfAsync(() => bridge.DispatchAsync("terminal_history", [], ct));
        Check(failures, "AT-GATE-DEFAULT-CALL",
            snapshotCode == "SESSION_NOT_READY" && historyCode == "TOOL_NOT_ALLOWED",
            $"snapshot='{snapshotCode}' history='{historyCode}'");

        // 本场景只验证 HostToolBridge 自身口径；MCP 工具面的共享开关由 WorkspaceRuntime.TerminalAccessState 承担
        // （见 TerminalAccessToggleTests）。
        bridge.TerminalSnapshotEnabled = false;
        bridge.TerminalHistoryEnabled = true;
        names = bridge.EffectiveToolNames;
        var snapshotOff = await CodeOfAsync(() => bridge.DispatchAsync("terminal_snapshot", [], ct));
        Check(failures, "AT-GATE-OFF",
            !names.Contains("terminal_snapshot") && names.Contains("terminal_history")
            && snapshotOff == "TOOL_NOT_ALLOWED",
            $"snapshotOff='{snapshotOff}' history={names.Contains("terminal_history")}");

        bridge.TerminalSnapshotEnabled = true;
        bridge.TerminalHistoryEnabled = true;
        Check(failures, "AT-GATE-ALL",
            bridge.EffectiveToolNames.Count == HostToolBridge.ToolNames.Count,
            $"count={bridge.EffectiveToolNames.Count}/{HostToolBridge.ToolNames.Count}");
    }

    // ─────────────────────── §8.3 OSC 133 ───────────────────────

    private static void Osc133Assertions(List<string> failures)
    {
        Console.WriteLine("== Osc133Parser（§8.3）==");
        var parser = new Osc133Parser();
        static string Mark(string body) => "\u001b]" + body + "\a";

        var visible = new StringBuilder();
        visible.Append(parser.Push(Mark("133;A")));
        visible.Append(parser.Push("PS> echo hi\r\n"));
        visible.Append(parser.Push("hi\r\n"));
        var marker = Mark("133;D;0;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("echo hi")));
        // 标记被 PTY 拆块：前半段返回可见文本为空，后半段补齐后才解析。
        visible.Append(parser.Push(marker[..10]));
        visible.Append(parser.Push(marker[10..]));

        var records = parser.Snapshot(10);
        Check(failures, "AT-OSC-PARSE",
            records.Count == 1 && records[0].Command == "echo hi" && records[0].ExitCode == 0
            && records[0].Output.Contains("hi", StringComparison.Ordinal)
            && !visible.ToString().Contains("133;", StringComparison.Ordinal),
            $"count={records.Count} cmd='{(records.Count > 0 ? records[0].Command : "-")}' visible='{Compact(visible.ToString(), 60)}'");

        // ANSI 清洗 + 非 133 的 OSC 原样回喂 + 提示符/回显行不进输出。
        var p2 = new Osc133Parser();
        p2.Push(Mark("133;A"));
        p2.Push("PS D:\\ws> false\r\n\u001b[31mred\u001b[0m\r\n");
        var fed = p2.Push("\u001b]0;title\a" + Mark("133;D;1;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("false"))));
        var rec2 = p2.Snapshot(1);
        Check(failures, "AT-OSC-ANSI",
            rec2.Count == 1 && rec2[0].ExitCode == 1 && rec2[0].Output.Contains("red", StringComparison.Ordinal)
            && !rec2[0].Output.Contains('\u001b') && fed.Contains("\u001b]0;title\a", StringComparison.Ordinal)
            && !rec2[0].Output.Contains("PS D:", StringComparison.Ordinal),
            $"exit={(rec2.Count > 0 ? rec2[0].ExitCode : null)} out='{(rec2.Count > 0 ? Compact(rec2[0].Output, 40) : "-")}' oscKept={fed.Contains("title", StringComparison.Ordinal)}");

        // PowerShell 会把上一条命令的输出排到 prompt 之后（D/A 先到，输出后到）：
        // Q 携带提示符正文、SOH 哨兵标记 prompt 结束；下一条 E 到来时把迟到输出补回上一条记录。
        var pLate = new Osc133Parser();
        pLate.Push(Mark("133;A") + "PS D:\\ws> ");
        pLate.Push(Mark("133;D;0;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("Write-Output COAX-LATE")))
                   + Mark("133;A")
                   + Mark("133;Q;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("PS D:\\ws> ")))
                   + "COAX-LATE\r\nPS D:\\ws> \u0001"
                   + Mark("133;E;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("next"))));
        var recLate = pLate.Snapshot(1);
        Check(failures, "AT-OSC-LATE-OUTPUT",
            recLate.Count == 1 && recLate[0].Output.Trim() == "COAX-LATE"
            && !recLate[0].Output.Contains("PS D:", StringComparison.Ordinal),
            $"count={recLate.Count} out='{(recLate.Count > 0 ? Compact(recLate[0].Output, 40) : "-")}'");

        // E 边界：命令输出从 E 之后开始，提示符/回显不进输出。
        var pE = new Osc133Parser();
        pE.Push(Mark("133;A") + Mark("133;Q;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("PS> ")))
                + "PS> \u0001");
        pE.Push(Mark("133;E;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("Write-Output COAX-E")))
                + "COAX-E\r\n");
        pE.Push(Mark("133;D;0;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("Write-Output COAX-E"))));
        var recE = pE.Snapshot(1);
        Check(failures, "AT-OSC-EMODE",
            recE.Count == 1 && recE[0].Command == "Write-Output COAX-E"
            && recE[0].Output.Trim() == "COAX-E" && recE[0].ExitCode == 0,
            $"count={recE.Count} cmd='{(recE.Count > 0 ? recE[0].Command : "-")}' out='{(recE.Count > 0 ? Compact(recE[0].Output, 40) : "-")}'");

        // 无输出的命令：输出必须是空串，而不是提示符行。
        var p4 = new Osc133Parser();
        p4.Push(Mark("133;A"));
        p4.Push("PS D:\\ws> cmd /c exit 1\r\n");
        p4.Push(Mark("133;D;1;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("cmd /c exit 1"))));
        var rec4 = p4.Snapshot(1);
        Check(failures, "AT-OSC-NOECHO",
            rec4.Count == 1 && rec4[0].ExitCode == 1 && rec4[0].Output.Length == 0,
            $"exit={(rec4.Count > 0 ? rec4[0].ExitCode : null)} out='{(rec4.Count > 0 ? Compact(rec4[0].Output, 40) : "-")}'");

        // 上限 200 条，最旧先丢。
        var p3 = new Osc133Parser();
        for (var i = 0; i < 205; i++)
        {
            p3.Push(Mark("133;A"));
            p3.Push(Mark("133;D;0;" + Convert.ToBase64String(Encoding.UTF8.GetBytes("cmd-" + i))));
        }
        var last = p3.Snapshot(200);
        Check(failures, "AT-OSC-CAP",
            p3.Count == Osc133Parser.MaxRecords && last[^1].Command == "cmd-204" && last[0].Command == "cmd-5",
            $"count={p3.Count} first='{last[0].Command}' last='{last[^1].Command}'");
    }

    // ─────────────────────── §8.1 读侧归属 ───────────────────────

    private static async Task SnapshotReaderAssertions(string root, List<string> failures)
    {
        Console.WriteLine("== TerminalSnapshots（§8.1 / §8.3）==");
        var home = Path.Combine(root, "chatacp-home");
        Directory.CreateDirectory(home);
        var previous = Environment.GetEnvironmentVariable("CHATACP_HOME");
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            var workspace = Path.Combine(root, "ws");
            Directory.CreateDirectory(workspace);
            var automation = new AutomationService(workspace);
            var vpn = new VpnService(workspace, null, Path.Combine(root, "vpn"));
            var state = new WorkspaceState
            {
                Cwd = workspace,
                WorkspaceId = "ws-snap",
                Automation = automation,
                Vpn = vpn,
                FileTree = new FileTreeViewModel(workspace),
                FileViewer = new FileViewerViewModel(workspace),
                SourceControl = new SourceControlViewModel(workspace),
                VpnPanel = new VpnPanelViewModel(vpn),
                AutomationPanel = new AutomationPanelViewModel(automation, workspace),
            };

            var none = TerminalSnapshots.Capture(state, null, 200, true);
            Check(failures, "AT-SNAP-NOTERM",
                none["code"]?.GetValue<string>() == "NO_TERMINAL" && none["text"] is null,
                $"code={none["code"]} hasText={none["text"] is not null}");

            var plain = new TerminalViewModel(workspace, action => action());
            state.Terminals.Add(new TerminalTabRow { Id = "term-plain", Title = "终端 1", Terminal = plain });
            state.ActiveTerminalId = "term-plain";

            var active = TerminalSnapshots.Capture(state, null, 200, true);
            Check(failures, "AT-SNAP-ACTIVE",
                active["tabId"]?.GetValue<string>() == "term-plain" && active["title"]?.GetValue<string>() == "终端 1"
                && active["cwd"]?.GetValue<string>() == workspace && active["state"]?.GetValue<string>() == "exited"
                && active["cols"]?.GetValue<int>() == 120 && active["rows"]?.GetValue<int>() == 30
                // §8.1：宿主不运行 → 空文本 + truncated=false（不返回残留屏幕）。
                && active["text"]?.GetValue<string>() == "" && active["truncated"]?.GetValue<bool>() == false,
                $"tab='{active["tabId"]}' state='{active["state"]}' {active["cols"]}x{active["rows"]} text='{active["text"]}'");

            var missing = TerminalSnapshots.Capture(state, "term-missing", 200, true);
            Check(failures, "AT-SNAP-NOTFOUND",
                missing["code"]?.GetValue<string>() == "NOT_FOUND",
                $"code={missing["code"]}");

            var historyOff = TerminalSnapshots.History(state, null, 50);
            Check(failures, "AT-HIST-OFF",
                historyOff["enabled"]?.GetValue<bool>() == false
                && historyOff["commands"] is JsonArray { Count: 0 },
                $"enabled={historyOff["enabled"]} commands={historyOff["commands"]?.AsArray().Count}");

            var withHistory = new TerminalViewModel(workspace, action => action(), shellIntegration: true);
            state.Terminals.Add(new TerminalTabRow { Id = "term-hist", Title = "终端 2", Terminal = withHistory });
            state.ActiveTerminalId = "term-hist";
            var historyOn = TerminalSnapshots.History(state, "term-hist", 50);
            var snapHist = TerminalSnapshots.Capture(state, "term-hist", 200, true);
            Check(failures, "AT-HIST-ON",
                historyOn["enabled"]?.GetValue<bool>() == true && snapHist["tabId"]?.GetValue<string>() == "term-hist",
                $"enabled={historyOn["enabled"]} tab='{snapHist["tabId"]}'");

            // 缺省只读活动页签：切回 plain 后默认不再是 term-hist（不串工作区/页签）。
            state.ActiveTerminalId = "term-plain";
            var activeAgain = TerminalSnapshots.Capture(state, null, 200, true);
            Check(failures, "AT-SNAP-SCOPED",
                activeAgain["tabId"]?.GetValue<string>() == "term-plain",
                $"tab='{activeAgain["tabId"]}'");

            // P1-9：取消与关停必须立刻结束等待 —— UI 闭包永不执行时也不能把调用方挂住。
            var stalled = new WorkspaceRuntime(new WorkspaceRuntimeOptions
            {
                Cwd = workspace,
                WorkspaceId = "ws-snap",
                Session = () => null,
                Post = _ => { },
                Log = (_, _) => { },
                McpServersForRole = _ => null,
                AskUser = (_, _) => Task.FromResult(new JsonObject()),
                AppSnapshot = () => new JsonObject(),
                ChangeSnapshot = _ => Task.FromResult(new JsonObject()),
                State = state,
                WorkersEnabled = false,
            });
            using (var cts = new CancellationTokenSource())
            {
                var pending = stalled.Bridge.DispatchAsync("terminal_snapshot", new JsonObject(), cts.Token);
                await Task.Delay(150);
                cts.Cancel();
                var canceled = false;
                try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (OperationCanceledException) { canceled = true; }
                Check(failures, "AT-SNAP-CANCEL", canceled, $"canceled={canceled} status={pending.Status}");
            }

            var byShutdown = stalled.Bridge.DispatchAsync("terminal_snapshot", new JsonObject(), CancellationToken.None);
            await Task.Delay(150);
            await stalled.DisposeAsync();
            var shutdownCanceled = false;
            try { await byShutdown.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (OperationCanceledException) { shutdownCanceled = true; }
            Check(failures, "AT-SNAP-SHUTDOWN", shutdownCanceled,
                $"canceled={shutdownCanceled} status={byShutdown.Status}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATACP_HOME", previous);
        }
    }

    // ─────────────────────── P3 真终端快照 + P4 历史 ───────────────────────

    /// <summary>
    /// 诊断口：<c>COAX_SPIKE_OSC_DUMP=&lt;文件&gt;</c> 时用注入脚本起一个真 ConPTY，把
    /// 「命令回显 / 133 标记 / 输出」的原始字节顺序落盘（ESC 可见化），用于核对输出边界与退出码。
    /// </summary>
    private static async Task OscLiveDumpAsync(string root)
    {
        var path = Environment.GetEnvironmentVariable("COAX_SPIKE_OSC_DUMP");
        if (string.IsNullOrWhiteSpace(path)) return;
        using var host = new TerminalHost();
        var got = new StringBuilder();
        var chunks = new List<string>();
        var t0 = DateTime.UtcNow;
        host.DataReceived += s =>
        {
            lock (got)
            {
                got.Append(s);
                chunks.Add($"[{(DateTime.UtcNow - t0).TotalMilliseconds:0}ms] " +
                           s.Replace("\u001b", "<ESC>").Replace("\r", "<CR>").Replace("\a", "<BEL>"));
            }
        };
        try
        {
            host.Start(root, initScript: ShellIntegration.Script);
            await Task.Delay(4000);
            await host.SendAsync("Write-Output COAX-OSC-A\r");
            await Task.Delay(2500);
            await host.SendAsync("cmd /c exit 1\r");
            await Task.Delay(2500);
            // 整行发送（模拟用户粘贴/输入完成）并多等一会，核对「输出排在 D 之后」的迟到窗口。
            await host.SendAsync("Write-Output COAX-OSC-B\r");
            await Task.Delay(5000);
            host.Stop();
        }
        catch (Exception ex)
        {
            lock (got) got.Append("[[dump-failed: " + ex.Message + "]]");
        }
        string text;
        List<string> lines;
        lock (got) { text = got.ToString(); lines = [.. chunks]; }
        try
        {
            File.WriteAllText(path,
                "=== chunks ===\n" + string.Join("\n", lines) +
                "\n=== all (ESC visible) ===\n" + text.Replace("\u001b", "<ESC>").Replace("\r", "<CR>"));
            Console.WriteLine("  diag: OSC 原始流已写入 " + path);
        }
        catch (Exception ex) { Console.WriteLine("  diag: 写 OSC 流失败 " + ex.Message); }
    }

    private static async Task LiveTerminalAssertionsAsync(string root, List<string> failures)
    {
        Console.WriteLine("== 真 ConPTY 快照 / 历史（P3 / P4）==");
        if (TerminalViewModel.ControlRendering)
        {
            // 控件路径下 PTY 由面板 Attach 之后才起输出泵（见 TerminalViewModel.EnsureStarted），
            // 控制台 Spike 没有面板，这组断言在默认形态下无从执行。桌面端 tcp 场景用真实面板覆盖同一条链路；
            // 本组逻辑本身在 COAX_TERMINAL_LEGACY=1 下实测。
            Console.WriteLine("  skip: 控件路径的输出泵随面板 Attach 启动，无头 Spike 无面板；" +
                              "覆盖见桌面端 tcp 场景，或 COAX_TERMINAL_LEGACY=1 重跑本场景");
            return;
        }
        var vm = new TerminalViewModel(root, action => action(), shellIntegration: true);
        try
        {
            vm.EnsureStarted();
            var started = await WaitAsync(() => vm.PlainText.Length > 0 && vm.PromptReady, TimeSpan.FromSeconds(25));
            Console.WriteLine($"  shell={vm.ShellText} started={started} diag={vm.HostDiagnostics}");
            if (!started)
            {
                failures.Add("agent-terminal: AT-LIVE-START — ConPTY 25s 内无输出");
                return;
            }

            // 历史：OSC 133 注入必须与 -NoExit 共存（命令结束后 prompt 才写 D 标记）。
            vm.SendRaw("Write-Output COAX-AT-LIVE\r");
            var historySeen = await WaitAsync(
                () => vm.History(10).Any(r => r.Command.Contains("COAX-AT-LIVE", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(25));
            await WaitAsync(() => vm.PromptReady, TimeSpan.FromSeconds(10));
            var records = vm.History(10);
            var isCmd = vm.ShellText.Contains("cmd", StringComparison.OrdinalIgnoreCase);
            Check(failures, "AT-LIVE-HISTORY",
                isCmd || historySeen,
                $"cmdShell={isCmd} count={records.Count} last='{(records.Count > 0 ? records[0].Command : "-")}'");

            // 退出码语义：上一条原生命令失败后，成功的 cmdlet 必须记 0（不能沿用 $LASTEXITCODE）；
            // 输出窗口从提示符行之后开始（不含 “PS ...> Write-Output ...” 回显）。
            vm.SendRaw("cmd /c exit 1\r");
            await WaitAsync(() => vm.History(20).Any(r => r.Command.Contains("cmd /c exit 1", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(20));
            await WaitAsync(() => vm.PromptReady, TimeSpan.FromSeconds(10));
            vm.SendRaw("Write-Output COAX-OSC-OK\r");
            var okSeen = await WaitAsync(
                () => vm.History(20).Any(r => r.Command.Contains("COAX-OSC-OK", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(20));
            // 输出可能排在 D/A 之后：等到历史里这条记录真的带上命令输出再断言。
            await WaitAsync(
                () => vm.History(20).Any(r => r.Command.Contains("COAX-OSC-OK", StringComparison.Ordinal)
                                              && r.Output.Trim() == "COAX-OSC-OK"),
                TimeSpan.FromSeconds(20));
            var hist = vm.History(20);
            var nativeRec = hist.LastOrDefault(r => r.Command.Contains("cmd /c exit 1", StringComparison.Ordinal));
            var okRec = hist.LastOrDefault(r => r.Command.Contains("COAX-OSC-OK", StringComparison.Ordinal));
            foreach (var r in hist)
                Console.WriteLine($"    rec cmd='{Compact(r.Command, 60)}' exit={r.ExitCode?.ToString() ?? "-"} outLen={r.Output.Length} out='{Compact(r.Output, 60)}'");
            Check(failures, "AT-LIVE-EXIT-CODE",
                isCmd || (okSeen && nativeRec?.ExitCode == 1 && okRec?.ExitCode == 0),
                $"seen={okSeen} native={nativeRec?.ExitCode?.ToString() ?? "-"} ok={okRec?.ExitCode?.ToString() ?? "-"}");
            Check(failures, "AT-LIVE-OUTPUT-CLEAN",
                // 输出必须真的记到这条命令上（空输出不再算通过），且不能混入提示符或命令回显。
                isCmd || (okRec is not null
                          && okRec.Output.Trim() == "COAX-OSC-OK"
                          && !okRec.Output.Contains("PS ", StringComparison.Ordinal)
                          && !okRec.Output.Contains("Write-Output", StringComparison.Ordinal)),
                $"out='{(okRec is null ? "-" : Compact(okRec.Output, 60))}' len={okRec?.Output.Length ?? -1}");

            // 集成标记不能漏进用户屏幕（E/Q/D/A 与 SOH 哨兵都只在解析层消费）。
            Check(failures, "AT-LIVE-OSC-CLEAN",
                !vm.PlainText.Contains("133;", StringComparison.Ordinal)
                && !vm.PlainText.Contains('\u0001'),
                $"len={vm.PlainText.Length} marker={vm.PlainText.Contains("133;", StringComparison.Ordinal)}");

            // 逐字符输入（真实用户路径）：PSReadLine 的回显与 AddToHistoryHandler 的 E 标记交错，
            // 历史必须仍记到这条命令与它的输出，屏幕不能被标记污染。
            foreach (var ch in "Write-Output COAX-TYPED")
            {
                vm.SendRaw(ch.ToString());
                await Task.Delay(12);
            }
            vm.SendRaw("\r");
            var typedSeen = await WaitAsync(
                () => vm.History(20).Any(r => r.Command.Contains("COAX-TYPED", StringComparison.Ordinal)
                                              && r.Output.Trim() == "COAX-TYPED"),
                TimeSpan.FromSeconds(20));
            Check(failures, "AT-LIVE-TYPED",
                typedSeen && !vm.PlainText.Contains("133;", StringComparison.Ordinal),
                $"seen={typedSeen} marker={vm.PlainText.Contains("133;", StringComparison.Ordinal)}");

            // 快照：读侧拿到的就是屏幕上最后发生的内容。
            var snapSeen = await WaitAsync(
                () => vm.SnapshotText(true, 200, TerminalSnapshots.MaxChars).Text.Contains("COAX-AT-LIVE", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));
            var snapshot = vm.SnapshotText(true, 200, TerminalSnapshots.MaxChars);
            Check(failures, "AT-LIVE-SNAPSHOT",
                snapSeen && snapshot.Cols == 120 && snapshot.Rows == 30,
                $"seen={snapSeen} {snapshot.Cols}x{snapshot.Rows} len={snapshot.Text.Length}");

            // 字符上限：从尾部截断，末尾保留。
            var capped = vm.SnapshotText(true, 200, 16);
            Check(failures, "AT-LIVE-CAP",
                capped.Truncated && capped.Text.Length <= 16 && capped.Text.Length > 0,
                $"truncated={capped.Truncated} len={capped.Text.Length}");

            // maxLines 截断也必须置 truncated（只有字符上限才算截断是旧缺陷）。
            var oneLine = vm.SnapshotText(true, 1, TerminalSnapshots.MaxChars);
            Check(failures, "AT-LIVE-MAXLINES",
                oneLine.Truncated && oneLine.Text.Split('\n').Length == 1,
                $"truncated={oneLine.Truncated} text='{Compact(oneLine.Text, 40)}'");
        }
        catch (Exception ex)
        {
            failures.Add($"agent-terminal: 真终端用例异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { vm.Shutdown(); } catch (Exception) { /* 已退出 */ }
        }
    }

    // ─────────────────────── 工具 ───────────────────────

    /// <summary>
    /// §8.3 的 PowerShell 5.1 差异实测：同一套注入脚本在 Windows PowerShell 5.1 上启动，
    /// 核对成功命令的退出码/输出，以及失败原生命令之后的 cmdlet 仍记 0。
    /// </summary>
    private static async Task WindowsPowerShellAssertionsAsync(string root, List<string> failures)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(path))
        {
            Console.WriteLine("  skip: Windows PowerShell 5.1 未安装");
            return;
        }

        Console.WriteLine("== 真 Windows PowerShell 5.1（P4 差异实测）==");
        if (TerminalViewModel.ControlRendering)
        {
            Console.WriteLine("  skip: 控件路径的输出泵随面板 Attach 启动，无头 Spike 无面板；" +
                              "覆盖见桌面端 tcp 场景，或 COAX_TERMINAL_LEGACY=1 重跑本场景");
            return;
        }
        var vm = new TerminalViewModel(root, action => action(), shellIntegration: true);
        try
        {
            vm.EnsureStarted(path);
            var started = await WaitAsync(() => vm.PlainText.Length > 0 && vm.PromptReady, TimeSpan.FromSeconds(30));
            Console.WriteLine($"  shell={vm.ShellText} started={started}");
            if (!started)
            {
                failures.Add("agent-terminal: AT-LIVE-PS51 — 5.1 ConPTY 30s 内无输出");
                return;
            }

            vm.SendRaw("Write-Output COAX-PS51-A\r");
            await WaitAsync(() => vm.History(20).Any(r => r.Output.Contains("COAX-PS51-A", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30));
            await WaitAsync(() => vm.PromptReady, TimeSpan.FromSeconds(10));
            vm.SendRaw("cmd /c exit 1\r");
            await WaitAsync(() => vm.History(20).Any(r => r.Command.Contains("cmd /c exit 1", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30));
            await WaitAsync(() => vm.PromptReady, TimeSpan.FromSeconds(10));
            vm.SendRaw("Write-Output COAX-PS51-OK\r");
            var okSeen = await WaitAsync(
                () => vm.History(20).Any(r => r.Command.Contains("COAX-PS51-OK", StringComparison.Ordinal)
                                              && r.Output.Trim() == "COAX-PS51-OK"),
                TimeSpan.FromSeconds(30));

            var hist = vm.History(20);
            var nativeRec = hist.LastOrDefault(r => r.Command.Contains("cmd /c exit 1", StringComparison.Ordinal));
            var okRec = hist.LastOrDefault(r => r.Command.Contains("COAX-PS51-OK", StringComparison.Ordinal));
            Check(failures, "AT-LIVE-PS51",
                okSeen && nativeRec?.ExitCode == 1 && okRec?.ExitCode == 0,
                $"seen={okSeen} native={nativeRec?.ExitCode?.ToString() ?? "-"} ok={okRec?.ExitCode?.ToString() ?? "-"}");
            Check(failures, "AT-LIVE-PS51-OUTPUT",
                okRec is not null && okRec.Output.Trim() == "COAX-PS51-OK"
                && !okRec.Output.Contains("PS ", StringComparison.Ordinal)
                && !okRec.Output.Contains("Write-Output", StringComparison.Ordinal),
                $"out='{(okRec is null ? "-" : Compact(okRec.Output, 60))}' len={okRec?.Output.Length ?? -1}");
        }
        catch (Exception ex)
        {
            failures.Add($"agent-terminal: PowerShell 5.1 用例异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { vm.Shutdown(); } catch (Exception) { /* 已退出 */ }
        }
    }

    // ─────────────────────── 工具 ───────────────────────

    private static async Task<AgentTerminalEntry?> WaitForEntryAsync(AgentTerminals reg, Func<AgentTerminalEntry, bool> pred, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            var hit = reg.Entries.FirstOrDefault(pred);
            if (hit is not null) return hit;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return reg.Entries.FirstOrDefault(pred);
    }

    private static async Task<bool> WaitAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (predicate()) return true;
            await Task.Delay(100).ConfigureAwait(false);
        }
        return predicate();
    }

    private static async Task<string?> CodeOfAsync(Func<Task<JsonObject>> call)
    {
        try
        {
            await call().ConfigureAwait(false);
            return null;
        }
        catch (AcpException ex)
        {
            // 白名单 / 未就绪错误带 code；unknown terminal 之类的旧错误只有 message。
            return ex.Code ?? ex.Message;
        }
        catch (Exception ex)
        {
            return "OTHER: " + ex.Message;
        }
    }

    private static void Check(List<string> failures, string tag, bool ok, string detail)
    {
        Console.WriteLine($"  [{tag}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add($"agent-terminal: {tag} — {detail}");
    }

    private static string Compact(string text, int max)
    {
        var flat = text.Replace("\r", "").Replace("\n", "\\n");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
