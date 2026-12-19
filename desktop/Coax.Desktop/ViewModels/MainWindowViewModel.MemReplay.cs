using System.Diagnostics;
using ChatACP.WorkerServer.Core;
using Coax.Acp;
using Coax.Desktop.Services;

namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    /// <summary>
    /// 取证（<c>--mem-replay &lt;id&gt;</c>）：新建一条空会话后，把 Grok 档案尾部窗口按真实事件节奏
    /// 逐条重放进 <see cref="Apply"/>。静态 <c>--load-session</c> 一次排空所有事件，看不到流式中
    /// 反复解析 / 排版 / 落行造成的峰值；这里用与 live 相同的更新路径、相同的节奏制造 churn。
    /// 只用于内存取证，不改变正常启动路径。
    /// <para>
    /// 只重放正文与工具事件：回合 / 任务 / 会话状态类事件由真实 agent 产生，重放它们会让
    /// 视图模型误判回合归属并触发会话重启（重启与本实验无关，且会把行留在旧运行时里）。
    /// </para>
    /// </summary>
    private async Task StartPacedReplayAsync(string sessionId)
    {
        if (!await StartAsync(null)) return;
        var runtime = _activeSession;
        if (runtime is null)
        {
            AddLog("[mem-replay] 没有活动会话，放弃重放", "memory");
            return;
        }

        var log = GrokTranscriptLog.Open(sessionId, Cwd);
        if (log is null)
        {
            AddLog($"[mem-replay] 找不到会话档案 {sessionId}", "memory");
            return;
        }

        TranscriptSlice slice = null!;
        List<(TranscriptSlice Slice, int Index)>? all = null;
        try
        {
            try
            {
                if (Program.MemReplayAll) all = ReadAllLines(log);
                else slice = log.ReadTail(log.Length);
            }
            catch (Exception ex)
            {
                AddLog($"[mem-replay] 读取档案失败 {log.Path}：{ex.Message}", "memory");
                return;
            }
            if (all is { Count: 0 })
            {
                AddLog($"[mem-replay] 整份档案没有可用行 {log.Path}", "memory");
                return;
            }
            if (all is null && (slice.Failed || slice.Count == 0))
            {
                AddLog($"[mem-replay] 尾部窗口不可用 failed={slice.Failed} count={slice.Count}", "memory");
                return;
            }

            var intervalMs = Program.MemReplayGapMs > 0
                ? Program.MemReplayGapMs
                : Math.Max(1, 60_000 / Program.MemReplayPerMinute);
            await RunReplayAsync(runtime, slice, all, intervalMs, TimeSpan.FromMinutes(Program.MemReplayMinutes));
        }
        finally
        {
            // Dispose 放在重放之后：重放期间切片仍通过 owner 句柄按需解析行。
            log.Dispose();
        }
    }

    /// <summary>
    /// 从文件尾按 <c>ReadTail(end)</c> 逐页回翻到文件头，拼成按时间正序的行清单。
    /// 只保留每行的偏移与长度（<see cref="TranscriptSlice"/> 不缓存正文），整份 55 MB 档案约 28 页。
    /// </summary>
    private static List<(TranscriptSlice Slice, int Index)> ReadAllLines(GrokTranscriptLog log)
    {
        var pages = new List<TranscriptSlice>();
        var end = log.Length;
        for (var guard = 0; guard < 8192 && end > 0; guard++)
        {
            var page = log.ReadTail(end);
            if (page.Failed || page.Count == 0) break;
            pages.Add(page);
            if (page.StartOffset <= 0 || page.StartOffset >= end) break;
            end = page.StartOffset;
        }

        pages.Reverse();
        var lines = new List<(TranscriptSlice Slice, int Index)>(pages.Count * TranscriptSliceLines);
        foreach (var page in pages)
            for (var i = 0; i < page.Count; i++)
                lines.Add((page, i));
        return lines;
    }

    private const int TranscriptSliceLines = 512;

    private async Task RunReplayAsync(SessionRuntime runtime, TranscriptSlice slice,
        List<(TranscriptSlice Slice, int Index)>? all, int intervalMs, TimeSpan budget)
    {
        var started = Stopwatch.StartNew();
        var applied = 0L;
        var passes = 0;
        var count = all?.Count ?? slice.Count;
        StartTrace.Mark($"memory.replay.start events={count} all={all is not null} interval={intervalMs}ms budget={budget.TotalSeconds:0}s");
        while (started.Elapsed < budget)
        {
            passes++;
            var any = false;
            for (var i = 0; i < count && started.Elapsed < budget; i++)
            {
                var update = all is null ? slice.ParseAt(i) : all[i].Slice.ParseAt(all[i].Index);
                if (update is null) continue;
                // 会话被重启时挂到新的活动会话上，避免把行继续灌进已分离的运行时。
                if (_activeSession is { } active && !ReferenceEquals(active, runtime))
                {
                    StartTrace.Mark($"memory.replay.rebind pass={passes} rows={runtime.Rows.Count}");
                    runtime = active;
                }
                if (!IsContentUpdate(update.Kind)) continue;
                // 与 live 同一条路：Apply 内部按会话路由、分片累积、按时间片落行。
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                Apply(update, runtime);
                var delta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                if (delta > 8 * 1024 * 1024)
                {
                    StartTrace.Mark($"memory.replay.hot kind={update.Kind} " +
                                    $"text={update.Text?.Length ?? 0} alloc={delta / 1048576.0:0.0}MB " +
                                    $"rows={runtime.Rows.Count} chars={runtime.RowChars} priv={MemoryGuard.PrivateMb}");
                }
                applied++;
                any = true;
                await Task.Delay(intervalMs);
            }
            StartTrace.Mark($"memory.replay.pass pass={passes} applied={applied} rows={runtime.Rows.Count} " +
                            $"chars={runtime.RowChars} privMb={MemoryGuard.PrivateMb}");
            if (!any) break;
            // 整份档案只走一遍：第二遍会把同样的正文再追加一次，行数与字符数失真。
            if (all is not null) break;
        }

        // 一个窗口就是一整段会话：收尾时把尾部行落盘，让稳态可被 5 s 采样看到。
        FinalizeAssistantTail();
        CloseThought();
        StartTrace.Mark($"memory.replay.done applied={applied} passes={passes} " +
                        $"rows={runtime.Rows.Count} chars={runtime.RowChars} elapsed={started.Elapsed.TotalSeconds:0}s");
        AddLog($"[mem-replay] 完成 applied={applied} passes={passes} rows={runtime.Rows.Count} " +
               $"chars={runtime.RowChars} elapsed={started.Elapsed.TotalSeconds:0}s", "memory");
    }

    /// <summary>重放内容类事件；回合 / 任务 / 压缩 / 会话状态事件跳过（见方法注释）。</summary>
    private static bool IsContentUpdate(GrokUpdateKind kind) => kind is
        GrokUpdateKind.UserMessageChunk or GrokUpdateKind.AgentMessageChunk or
        GrokUpdateKind.AgentThoughtChunk or GrokUpdateKind.ToolCall or
        GrokUpdateKind.ToolCallUpdate or GrokUpdateKind.Plan;
}
