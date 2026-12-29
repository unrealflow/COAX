using System.Diagnostics;
using System.Text.Json.Nodes;
using Coax.Acp;
using Coax.Desktop.Services;

namespace Coax.Spike;

/// <summary>
/// §5 流式压力实测：多个会话的读线程并发入队、单个消费循环排空，记录
/// 入队延迟分位、积压字节峰值、队列年龄峰值、排空吞吐与进程内存增量；
/// 事件正文带序号，按序号校验一条不丢、顺序不乱。数据量足以越过软上限进入磁盘溢出。
/// </summary>
public static class PressureScenario
{
    public static void Run(List<string> failures, int sessions = 4, int perSession = 20_000)
    {
        var queues = Enumerable.Range(0, sessions).Select(i => new PendingUpdateQueue($"pressure-{i}")).ToArray();
        var payload = new string('p', 900);
        var latencies = new List<double>(sessions * perSession);
        var latGate = new object();
        var baseline = GC.GetTotalMemory(true);
        var sw = Stopwatch.StartNew();
        var spilledSeen = false;

        var producers = new Thread[sessions];
        for (var s = 0; s < sessions; s++)
        {
            var session = s;
            var thread = new Thread(() =>
            {
                for (var i = 0; i < perSession; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    // 工具行不参与流式分片合并，一次入队就是一条独立事件。
                    queues[session].Enqueue(Tool($"t{session}#{i}", payload));
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    lock (latGate) latencies.Add(elapsed);
                }
            })
            {
                IsBackground = true,
                Name = $"pressure-producer-{s}",
            };
            thread.Start();
            producers[s] = thread;
        }

        var next = new int[sessions];
        var drained = new long[sessions];
        var totalDrained = 0L;
        var orderOk = true;
        var backlogPeak = 0L;
        var memPeak = 0L;
        var agePeakMs = 0.0;
        var stalls = 0L;
        var lastProgressAt = Environment.TickCount64;
        var lastReported = 0L;

        // 先模拟「UI 正在处理上一批」：等每个会话攒到一半积压再开始排空，
        // 这样能稳定越过软上限，覆盖真实回放时的突发积压与落盘。
        SamplePeaks();
        var burstDeadline = Environment.TickCount64 + 5000;
        while (queues.Any(q => q.PendingCount < perSession / 2) && Environment.TickCount64 < burstDeadline)
        {
            SamplePeaks();
            Thread.SpinWait(2000);
        }

        while (totalDrained < (long)sessions * perSession)
        {
            var progressed = false;
            for (var s = 0; s < sessions; s++)
            {
                if (next[s] >= perSession) continue;
                if (!queues[s].TryDequeue(out var update)) continue;
                progressed = true;
                drained[s]++;
                totalDrained++;
                orderOk &= TryParseIndex(update.ToolCall?.Title, out var index) && index == next[s];
                next[s]++;
            }

            SamplePeaks();

            if (progressed)
            {
                lastProgressAt = Environment.TickCount64;
                if (totalDrained - lastReported >= 5000)
                {
                    lastReported = totalDrained;
                    Console.WriteLine($"  [§5-PRESSURE-PROGRESS] drained={totalDrained}/{sessions * perSession} " +
                                      $"elapsedMs={sw.ElapsedMilliseconds}");
                }
            }
            else
            {
                var now = Environment.TickCount64;
                if (now - lastProgressAt > 2000)
                {
                    lastProgressAt = now;
                    Console.WriteLine($"  [§5-PRESSURE-STUCK] drained={totalDrained}/{sessions * perSession} " +
                                      string.Join(" | ", queues.Select(q => q.DiagnoseForTest())));
                }
                Thread.SpinWait(4000);
            }
        }

        void SamplePeaks()
        {
            foreach (var queue in queues)
            {
                spilledSeen |= queue.Spilling;
                memPeak = Math.Max(memPeak, queue.Bytes);
                // 总量必须在同一把锁内取：分开读 Bytes / SpillBytes 会跨过溢出状态切换，重复计数。
                var backlog = queue.BacklogBytes;
                backlogPeak = Math.Max(backlogPeak, backlog);
                agePeakMs = Math.Max(agePeakMs, queue.Age.TotalMilliseconds);
                stalls = Math.Max(stalls, queue.Stalls);
            }
        }

        foreach (var producer in producers) producer.Join();
        sw.Stop();

        var settled = queues.All(q => q.IsEmpty && q.PendingCount == 0);
        var spillFilesGone = queues.All(q => !File.Exists(q.SpillPathForTest));
        var spillErrors = queues.Where(q => q.SpillError is not null).Select(q => q.SpillError!).ToList();
        var memDelta = GC.GetTotalMemory(false) - baseline;

        latencies.Sort();
        double Pct(double p) => latencies.Count == 0 ? 0 : latencies[Math.Clamp((int)(latencies.Count * p), 0, latencies.Count - 1)];
        var throughput = totalDrained / Math.Max(0.001, sw.Elapsed.TotalSeconds);

        Console.WriteLine($"  [§5-PRESSURE] updates={totalDrained} sessions={sessions} perSession={perSession} " +
                          $"elapsedMs={sw.ElapsedMilliseconds} throughput={throughput:0}/s " +
                          $"enqueueP50Ms={Pct(0.50):0.000} p95={Pct(0.95):0.000} p99={Pct(0.99):0.000} max={latencies.LastOrDefault():0.000} " +
                          $"backlogPeakMB={backlogPeak / 1024.0 / 1024.0:0.0} memPeakMB={memPeak / 1024.0 / 1024.0:0.0} agePeakMs={agePeakMs:0.0} " +
                          $"stalls={stalls} spilled={spilledSeen} memDeltaMB={memDelta / 1024.0 / 1024.0:0.0}");

        Check(failures, "R6-PRESSURE-NO-LOSS",
            totalDrained == (long)sessions * perSession && orderOk && drained.All(d => d == perSession),
            $"drained={totalDrained}/{sessions * perSession} order={orderOk} perSession=[{string.Join(",", drained)}]");

        // 内存口径：溢出先于背压，内存积压到软上限（6 MiB）就落盘，超过软上限 + 单条估算即失败。
        Check(failures, "R6-PRESSURE-MEMORY-BOUNDED",
            memPeak <= PendingUpdateQueue.SoftLimitBytes + 1024 * 1024,
            $"memPeak={memPeak / 1024.0 / 1024.0:0.0}MB soft={PendingUpdateQueue.SoftLimitBytes / 1024.0 / 1024.0:0.0}MB");
        // 总量口径（内存 + 溢出文件未读回字节）仍受硬上限（8 MiB）约束。
        Check(failures, "R6-PRESSURE-BACKLOG-BOUNDED",
            backlogPeak <= PendingUpdateQueue.HardLimitBytes + 64 * 1024,
            $"peak={backlogPeak / 1024.0 / 1024.0:0.0}MB hard={PendingUpdateQueue.HardLimitBytes / 1024.0 / 1024.0:0.0}MB");
        // 只有真的走到磁盘溢出时，才要求落盘文件在排空后清理干净；溢出不可用（SpillError）视为失败。
        Check(failures, "R6-PRESSURE-SPILL-CLEAN",
            spillErrors.Count == 0 && (!spilledSeen || (settled && spillFilesGone)),
            $"spilled={spilledSeen} settled={settled} filesGone={spillFilesGone} errors='{string.Join(";", spillErrors)}'");

        // 背压契约：单次入队最多等 BackpressureWait，不会把读线程永久挂住。
        var waitCapMs = PendingUpdateQueue.BackpressureWait.TotalMilliseconds;
        Check(failures, "R6-PRESSURE-WAIT-BOUNDED",
            latencies.LastOrDefault() <= waitCapMs + 500,
            $"max={latencies.LastOrDefault():0}ms cap={waitCapMs:0}ms");

        foreach (var queue in queues) queue.Dispose();
    }

