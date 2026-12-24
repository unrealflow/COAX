using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Acp;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 进程级专用字节读数：并行用例的分配会串进 before/after 差值，本组独占运行。
/// </summary>
[CollectionDefinition("hibernation-serial", DisableParallelization = true)]
public sealed class HibernationSerialCollection
{
}

/// <summary>
/// F7: hibernation releases the transcript (no second copy on disk), wake reloads the tail page
/// from the Grok source file, restores the draft, and the release shows up as a managed-heap drop.
/// </summary>
[Collection("hibernation-serial")]
public sealed class HibernationTests
{
    [Fact]
    public void Release_DropsRows_AndWakeMarksRestored()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-1",
            Session = null!,
        };
        runtime.Rows.Add(new UserRow("问题"));
        runtime.Rows.Add(new AssistantRow("回答"));

        runtime.ReleaseTranscriptForHibernation();

        Assert.True(runtime.HibernationReleased);
        Assert.Equal(2, runtime.HibernationReleasedRows);
        Assert.Empty(runtime.Rows);

        runtime.MarkTranscriptRestored();
        Assert.False(runtime.HibernationReleased);
    }

    /// <summary>
    /// F7 验收：释放后行集合为空、托管堆下降（约 9.8 MB 正文）。历史只有源文件一份，
    /// 释放不再等待额外写入，也不落第二份正文。
    /// </summary>
    [Fact]
    public void Release_DropsHeapWithoutArchive()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-heap",
            Session = null!,
        };
        // 驻留一段真实体量的正文：正文驻留托管堆，释放后才能看到托管堆下降。
        var line = new string('x', 8 * 1024);
        for (var i = 0; i < 1200; i++) runtime.Rows.Add(new AssistantRow($"{i:D4} {line}"));
        Assert.True(runtime.Rows.Count >= 1200);

        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        var privateBefore = MemoryGuard.PrivateMb;
        var service = new HibernationService();
        service.Enter("hib-heap", "draft");
        runtime.ReleaseTranscriptForHibernation();
        Assert.Empty(runtime.Rows);

        for (var i = 0; i < 3; i++)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        var heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        Console.WriteLine($"F7 privateMb={privateBefore}->{MemoryGuard.PrivateMb} " +
                          $"heapMb={heapBefore / (1024 * 1024)}->{heapAfter / (1024 * 1024)}");
        Assert.True(heapBefore - heapAfter >= 6 * 1024 * 1024,
            $"managed heap must drop: before={heapBefore} after={heapAfter}");
        service.Wake();
    }

    /// <summary>
    /// F7 验收：真实源文件（updates.jsonl）重载 400 行。唤醒走 C-23 的
    /// <see cref="MainWindowViewModel.WakeHibernatedAsync"/> + <see cref="SessionStreamViewModel.LoadEarlierForAsync"/>，
    /// 从源文件尾部重读被释放的那一页并放回草稿。全程不落第二份正文。
    /// </summary>
    [Fact]
    public async Task WakeFromHibernation_ReloadsFromTranscriptSource()
    {
        var home = Path.Combine(Path.GetTempPath(), "coax-hib-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(Path.GetTempPath(), "coax-hib-ws");
        var sessionId = Guid.NewGuid().ToString();
        var sessionDir = Path.Combine(home, ".grok", "sessions",
            GrokSessionDisk.GrokEncodeDirName(cwd), sessionId);
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = cwd },
            ["session_summary"] = "hibernation",
            ["updated_at"] = "2026-12-12T00:00:00Z",
            ["num_chat_messages"] = 420,
        }.ToJsonString());
        WriteUpdates(Path.Combine(sessionDir, "updates.jsonl"), sessionId, turns: 210);

        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = home;
        try
        {
            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "hib-source",
                Session = null!,
            };
            var host = new TranscriptTestHost { ActiveSession = runtime };
            var stream = new SessionStreamViewModel(host);
            runtime.Transcript = GrokTranscriptLog.Open(sessionId, cwd);
            Assert.NotNull(runtime.Transcript);
            await runtime.Transcript!.IndexReady;

            // 首屏：从源文件尾部读一页（与产品载入同一条 Reveal 路径）。
            runtime.TranscriptCursor = runtime.Transcript.Length;
            await stream.LoadEarlierCommand.ExecuteAsync(null);
            var rows = runtime.Rows.Count;
            Assert.Equal(SessionRuntime.MaxRows, rows);
            Assert.True(runtime.Rows.All(r => r.FromTranscript));
            await runtime.Transcript.EnsureIndexedAsync();

            // 释放前留档：目录文件集合 + 源文件哈希 + 逐行内容。
            var filesBefore = SnapshotFiles(sessionDir);
            var sourceHash = HashFile(Path.Combine(sessionDir, "updates.jsonl"));
            var rowsBefore = SnapshotRows(runtime);

            var service = new HibernationService();
            var hibernate = await MainWindowViewModel.HibernateRuntimesAsync(
                service, sessionId, "draft from hibernation", [runtime],
                stream.ForgetDisplaySnapshot, _ => Task.FromResult(MemoryGuard.PrivateMb));
            var snapshot = hibernate.Snapshot;
            Assert.Equal(rows, runtime.HibernationReleasedRows);
            Assert.Equal(rows, hibernate.ReleasedRows);
            Assert.Empty(runtime.Rows);
            Assert.True(snapshot.PrivateMb >= 0);
            Assert.True(service.IsHibernating);

            // 释放不落第二份正文：目录文件集合与源文件字节不变（仅允许既有 sidecar 原样保留）。
            Assert.Equal(filesBefore, SnapshotFiles(sessionDir));
            Assert.Equal(sourceHash, HashFile(Path.Combine(sessionDir, "updates.jsonl")));

            // 唤醒：与 WakeFromHibernationCommand 共用 WakeHibernatedAsync + 按会话重载。
            var applied = "";
            var pendingDrafts = new Dictionary<string, string>();
            var wake = await MainWindowViewModel.WakeHibernatedAsync(new MainWindowViewModel.HibernationWakeContext
            {
                Service = service,
                FindSession = id => id == sessionId ? runtime : null,
                RestoreSession = async rt =>
                {
                    Assert.True(rt.HibernationReleased);
                    await rt.EnsureTranscriptRestoredAsync(async () =>
                    {
                        if (!await stream.LoadEarlierForAsync(rt))
                            throw new InvalidOperationException("会话档案未返回可恢复的行");
                    });
                    Assert.False(rt.HibernationReleased);
                },
                ActiveSession = () => runtime,
                CurrentInput = () => "",
                ApplyInput = draft => applied = draft,
                StorePendingDraft = (rt, draft) => pendingDrafts[rt.SessionKey] = draft,
                SetHibernating = _ => { },
            });

            Assert.True(wake.Succeeded, wake.Error);
            Assert.Equal("draft from hibernation", applied);
            Assert.Empty(pendingDrafts);
            Assert.Equal(SessionRuntime.MaxRows, runtime.Rows.Count);
            Assert.True(runtime.Rows.All(r => r.FromTranscript));
            Assert.False(runtime.HibernationReleased);
            Assert.False(service.IsHibernating);
            Assert.Null(service.LastSnapshot);

            // 唤醒同样不新增正文副本，源文件字节不变；行内容与释放前逐行一致。
            Assert.Equal(filesBefore, SnapshotFiles(sessionDir));
            Assert.Equal(sourceHash, HashFile(Path.Combine(sessionDir, "updates.jsonl")));
            Assert.Equal(rowsBefore, SnapshotRows(runtime));
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    /// <summary>C-23：休眠释放所有驻留工作区（不同工作区、同名 LocalId）的会话行。</summary>
    [Fact]
    public async Task Hibernate_Releases_All_Resident_Workspaces()
    {
        var ui = new SynchronousUiDispatcher();
        var wsA = new WorkspaceState { Cwd = "C:\\ws-a", WorkspaceId = "ws-a", Automation = null!, Vpn = null! };
        var wsB = new WorkspaceState { Cwd = "C:\\ws-b", WorkspaceId = "ws-b", Automation = null!, Vpn = null! };
        var rtA = new SessionRuntime(ui) { LocalId = "session-1", Session = null!, Workspace = wsA };
        var rtB = new SessionRuntime(ui) { LocalId = "session-1", Session = null!, Workspace = wsB };
        wsA.Sessions.Add(rtA);
        wsB.Sessions.Add(rtB);
        rtA.Rows.Add(new UserRow("A 的问题"));
        rtA.Rows.Add(new AssistantRow("A 的回答"));
        rtB.Rows.Add(new UserRow("B 的问题"));
        var forgotten = new List<SessionRuntime>();
        var runtimes = new[] { wsA, wsB }.SelectMany(state => state.Sessions).ToList();
        var service = new HibernationService();

        var outcome = await MainWindowViewModel.HibernateRuntimesAsync(
            service, rtA.SessionId, "draft", runtimes,
            runtime => forgotten.Add(runtime),
            _ => Task.FromResult(MemoryGuard.PrivateMb));

        Assert.True(rtA.HibernationReleased);
        Assert.True(rtB.HibernationReleased);
        Assert.Empty(rtA.Rows);
        Assert.Empty(rtB.Rows);
        Assert.Equal(3, outcome.ReleasedRows);
        Assert.Equal(2, outcome.Snapshot.ReleasedSessionKeys.Count);
        Assert.Contains(rtA.SessionKey, outcome.Snapshot.ReleasedSessionKeys);
        Assert.Contains(rtB.SessionKey, outcome.Snapshot.ReleasedSessionKeys);
        Assert.Equal(2, forgotten.Count);
        Assert.NotEqual(rtA.SessionKey, rtB.SessionKey);
    }

    /// <summary>C-23：释放完成后等待 MemoryGuard 收尾再采样；超时保留收尾前读数并标记未完成。</summary>
    [Fact]
    public async Task Hibernate_Samples_PrivateMb_After_FinishCollect()
    {
        var ui = new SynchronousUiDispatcher();
        var runtime = new SessionRuntime(ui) { LocalId = "hib-sample", Session = null! };
        runtime.Rows.Add(new AssistantRow("正文"));
        var service = new HibernationService();
        var releasedBeforeCollect = false;
        var outcome = await MainWindowViewModel.HibernateRuntimesAsync(
            service, null, "draft", [runtime], _ => { },
            _ =>
            {
                releasedBeforeCollect = runtime.HibernationReleased && runtime.Rows.Count == 0;
                return Task.FromResult(77L);
            });

        Assert.True(releasedBeforeCollect);
        Assert.True(outcome.FinishCollectCompleted);
        Assert.Equal(77L, outcome.AfterMb);
        Assert.Equal(1, outcome.ReleasedRows);
        Assert.Equal(runtime.SessionKey, Assert.Single(outcome.Snapshot.ReleasedSessionKeys));
        service.CompleteWake();

        var timeoutRuntime = new SessionRuntime(ui) { LocalId = "hib-timeout", Session = null! };
        timeoutRuntime.Rows.Add(new AssistantRow("正文"));
        var timeoutService = new HibernationService();
        var timeouts = await MainWindowViewModel.HibernateRuntimesAsync(
            timeoutService, null, "draft", [timeoutRuntime], _ => { },
            _ => Task.FromException<long>(new TimeoutException("收尾超时")));
        Assert.False(timeouts.FinishCollectCompleted);
        Assert.True(timeouts.AfterMb >= 0);
        Assert.Equal(1, timeouts.ReleasedRows);
        Assert.True(timeoutRuntime.HibernationReleased);
        timeoutService.CompleteWake();

        // 收尾完成信号：worker 完成这一代后兑现等待者并返回收尾后读数。
        var wait = MemoryGuard.RequestFinishCollectAsync(5_000);
        MemoryGuard.ServicePendingForTest();
        var afterMb = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(afterMb >= 0);
    }

    /// <summary>C-23：唤醒等待期间切到别的会话，草稿只挂起到目标自己，绝不落到别的会话输入框。</summary>
    [Fact]
    public async Task Wake_Applies_Draft_Only_To_Snapshot_Session()
    {
        var ui = new SynchronousUiDispatcher();
        var target = new SessionRuntime(ui) { LocalId = "session-1", Session = null! };
        target.SetSessionId("sid-target");
        var other = new SessionRuntime(ui) { LocalId = "session-1", Session = null! };
        other.SetSessionId("sid-other");
        var service = new HibernationService();
        service.Enter(target.SessionId, "只属于目标", [target.SessionKey]);
        var active = target;
        var applied = new List<string>();
        var pending = new Dictionary<string, string>();
        var hibernatingValues = new List<bool>();
        var outcome = await MainWindowViewModel.WakeHibernatedAsync(new MainWindowViewModel.HibernationWakeContext
        {
            Service = service,
            FindSession = id => id == target.SessionId ? target : null,
            RestoreSession = _ =>
            {
                // 重载等待期间用户切到另一会话。
                active = other;
                return Task.CompletedTask;
            },
            ActiveSession = () => active,
            CurrentInput = () => "",
            ApplyInput = draft => applied.Add(draft),
            StorePendingDraft = (runtime, draft) => pending[runtime.SessionKey] = draft,
            SetHibernating = value => hibernatingValues.Add(value),
        });

        Assert.True(outcome.Succeeded, outcome.Error);
        Assert.Empty(applied);
        Assert.Equal("只属于目标", Assert.Single(pending.Values));
        Assert.True(pending.ContainsKey(target.SessionKey));
        Assert.False(pending.ContainsKey(other.SessionKey));
        Assert.Equal("", other.DraftText);
        Assert.Equal(new[] { false }, hibernatingValues);

        // 切回目标时补写：只写目标自己的草稿，后到的帧不覆盖已有内容。
        Assert.True(HibernationDraftRouting.ApplyPending(target, pending));
        Assert.Equal("只属于目标", target.DraftText);
        Assert.Equal("", other.DraftText);
        Assert.False(HibernationDraftRouting.ApplyPending(target, pending));

        // 目标仍在前台且输入框为空：唤醒时直接写回目标输入框。
        var direct = new SessionRuntime(ui) { LocalId = "direct", Session = null! };
        direct.SetSessionId("sid-direct");
        var directService = new HibernationService();
        directService.Enter(direct.SessionId, "直接写回", [direct.SessionKey]);
        var directApplied = "";
        var directPending = new Dictionary<string, string>();
        var directOutcome = await MainWindowViewModel.WakeHibernatedAsync(new MainWindowViewModel.HibernationWakeContext
        {
            Service = directService,
            FindSession = id => id == direct.SessionId ? direct : null,
            RestoreSession = _ => Task.CompletedTask,
            ActiveSession = () => direct,
            CurrentInput = () => "",
            ApplyInput = draft => directApplied = draft,
            StorePendingDraft = (runtime, draft) => directPending[runtime.SessionKey] = draft,
            SetHibernating = _ => { },
        });
        Assert.True(directOutcome.Succeeded, directOutcome.Error);
        Assert.Equal("直接写回", directApplied);
        Assert.Empty(directPending);
    }

    /// <summary>C-23：注入重载失败 → Hibernating 复位、快照与 HibernationReleased 保留，可再次唤醒成功。</summary>
    [Fact]
    public async Task Wake_Reload_Failure_Resets_Hibernating_And_Allows_Retry()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "coax-hib-fail-ws");
        var home = CreateTranscriptHome("coax-hib-fail-", cwd, out var sessionId);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = home;
        try
        {
            var ui = new SynchronousUiDispatcher();
            var runtime = new SessionRuntime(ui)
            {
                LocalId = "hib-retry",
                Session = null!,
            };
            runtime.SetSessionId(sessionId);
            runtime.Transcript = GrokTranscriptLog.Open(sessionId, cwd);
            Assert.NotNull(runtime.Transcript);
            await runtime.Transcript!.IndexReady;
            runtime.TranscriptCursor = runtime.Transcript.Length;
            runtime.Rows.Add(new AssistantRow("旧行"));
            var service = new HibernationService();
            await MainWindowViewModel.HibernateRuntimesAsync(
                service, runtime.SessionId, "draft", [runtime], _ => { },
                _ => Task.FromResult(MemoryGuard.PrivateMb));
            Assert.True(runtime.HibernationReleased);
            Assert.True(service.IsHibernating);

            var hibernating = true;
            var attempts = 0;
            MainWindowViewModel.HibernationWakeContext NewContext() => new()
            {
                Service = service,
                FindSession = id => id == sessionId ? runtime : null,
                RestoreSession = async rt =>
                {
                    attempts++;
                    await rt.EnsureTranscriptRestoredAsync(() =>
                    {
                        if (attempts == 1) return Task.FromException(new InvalidOperationException("注入重载失败"));
                        return Task.CompletedTask;
                    });
                },
                ActiveSession = () => runtime,
                CurrentInput = () => "",
                ApplyInput = _ => { },
                StorePendingDraft = (_, _) => { },
                SetHibernating = value => hibernating = value,
            };

            var failed = await MainWindowViewModel.WakeHibernatedAsync(NewContext());
            Assert.False(failed.Succeeded);
            Assert.False(hibernating);
            Assert.True(runtime.HibernationReleased);
            Assert.NotNull(service.LastSnapshot);
            Assert.Equal("draft", service.LastSnapshot!.Draft);
            Assert.Contains("注入重载失败", failed.Error);
            Assert.Equal(1, attempts);

            var retried = await MainWindowViewModel.WakeHibernatedAsync(NewContext());
            Assert.True(retried.Succeeded, retried.Error);
            Assert.False(hibernating);
            Assert.False(runtime.HibernationReleased);
            Assert.Null(service.LastSnapshot);
            Assert.Equal(2, attempts);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    /// <summary>C-23：只有在重载任务成功后 MarkTranscriptRestored；失败保留释放标记供重试。</summary>
    [Fact]
    public async Task Wake_Marks_Restored_Only_After_Successful_Reload()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "coax-hib-mark-ws");
        var home = CreateTranscriptHome("coax-hib-mark-", cwd, out var sessionId);
        var previous = GrokSessionDisk.HomeOverride;
        GrokSessionDisk.HomeOverride = home;
        try
        {
            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "hib-mark",
                Session = null!,
            };
            runtime.SetSessionId(sessionId);
            runtime.Transcript = GrokTranscriptLog.Open(sessionId, cwd);
            Assert.NotNull(runtime.Transcript);
            await runtime.Transcript!.IndexReady;
            runtime.TranscriptCursor = runtime.Transcript.Length;
            runtime.Rows.Add(new AssistantRow("旧行"));
            runtime.ReleaseTranscriptForHibernation();
            Assert.True(runtime.HibernationReleased);

            var releasedDuringReload = false;
            await runtime.EnsureTranscriptRestoredAsync(() =>
            {
                releasedDuringReload = runtime.HibernationReleased;
                runtime.Rows.Add(new AssistantRow("重载行"));
                return Task.CompletedTask;
            });
            Assert.True(releasedDuringReload, "重载完成前 HibernationReleased 必须保持 true");
            Assert.False(runtime.HibernationReleased);
            Assert.Single(runtime.Rows);

            runtime.Rows.Add(new AssistantRow("旧行2"));
            runtime.ReleaseTranscriptForHibernation();
            Assert.True(runtime.HibernationReleased);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runtime.EnsureTranscriptRestoredAsync(() => Task.FromException(new InvalidOperationException("失败"))));
            Assert.True(runtime.HibernationReleased);
        }
        finally
        {
            GrokSessionDisk.HomeOverride = previous;
            try { Directory.Delete(home, recursive: true); } catch (Exception) { /* 测试清理 */ }
        }
    }

    /// <summary>C-23：迟到的释放投递回调带代次校验，不得清掉已经重载回来的行。</summary>
    [Fact]
    public void Late_Release_Callback_Does_Not_Clear_Reloaded_Rows()
    {
        var ui = new ManualUiDispatcher();
        var runtime = new SessionRuntime(ui) { LocalId = "hib-late", Session = null! };
        runtime.Rows.Add(new AssistantRow("旧行"));
        runtime.ReleaseTranscriptForHibernation();
        Assert.True(runtime.HibernationReleased);
        Assert.Single(ui.Posted);

        // 重载结果已回来：代次递增后旧回调应失效。
        runtime.Rows.Clear();
        runtime.Rows.Add(new AssistantRow("重载行"));
        runtime.MarkTranscriptRestored();
        while (ui.Posted.Count > 0) ui.Posted.Dequeue()();
        Assert.False(runtime.HibernationReleased);
        Assert.Single(runtime.Rows);
        Assert.Equal("重载行", Assert.IsType<AssistantRow>(runtime.Rows[0]).Text);

        // 对照：没有 MarkTranscriptRestored 时，投递回调按原语义清空行集合。
        var controlUi = new ManualUiDispatcher();
        var control = new SessionRuntime(controlUi) { LocalId = "hib-late-control", Session = null! };
        control.Rows.Add(new AssistantRow("旧行"));
        control.ReleaseTranscriptForHibernation();
        while (controlUi.Posted.Count > 0) controlUi.Posted.Dequeue()();
        Assert.Empty(control.Rows);
    }

    /// <summary>C-23：休眠状态与代次收敛到实例，多窗口之间互不串扰。</summary>
    [Fact]
    public void Hibernation_State_Is_Per_Instance()
    {
        var a = new HibernationService();
        var b = new HibernationService();
        Assert.False(a.IsHibernating);
        Assert.Null(a.LastSnapshot);

        var snapA1 = a.Enter("sid-a1", "draft-a1", ["key-a1"]);
        var snapA2 = a.Enter("sid-a2", "draft-a2", ["key-a2"]);
        Assert.Equal(snapA1.Generation + 1, snapA2.Generation);
        Assert.True(a.IsHibernating);
        Assert.False(b.IsHibernating);
        Assert.Null(b.LastSnapshot);

        var snapB = b.Enter("sid-b", "draft-b", ["key-b"]);
        Assert.Equal(snapA1.Generation, snapB.Generation);
        Assert.Equal("sid-b", b.LastSnapshot!.ActiveSessionId);

        var wokenA = a.Wake();
        Assert.NotNull(wokenA);
        Assert.Equal("sid-a2", wokenA!.ActiveSessionId);
        Assert.False(a.IsHibernating);
        Assert.True(b.IsHibernating);

        // 代次不匹配的 CompleteWake 不清掉新一轮休眠现场。
        b.CompleteWake(snapA2.Generation);
        Assert.NotNull(b.LastSnapshot);
        b.CompleteWake(snapB.Generation);
        Assert.Null(b.LastSnapshot);
        Assert.False(b.IsHibernating);

        // 唤醒清掉休眠态但保留现场直到 CompleteWake（失败重试路径）。
        var c = new HibernationService();
        c.Enter("sid-c", "draft-c", []);
        Assert.NotNull(c.Wake());
        Assert.NotNull(c.LastSnapshot);
        Assert.False(c.IsHibernating);
    }
    /// <summary>建一个最小 Grok 会话档案目录（1 个回合），供休眠重载失败 / 标记用例打开 Transcript。</summary>
    private static string CreateTranscriptHome(string prefix, string cwd, out string sessionId)
    {
        var home = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        sessionId = Guid.NewGuid().ToString();
        var sessionDir = Path.Combine(home, ".grok", "sessions",
            GrokSessionDisk.GrokEncodeDirName(cwd), sessionId);
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, "summary.json"), new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["cwd"] = cwd },
            ["session_summary"] = "hibernation",
            ["updated_at"] = "2026-12-12T00:00:00Z",
            ["num_chat_messages"] = 2,
        }.ToJsonString());
        WriteUpdates(Path.Combine(sessionDir, "updates.jsonl"), sessionId, turns: 1);
        return home;
    }

    /// <summary>手动排空的 UI 调度器：CheckAccess 恒为 false，Post 排队等测试显式执行。</summary>
    private sealed class ManualUiDispatcher : IUiDispatcher
    {
        public Queue<Action> Posted { get; } = new();
        public bool CheckAccess() => false;
        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) => Posted.Enqueue(action);
        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }
        public Task InvokeAsync(Func<Task> action, UiDispatchPriority priority = UiDispatchPriority.Normal) => action();
        public Task<T> InvokeAsync<T>(Func<T> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            Task.FromResult(action());
        public Task<T> InvokeAsync<T>(Func<Task<T>> action, UiDispatchPriority priority = UiDispatchPriority.Normal) =>
            action();
    }
    /// <summary>会话目录下每个文件的相对路径 + 内容哈希（证明没有新增正文副本）。</summary>
    private static Dictionary<string, string> SnapshotFiles(string sessionDir) =>
        Directory.GetFiles(sessionDir, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(sessionDir, path), HashFile(path)))
            .OrderBy(pair => pair.Item1, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal);

    private static string HashFile(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>逐行身份 / 顺序 / 正文快照：唤醒后必须与释放前完全一致。</summary>
    private static List<string> SnapshotRows(SessionRuntime runtime) =>
        runtime.Rows.Select(row => row switch
        {
            UserRow user => $"user:{user.Text}",
            AssistantRow assistant => $"assistant:{assistant.Text}",
            ThoughtRow thought => $"thought:{thought.Text}",
            _ => row.GetType().Name,
        }).ToList();

    /// <summary>写 420 条会话更新（user / agent 交替）：每两行一条消息，正文合计留在 LiveChars 预算内。</summary>
    private static void WriteUpdates(string path, string sessionId, int turns)
    {
        var text = new string('h', 2100);
        var sb = new StringBuilder();
        for (var i = 0; i < turns; i++)
        {
            Emit(sb, sessionId, new JsonObject
            {
                ["sessionUpdate"] = "user_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"{i:D3} {text}" },
            });
            Emit(sb, sessionId, new JsonObject
            {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"{i:D3} {text}" },
            });
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void Emit(StringBuilder sb, string sessionId, JsonObject update) =>
        sb.Append(new JsonObject
        {
            ["timestamp"] = 1,
            ["method"] = "session/update",
            ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = update },
        }.ToJsonString()).Append('\n');
}
