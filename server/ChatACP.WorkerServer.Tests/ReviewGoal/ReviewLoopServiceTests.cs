using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using Coax.Desktop.Services;
using Xunit;

namespace ChatACP.WorkerServer.Tests.ReviewGoal;

/// <summary>
/// 复核回路的服务级接线：捕获上下文 / epoch 隔离 / 返工续轮 / 生命周期。
/// 直接链入桌面端 <c>ReviewLoopService.cs</c>，worker 池用脚本化替身，
/// 不启动任何进程，也不依赖 Avalonia。
/// </summary>
public sealed class ReviewLoopServiceTests : IDisposable
{
    private const string PassJson =
        """{"verdict":"PASS","summary":"通过","requirementCheck":[{"item":"目标","source":"user","met":true,"evidence":"f:1"}],"p0":[],"p1":[],"p2":[]}""";

    private const string FailJson =
        """{"verdict":"FAIL","summary":"要改","requirementCheck":[{"item":"目标","source":"user","met":false}],"p0":["阻断项"],"p1":[],"p2":[]}""";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "coax-review-loop-tests", Guid.NewGuid().ToString("N"));

    private ReviewLoopService CreateLoop(
        ScriptedPool pool, Func<ReviewTarget?> target, ConcurrentQueue<string>? logs = null) =>
        new(pool.Ops(), action => action(), (message, _) => logs?.Enqueue(message),
            @"D:\work", _root, target);

    private static ReviewTarget TargetFor(
        string key, int turn, ReviewSnapshot snapshot, ConcurrentQueue<string>? injected = null) =>
        new(key, turn, () => snapshot, () => snapshot.LastUserText,
            text =>
            {
                injected?.Enqueue(text);
                return Task.CompletedTask;
            });

    [Fact]
    public async Task FailReworksThenReviewsAgainUntilMaxRounds()
    {
        // P0-1：FAIL → 返工注入回合 → 第二次 reviewer → 第 4 轮 MAX_ROUNDS 停。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var injected = new ConcurrentQueue<string>();
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");
        var loop = CreateLoop(pool, () => TargetFor("s1", 0, snapshot, injected));

        loop.SetGoal("u1", "任务原话");
        Assert.True(loop.Active);

        for (var turn = 1; turn <= 4; turn++)
        {
            loop.OnTurnEnd("s1", turn, snapshot);
            Assert.NotNull(loop.CaptureTask);
            var call = await pool.NextSendAsync();
            call.Reply(FailJson);
            await loop.CaptureTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // 每轮 FAIL 都注入一次返工，最后一轮到达上限后不再注入。
        Assert.Equal(3, injected.Count);
        Assert.All(injected, text => Assert.Contains("复核未通过", text));
        Assert.Equal(ReviewGoalStatus.Paused, loop.Goal!.Status);
        Assert.Equal("MAX_ROUNDS", loop.Goal.Reason);
        Assert.Equal(4, loop.Goal.Round);
        Assert.False(loop.Active);
        Assert.Equal(4, Directory.GetFiles(_root, "round-*-for-primary.md", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task StaleVerdictFromPreviousTargetDoesNotTouchNewTarget()
    {
        // P0-2：A 在途时切到 B；A 的迟到 FAIL 不得清 B 的绑定、不得写意见、不得释放 B 的 reviewer。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var snapA = new ReviewSnapshot("A transcript", "A 原话");
        var snapB = new ReviewSnapshot("B transcript", "B 原话");
        var injectedB = new ConcurrentQueue<string>();
        ReviewTarget? current = TargetFor("A", 0, snapA);
        var loop = CreateLoop(pool, () => current);

        loop.SetGoal("uA", "A 原话");
        loop.OnTurnEnd("A", 1, snapA);
        var taskA = loop.CaptureTask!;
        var callA = await pool.NextSendAsync();

        // A 还停在 reviewer 等待里，用户改选 B：B 武装并开始自己的捕获。
        current = TargetFor("B", 0, snapB, injectedB);
        loop.SetGoal("uB", "B 原话");
        Assert.Equal("B 原话", loop.Goal!.Text);
        Assert.Equal(ReviewLoopPhase.Armed, loop.Snapshot().Phase);

        loop.OnTurnEnd("B", 1, snapB);
        var taskB = loop.CaptureTask!;
        var callB = await pool.NextSendAsync();
        Assert.Equal(ReviewLoopPhase.Waiting, loop.Snapshot().Phase);

        // 旧回执这时才回来：裁决必须丢弃。
        var epochAfterB = loop.GoalEpoch;
        callA.Reply(FailJson);
        await taskA.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("B 原话", loop.Goal!.Text);
        Assert.Equal(ReviewGoalStatus.Active, loop.Goal.Status);
        Assert.Equal(0, loop.Goal.Round);
        Assert.Equal(ReviewLoopPhase.Waiting, loop.Snapshot().Phase);
        Assert.Null(loop.Snapshot().LastVerdict);
        Assert.Equal(epochAfterB, loop.GoalEpoch);
        Assert.Empty(Directory.GetFiles(_root, "*-for-primary.md", SearchOption.AllDirectories));
        // 只释放 A 自己租的 worker；B 的租约仍在。
        Assert.Equal(new[] { "w1" }, pool.Removed);

        callB.Reply(PassJson);
        await taskB.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ReviewGoalStatus.Done, loop.Goal!.Status);
        Assert.Contains("w2", pool.Removed);
    }

    [Fact]
    public async Task FailReworkStartIsAtomicWithTargetSwitch()
    {
        // P0-2：FAIL 裁决通过后，返工发送与“仍是当前目标”的确认在同一临界区启动。
        // 用户在这个窗口换目标必须等发送启动完，不能等锁释放后再把意见注入旧会话。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var snapA = new ReviewSnapshot("A transcript", "A 原话");
        var snapB = new ReviewSnapshot("B transcript", "B 原话");
        var injected = new ConcurrentQueue<string>();
        var sendEntered = new ManualResetEventSlim();
        var allowSend = new ManualResetEventSlim();
        ReviewTarget? current = new ReviewTarget("A", 0, () => snapA, () => "A 原话",
            text =>
            {
                sendEntered.Set();
                allowSend.Wait(TimeSpan.FromSeconds(10));
                injected.Enqueue(text);
                return Task.CompletedTask;
            });
        var loop = CreateLoop(pool, () => current);

        loop.SetGoal("uA", "A 原话");
        loop.OnTurnEnd("A", 1, snapA);
        var taskA = loop.CaptureTask!;
        var callA = await pool.NextSendAsync();
        callA.Reply(FailJson);
        Assert.True(sendEntered.Wait(TimeSpan.FromSeconds(10)), "返工发送未启动");

        // 换目标线程进入 SetGoal 后必须被临界区挡住，直到返工发送已经启动。
        var switchStarted = new ManualResetEventSlim();
        current = TargetFor("B", 0, snapB);
        var switchTask = Task.Run(() =>
        {
            switchStarted.Set();
            loop.SetGoal("uB", "B 原话");
        });
        Assert.True(switchStarted.Wait(TimeSpan.FromSeconds(10)));
        await Task.Delay(500);
        Assert.False(switchTask.IsCompleted,
            "换目标在返工发送启动前穿过了临界区");

        allowSend.Set();
        await switchTask.WaitAsync(TimeSpan.FromSeconds(10));
        await taskA.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(injected);
        Assert.Equal("B 原话", loop.Goal!.Text);
        Assert.Equal(ReviewGoalStatus.Active, loop.Goal.Status);
        Assert.True(loop.Active);
    }

    [Fact]
    public async Task ReworkTurnCapturedBeforePreviousTaskFinishesKeepsItsOwnCts()
    {
        // P0-1：返工回合的 OnTurnEnd 在上一捕获任务 finally 之前到达时，
        // 新捕获必须拿到独立 CTS；旧任务收尾不能让它过期或读到已释放的 Token。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");
        var injected = new ConcurrentQueue<string>();
        var logs = new ConcurrentQueue<string>();
        var pendingSends = new ConcurrentQueue<TaskCompletionSource>();
        var sendStarted = new SemaphoreSlim(0);
        var target = new ReviewTarget("s1", 0, () => snapshot, () => snapshot.LastUserText, text =>
        {
            injected.Enqueue(text);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingSends.Enqueue(gate);
            sendStarted.Release();
            return gate.Task;
        });
        var loop = CreateLoop(pool, () => target, logs);

        loop.SetGoal("u1", "任务原话");
        loop.OnTurnEnd("s1", 1, snapshot);
        var firstTask = loop.CaptureTask!;
        var firstCall = await pool.NextSendAsync();
        firstCall.Reply(FailJson);

        // 第一次返工发送保持未完成：旧捕获任务停在 await rework。
        Assert.True(await sendStarted.WaitAsync(TimeSpan.FromSeconds(10)), "第一次返工发送未启动");
        Assert.False(firstTask.IsCompleted);

        // 返工回合结束先到达：第二次捕获在旧任务 finally 之前启动。
        loop.OnTurnEnd("s1", 2, snapshot);
        var secondTask = loop.CaptureTask!;
        Assert.NotSame(firstTask, secondTask);
        var secondCall = await pool.NextSendAsync();
        Assert.Equal(ReviewLoopPhase.Waiting, loop.Snapshot().Phase);
        Assert.False(firstTask.IsCompleted);

        // 先完成旧返工，再回第二轮裁决：旧任务的 finally 不得失效新捕获。
        Assert.True(pendingSends.TryDequeue(out var firstGate));
        firstGate.SetResult();
        await firstTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, loop.Goal!.Round);

        secondCall.Reply(FailJson);
        Assert.True(await sendStarted.WaitAsync(TimeSpan.FromSeconds(10)), "第二次返工发送未启动；日志：" + string.Join(" | ", logs));
        Assert.True(pendingSends.TryDequeue(out var secondGate));
        secondGate.SetResult();
        await secondTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, loop.Goal!.Round);
        Assert.True(loop.Active);

        // 后续回合继续推进到 MAX_ROUNDS（旧任务已结束，不能再干扰新一轮）。
        for (var turn = 3; turn <= 4; turn++)
        {
            loop.OnTurnEnd("s1", turn, snapshot);
            var capture = loop.CaptureTask!;
            var call = await pool.NextSendAsync();
            call.Reply(FailJson);
            if (turn < 4)
            {
                Assert.True(await sendStarted.WaitAsync(TimeSpan.FromSeconds(10)),
                    $"第 {turn} 轮返工发送未启动");
                Assert.True(pendingSends.TryDequeue(out var gate));
                gate.SetResult();
            }
            await capture.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(ReviewGoalStatus.Paused, loop.Goal!.Status);
        Assert.Equal("MAX_ROUNDS", loop.Goal.Reason);
        Assert.Equal(4, loop.Goal.Round);
        Assert.Equal(3, injected.Count);
        Assert.Equal(4,
            Directory.GetFiles(_root, "round-*-for-primary.md", SearchOption.AllDirectories).Length);
        // 过期捕获 / 异常 / 发送失败都会留日志；这条用例要求两轮之间的交错完全干净。
        Assert.DoesNotContain(logs,
            line => line.Contains("过期") || line.Contains("异常") || line.Contains("失败"));
    }

    [Fact]
    public async Task CancelWhileReviewerInFlightWritesNoAdvice()
    {
        // P2-3：取消后旧任务收尾不落意见文件，也不改写取消态。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");
        var loop = CreateLoop(pool, () => TargetFor("s1", 0, snapshot));

        loop.SetGoal("u1", "任务原话");
        loop.OnTurnEnd("s1", 1, snapshot);
        var task = loop.CaptureTask!;
        var call = await pool.NextSendAsync();

        loop.CancelGoal();
        Assert.Equal(ReviewGoalStatus.Cancelled, loop.Goal!.Status);

        call.Fail(new OperationCanceledException());
        await task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ReviewGoalStatus.Cancelled, loop.Goal!.Status);
        Assert.False(loop.Active);
        Assert.Empty(Directory.GetFiles(_root, "*-for-primary.md", SearchOption.AllDirectories));
        Assert.Equal(new[] { "w1" }, pool.Removed);
    }

    [Fact]
    public async Task StopWhileReviewerInFlightDiscardsLateVerdict()
    {
        // P0-2：Stop 的暂停与目标失效在同一临界区；之后迟到的 FAIL 不得写意见或注入返工。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");
        var loop = CreateLoop(pool, () => TargetFor("s1", 0, snapshot));

        loop.SetGoal("u1", "任务原话");
        loop.OnTurnEnd("s1", 1, snapshot);
        var task = loop.CaptureTask!;
        var call = await pool.NextSendAsync();

        loop.Stop("TAKEOVER");
        Assert.Equal(ReviewGoalStatus.Paused, loop.Goal!.Status);
        Assert.Equal("TAKEOVER", loop.Goal.Reason);
        Assert.False(loop.Active);

        call.Reply(FailJson);
        await task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ReviewGoalStatus.Paused, loop.Goal!.Status);
        Assert.Equal("TAKEOVER", loop.Goal.Reason);
        Assert.Empty(Directory.GetFiles(_root, "*-for-primary.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task NoCarrierRetriesOnTheNextNormalTurn()
    {
        // P2-3：无载体时不消费回合；载体出现后下一次回合结束重试。
        var pool = new ScriptedPool();
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");
        var loop = CreateLoop(pool, () => TargetFor("s1", 0, snapshot));

        loop.SetGoal("u1", "任务原话");
        Assert.Equal(ReviewGoalStatus.Active, loop.Goal!.Status);
        Assert.Equal("NO_CARRIER", loop.Goal.Reason);
        Assert.False(loop.Active);

        loop.OnTurnEnd("s1", 1, snapshot);
        Assert.Null(loop.CaptureTask);

        pool.AddCarrier();
        loop.OnTurnEnd("s1", 2, snapshot);
        Assert.NotNull(loop.CaptureTask);
        var call = await pool.NextSendAsync();
        call.Reply(PassJson);
        await loop.CaptureTask!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ReviewGoalStatus.Done, loop.Goal!.Status);
        Assert.False(loop.Active);
    }

    [Fact]
    public void ClearGoalIfSessionOnlyClearsItsOwnBinding()
    {
        // P2-3 生命周期：别的会话不动目标；重启 / 载入清除本会话目标且可重复调用。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");
        var loop = CreateLoop(pool, () => TargetFor("s1", 0, snapshot));

        loop.SetGoal("u1", "任务原话");
        Assert.False(loop.ClearGoalIfSession("other", "AGENT_RESTART"));
        Assert.NotNull(loop.Goal);

        Assert.True(loop.ClearGoalIfSession("s1", "AGENT_RESTART"));
        Assert.Null(loop.Goal);
        Assert.False(loop.Active);
        Assert.False(loop.ClearGoalIfSession("s1", "AGENT_RESTART"));

        loop.SetGoal("u2", "第二次任务");
        Assert.True(loop.ClearGoalIfSession("s1", "SESSION_LOAD"));
        Assert.Null(loop.Goal);
    }

    [Fact]
    public async Task TerminalGoalKeepsItsSessionKey()
    {
        // P1-2：Done / Cancelled / Paused 的目标仍归属原会话；别的会话关闭不能清掉它。
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");

        // Done：真实 reviewer PASS。
        var passPool = new ScriptedPool();
        passPool.AddCarrier();
        var done = CreateLoop(passPool, () => TargetFor("s1", 0, snapshot));
        done.SetGoal("u1", "任务原话");
        done.OnTurnEnd("s1", 1, snapshot);
        var doneCall = await passPool.NextSendAsync();
        doneCall.Reply(PassJson);
        await done.CaptureTask!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ReviewGoalStatus.Done, done.Goal!.Status);
        Assert.False(done.ClearGoalIfSession("other", "AGENT_RESTART"));
        Assert.Equal(ReviewGoalStatus.Done, done.Goal.Status);
        Assert.True(done.ClearGoalIfSession("s1", "AGENT_RESTART"));
        Assert.Null(done.Goal);

        // Cancelled：取消后 _target 已清空，归属仍要保留。
        var cancelPool = new ScriptedPool();
        cancelPool.AddCarrier();
        var cancelled = CreateLoop(cancelPool, () => TargetFor("s1", 0, snapshot));
        cancelled.SetGoal("u1", "任务原话");
        cancelled.CancelGoal();
        Assert.Equal(ReviewGoalStatus.Cancelled, cancelled.Goal!.Status);
        Assert.False(cancelled.ClearGoalIfSession("other", "AGENT_RESTART"));
        Assert.Equal(ReviewGoalStatus.Cancelled, cancelled.Goal.Status);
        Assert.True(cancelled.ClearGoalIfSession("s1", "AGENT_RESTART"));

        // Paused：外部 Stop 清空 _target，同样不能丢失归属。
        var stopPool = new ScriptedPool();
        stopPool.AddCarrier();
        var paused = CreateLoop(stopPool, () => TargetFor("s1", 0, snapshot));
        paused.SetGoal("u1", "任务原话");
        paused.Stop("MAX_ROUNDS");
        Assert.Equal(ReviewGoalStatus.Paused, paused.Goal!.Status);
        Assert.False(paused.ClearGoalIfSession("other", "SESSION_LOAD"));
        Assert.Equal(ReviewGoalStatus.Paused, paused.Goal.Status);
        Assert.True(paused.ClearGoalIfSession("s1", "SESSION_LOAD"));
    }

    [Fact]
    public void GoalWithoutSessionKeepsItsSessionKey()
    {
        // P2：目标在没有活动会话时武装，也要能按消息 id 的会话键在关闭 / 载入时清除。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var loop = CreateLoop(pool, () => null);

        loop.SetGoal("u:s7:3", "任务原话");
        Assert.Equal(ReviewGoalStatus.Active, loop.Goal!.Status);
        Assert.Equal("NO_SESSION", loop.Goal.Reason);
        Assert.False(loop.ClearGoalIfSession("s1", "AGENT_RESTART"));
        Assert.NotNull(loop.Goal);

        Assert.True(loop.ClearGoalIfSession("s7", "SESSION_LOAD"));
        Assert.Null(loop.Goal);
        Assert.False(loop.Active);
    }

    [Fact]
    public void ChangedCarriesTheCurrentGoalForSnapshotRefresh()
    {
        // P1-1：每次状态推进都推送带当前 Goal 的快照，宿主据此重建 SnapshotCache。
        var pool = new ScriptedPool();
        pool.AddCarrier();
        var snapshot = new ReviewSnapshot("primary transcript", "任务原话");
        var loop = CreateLoop(pool, () => TargetFor("s1", 0, snapshot));
        var states = new ConcurrentQueue<ReviewLoopState>();
        loop.Changed += states.Enqueue;

        loop.SetGoal("u1", "任务原话");
        Assert.Contains(states, s => s.Goal?.Status == ReviewGoalStatus.Active
            && string.Equals(s.GoalText, "任务原话", StringComparison.Ordinal));

        loop.CancelGoal();
        Assert.Contains(states, s => s.Goal?.Status == ReviewGoalStatus.Cancelled);
    }

    public void Dispose()
    {
        // 只清理本测试自己创建的唯一临时目录。
        if (_root.StartsWith(Path.Combine(Path.GetTempPath(), "coax-review-loop-tests"), StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>一次 reviewer 发送：测试拿到句柄后再决定回执内容。</summary>
    private sealed class SendCall
    {
        private readonly TaskCompletionSource<string> _reply =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SendCall(string workerId, string prompt)
        {
            WorkerId = workerId;
            Prompt = prompt;
        }

        public string WorkerId { get; }
        public string Prompt { get; }
        public Task<string> ReplyTask => _reply.Task;
        public void Reply(string text) => _reply.TrySetResult(text);
        public void Fail(Exception error) => _reply.TrySetException(error);
    }

    /// <summary>脚本化 worker 池：只实现 ReviewWorkerOps 需要的五个动作。</summary>
    private sealed class ScriptedPool
    {
        private readonly object _gate = new();
        private readonly List<ReviewWorkerInfo> _workers = [];
        private readonly List<string> _removed = [];
        private readonly Queue<SendCall> _calls = new();
        private readonly SemaphoreSlim _arrived = new(0);
        private int _seq;

        public IReadOnlyList<string> Removed
        {
            get { lock (_gate) return _removed.ToArray(); }
        }

        public void AddCarrier()
        {
            lock (_gate) _workers.Add(new ReviewWorkerInfo("carrier", WorkerDutyId.Reviewer, "ready"));
        }

        public ReviewWorkerOps Ops() => new(
            () =>
            {
                lock (_gate) return _workers.ToArray();
            },
            _ => WorkerDutyId.Reviewer,
            (duty, _, _) =>
            {
                lock (_gate)
                {
                    var id = "w" + ++_seq;
                    var info = new ReviewWorkerInfo(id, duty, "ready");
                    _workers.Add(info);
                    return Task.FromResult(info);
                }
            },
            (id, prompt, _) =>
            {
                var call = new SendCall(id, prompt);
                lock (_gate) _calls.Enqueue(call);
                _arrived.Release();
                return call.ReplyTask.ContinueWith(
                    task =>
                    {
                        var text = task.GetAwaiter().GetResult();
                        return new JsonObject { ["ok"] = true, ["assistantText"] = text };
                    },
                    TaskScheduler.Default);
            },
            id =>
            {
                lock (_gate) _removed.Add(id);
                return Task.CompletedTask;
            },
            null);

        public async Task<SendCall> NextSendAsync()
        {
            await _arrived.WaitAsync(TimeSpan.FromSeconds(10));
            lock (_gate) return _calls.Dequeue();
        }
    }
}