    /// <summary>按真实 session/update 的形状造一条工具行：溢出回放依赖 Payload 里的原字段。</summary>
    private static GrokUpdate Tool(string title, string input)
    {
        var payload = new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = "call-" + title,
            ["title"] = title,
            ["kind"] = "read",
            ["status"] = "completed",
            ["rawInput"] = input,
            ["_meta"] = new JsonObject
            {
                ["x.ai/tool"] = new JsonObject { ["name"] = "read_file", ["kind"] = "read" },
            },
        };
        var tool = new GrokToolCall("call-" + title, title, "read", "completed", "read_file", input, null, payload);
        return new GrokUpdate(GrokUpdateKind.ToolCall, "tool_call", "pressure", null, tool, [], payload, new());
    }

    /// <summary>工具行标题形如 <c>t2#1234</c>，取出其中的序号。</summary>
    private static bool TryParseIndex(string? text, out int index)
    {
        index = -1;
        if (string.IsNullOrEmpty(text)) return false;
        var hash = text.IndexOf('#');
        if (hash < 0 || hash + 1 >= text.Length) return false;
        return int.TryParse(text.AsSpan(hash + 1), out index);
    }

    private static void Check(List<string> failures, string name, bool ok, string detail)
    {
        Console.WriteLine($"  [{name}] {(ok ? "PASS" : "FAIL")} {detail}");
        if (!ok) failures.Add(name + ": " + detail);
    }
}
