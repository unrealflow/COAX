using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Coax.Desktop.Services;

/// <summary>一次回合快照的结果。</summary>
public sealed record TurnSnapshotResult(bool Recorded, string Commit, string Ref, string Tree, string Note)
{
    /// <summary>本轮的写前基线（发送时拍的 base；回退时是上一轮 end）。台账从这里取。</summary>
    public string PrevCommit { get; init; } = "";

    /// <summary>base 抓取失败、退回上一轮 end 作基线。</summary>
    public bool BaselineFallback { get; init; }

    public static TurnSnapshotResult Skipped(string note, string tree = "") =>
        new(false, "", "", tree, note);
}

/// <summary>
/// 发送时拍下的基线：回合结束用它算 base→end。TurnId / Stamp / Sequence 与 end ref 共用，
/// 保证同一轮的两条 ref 能被列表配对。
/// </summary>
public sealed record TurnBaseline(
    bool Recorded, string TurnId, string BaseCommit, string BaseRef, string Stamp, int Sequence, string Tree,
    string Note)
{
    public static TurnBaseline Skipped(string turnId, string note) =>
        new(false, turnId, "", "", "", 0, "", note);
}

/// <summary>
/// 每轮用户输入的工作区快照（需求 3）。使用独立 <c>GIT_DIR</c> 的影子仓库：
/// 真实仓库的 refs / index / objects 一律不写；每条记录是一个无父提交，
/// 删除过期 ref 后 <c>gc --prune=now</c> 能真正回收对象。
/// 目录：<c>%LOCALAPPDATA%\Coax\turn-history\&lt;workspace-hash&gt;\</c>。
/// 只在 Git 工作区启用；只记录文本文件；单文件上限 5 MB。
/// </summary>
public sealed class TurnHistoryService : IDisposable
{
    private const int GitTimeoutMs = 120_000;

    /// <summary>发送时基线捕获上限（ms）：超时降级 Skipped，避免发送链路被 git 子进程长时间挡住。</summary>
    private const int BaselineTimeoutMs = 1_200;

    /// <summary>单步超过该值写日志（ms）。</summary>
    private const int SlowStepMs = 200;

    /// <summary>基线超时 / 失败后的冷却时长（ms）：冷却期内直接跳过基线，避免每次发送都等满超时。</summary>
    private const int BaselineCooldownMs = 60_000;

    /// <summary>回合结束后的延迟清理上限（ms），避免清理长时间独占 _gate。</summary>
    private const int CleanupTimeoutMs = 1_200;

    /// <summary>回合结束拍快照等待 _gate 的上限（ms），超时降级 Skipped。</summary>
    private const int EndTurnGateTimeoutMs = 1_200;

    /// <summary>回合结束拍快照后段（取得 _gate 后）统一预算（ms）：5s 覆盖慢仓 status / add；测试可覆盖。</summary>
    private const int EndTurnWorkTimeoutMs = 5_000;

    /// <summary>冷却 / 失败日志节流间隔（ms）：首次之后每 30s 最多一行。</summary>
    private const int CooldownLogIntervalMs = 30_000;

    /// <summary>延后清理失败后的退避（ms）：下次回合结束再重试。</summary>
    private const int DeferredCleanupRetryMs = 5_000;

    /// <summary>单文件上限：超过它的文件不进影子仓库。</summary>
    public const long MaxTextBytes = 5L * 1024 * 1024;

    /// <summary>文本嗅探窗口：前 8 KB 出现 NUL 即按二进制处理。</summary>
    private const int SniffBytes = 8 * 1024;

    private const int AddBatchSize = 128;

    private readonly string _cwd;
    private readonly Action<string> _log;
    private readonly string _root;
    private readonly string _gitDir;
    private readonly string _gitIndex;
    private readonly string _metaDir;
    private readonly string _statePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _deferredCleanupLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;
    private Timer? _cleanupTimer;
    private bool _started;
    private int _deferredCleanupStarted;
    private long _deferredCleanupRetryAt;
    private long _cooldownSkipLogAt;
    private long _cooldownFailLogAt;
    private bool _repoVerified;
    private int _cleanupRuns;
    private int _deferredCleanupAttempts;
    private Task? _deferredCleanupTask;
    private long _baselineCooldownUntil;
    private int _cooldownRetryNotice;
    private int _gitDelayOnceMs;
    private bool? _gitWorkspace;
    private RealRepo? _realRepo;
    private bool _realRepoResolved;

    public TurnHistoryService(string cwd, Action<string> log)
    {
        _cwd = Path.GetFullPath(cwd);
        _log = log;
        _root = RootFor(_cwd);
        _gitDir = Path.Combine(_root, "shadow.git");
        _gitIndex = Path.Combine(_root, "shadow.index");
        _metaDir = Path.Combine(_root, "meta");
        _statePath = Path.Combine(_root, "state.json");
    }

    /// <summary>
    /// 工作区的影子仓库根目录。自动化脚本拿到的是与 <see cref="TurnHistoryService"/> 完全相同的路径，
    /// 调用方不要另抄 <see cref="WorkspaceKey"/> 的哈希算法。
    /// </summary>
    public static string RootFor(string cwd) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Coax", "turn-history", WorkspaceKey(Path.GetFullPath(cwd)));

    public string Root => _root;

    /// <summary>保留小时数（默认 72 小时 = 3 天）。</summary>
    public int RetentionHours { get; set; } = 72;

    /// <summary>暂停记录：暂停后回合结束不扫描工作区，已有记录仍可查看与恢复。</summary>
    public bool Paused { get; set; }

    /// <summary>测试缝：覆盖基线超时上限（ms）。</summary>
    internal int? BaselineTimeoutOverrideMs { get; set; }

    /// <summary>测试缝：覆盖基线失败后的冷却时长（ms）。</summary>
    internal int? BaselineCooldownOverrideMs { get; set; }

    /// <summary>测试缝：下一次 git 子进程前注入延时（ms，一次有效）。</summary>
    internal int GitDelayOnceMs
    {
        get => Volatile.Read(ref _gitDelayOnceMs);
        set => Volatile.Write(ref _gitDelayOnceMs, value);
    }

    /// <summary>测试缝：覆盖回合结束快照后段预算（ms）。</summary>
    internal int? EndTurnWorkTimeoutOverrideMs { get; set; }

    /// <summary>测试缝：覆盖清理超时上限（ms）。</summary>
    internal int? CleanupTimeoutOverrideMs { get; set; }

    /// <summary>测试缝：覆盖延后清理失败后的退避时长（ms）。</summary>
    internal int? DeferredCleanupRetryOverrideMs { get; set; }

    /// <summary>测试缝：覆盖冷却日志节流间隔（ms）。</summary>
    internal int? CooldownLogIntervalOverrideMs { get; set; }

    /// <summary>测试缝：拦截 git 子进程；返回 null 时走真实进程。</summary>
    internal Func<string[], CancellationToken, Task<GitRun?>>? GitRunnerOverride { get; set; }

    /// <summary>测试缝：覆盖 git 子进程超时上限（ms）。</summary>
    internal int? GitTimeoutOverrideMs { get; set; }

    /// <summary>测试缝：真实仓库根探测是否已成功缓存。</summary>
    internal bool RealRepoResolvedForTest => _realRepoResolved;

    /// <summary>测试缝：影子仓库是否已通过校验并缓存。</summary>
    internal bool RepoVerifiedForTest => _repoVerified;

    /// <summary>测试缝：直接触发延后清理入口，验证原子性。</summary>
    internal void TriggerDeferredCleanupForTest() => TriggerDeferredCleanup();

    /// <summary>测试缝：跑一次真实子进程路径（不经过 GitRunnerOverride）。</summary>
    internal Task<GitRun> RunGitProcessForTestAsync(ProcessStartInfo info, CancellationToken ct) =>
        RunGitProcessAsync(info, ct);

    /// <summary>测试缝：跑一次字节输出子进程路径。</summary>
    internal Task<byte[]?> RunGitBytesProcessForTestAsync(ProcessStartInfo info, CancellationToken ct) =>
        RunGitBytesProcessAsync(info, ct);

    /// <summary>测试缝：基线是否处于冷却期。</summary>
    internal bool InBaselineCooldownForTest =>
        Environment.TickCount64 < Volatile.Read(ref _baselineCooldownUntil);

    /// <summary>测试缝：延后清理被触发的次数。</summary>
    internal int DeferredCleanupAttemptsForTest => Volatile.Read(ref _deferredCleanupAttempts);

    /// <summary>测试缝：延后清理任务（等待完成用）。</summary>
    internal Task? DeferredCleanupTaskForTest => Volatile.Read(ref _deferredCleanupTask);

    /// <summary>测试缝：清理执行次数。</summary>
    internal int CleanupRunsForTest => Volatile.Read(ref _cleanupRuns);

    /// <summary>测试缝：固定时间戳（用于同秒 ref 冲突测试）。</summary>
    internal DateTime? FixedUtcNowForTest { get; set; }

    /// <summary>
    /// 启动后每 6 小时清理一次；失败只写日志。非 Git 工作区不建目录。
    /// 首次清理延后到首次回合结束之后（见 TriggerDeferredCleanup）；未调用 Start 时两种清理都不启用。
    /// </summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _cleanupTimer = new Timer(_ => _ = Task.Run(async () =>
        {
            try { await CleanupAsync(_disposeCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* 退出取消 */ }
            catch (Exception ex) { _log($"回合快照清理失败：{ex.Message}"); }
        }), null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cleanupTimer?.Dispose();
        _cleanupTimer = null;
        _started = false;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { /* 已释放 */ }
        var task = Volatile.Read(ref _deferredCleanupTask);
        if (task is not null)
        {
            try { task.Wait(TimeSpan.FromSeconds(2)); }
            catch (Exception) { /* 退出期有限等待，超时留给进程回收 */ }
        }
    }

    /// <summary>
    /// 用户发送时拍基线：扫描工作区 → 写 tree → 无父提交 → <c>refs/turns/&lt;utc&gt;-&lt;seq&gt;-base</c>。
    /// 必须早于 agent 第一次写盘；tree 与上一轮相同时复用上一提交，只新增 base ref。
    /// </summary>
    public async Task<TurnBaseline> CaptureBaselineAsync(string message, string turnId, string model,
        CancellationToken ct = default)
    {
        var timeoutMs = BaselineTimeoutOverrideMs ?? BaselineTimeoutMs;
        var cooldownMs = BaselineCooldownOverrideMs ?? BaselineCooldownMs;
        var logIntervalMs = CooldownLogIntervalOverrideMs ?? CooldownLogIntervalMs;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        var token = deadline.Token;
        var totalClock = Stopwatch.StartNew();

        bool CooldownLogDue(bool failure)
        {
            bool Due(ref long lastAt)
            {
                var now = Environment.TickCount64;
                while (true)
                {
                    var prev = Volatile.Read(ref lastAt);
                    if (prev > 0 && now - prev < logIntervalMs) return false;
                    if (Interlocked.CompareExchange(ref lastAt, now, prev) == prev) return true;
                }
            }
            return failure ? Due(ref _cooldownFailLogAt) : Due(ref _cooldownSkipLogAt);
        }

        TurnBaseline Fail(string note, string? timeoutDetail = null)
        {
            Volatile.Write(ref _baselineCooldownUntil, Environment.TickCount64 + cooldownMs);
            Volatile.Write(ref _cooldownRetryNotice, 1);
            // 超时与失败合并一行；冷却日志节流到首次 / 每 30s 一行，避免每次发送刷屏。
            if (CooldownLogDue(true))
            {
                var detail = timeoutDetail is null ? "" : timeoutDetail + "；";
                _log($"回合基线失败，冷却 {cooldownMs}ms：{detail}{note}");
            }
            return TurnBaseline.Skipped(turnId, note);
        }

        TurnBaseline TimedOut(string step)
        {
            var detail = $"Timed out (>{timeoutMs}ms, step {step}, {totalClock.ElapsedMilliseconds}ms elapsed)";
            return Fail($"Baseline timed out (>{timeoutMs}ms)", detail);
        }

        void ReportSlow(string step, long ms)
        {
            if (ms > SlowStepMs) _log($"回合基线慢步骤：{step} {ms}ms");
        }

        bool TimeoutHit() => deadline.IsCancellationRequested && !ct.IsCancellationRequested;

        try
        {
            if (Paused) return TurnBaseline.Skipped(turnId, "Turn snapshots paused");
            var cooldownUntil = Volatile.Read(ref _baselineCooldownUntil);
            if (cooldownUntil > 0)
            {
                var now = Environment.TickCount64;
                if (now < cooldownUntil)
                {
                    if (CooldownLogDue(false))
                        _log($"回合基线冷却中（剩余 {cooldownUntil - now}ms），跳过本轮基线");
                    return TurnBaseline.Skipped(turnId, "cooldown");
                }
                if (Interlocked.Exchange(ref _cooldownRetryNotice, 0) == 1)
                    _log("回合基线冷却结束，重试一次");
            }
            bool isRepo;
            try
            {
                isRepo = await IsGitWorkspaceAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (TimeoutHit())
            {
                return TimedOut("status-probe");
            }
            if (!isRepo)
            {
                if (TimeoutHit()) return TimedOut("status-probe");
                return TurnBaseline.Skipped(turnId, "Not a Git workspace");
            }

            var gateClock = Stopwatch.StartNew();
            try
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (TimeoutHit())
            {
                // 队列拥塞与 git 失败分开：写日志但不进冷却，避免一次排队把基线停 60s。
                _log($"回合基线跳过：等待快照队列超时（>{timeoutMs}ms，已用 {totalClock.ElapsedMilliseconds}ms）");
                return TurnBaseline.Skipped(turnId, $"Baseline timed out waiting for the snapshot queue (>{timeoutMs}ms)");
            }
            ReportSlow("gate", gateClock.ElapsedMilliseconds);
            try
            {
                if (!await EnsureRepositoryAsync(token).ConfigureAwait(false))
                    return Fail("Shadow repository unavailable");
                var state = ReadState();
                var snap = await BuildSnapshotAsync(state, token, ReportSlow).ConfigureAwait(false);
                if (TimeoutHit()) return TimedOut("snapshot");
                if (!snap.Ok) return Fail(snap.Note);

                var next = state with { Skipped = snap.Skipped };
                var tree = snap.Tree;
                var meta = new SnapshotMeta(snap.GitHead, snap.Statuses,
                    snap.Skipped.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());

                // tree 与 Git HEAD 都没变且上一提交仍存在：复用上一轮提交，避免每轮都产生同内容的空提交。
                var reuse = false;
                if (string.Equals(tree, state.LastTree, StringComparison.Ordinal) && state.LastCommit.Length > 0)
                {
                    var existsClock = Stopwatch.StartNew();
                    reuse = await CommitExistsAsync(state.LastCommit, token).ConfigureAwait(false) &&
                            string.Equals(ReadMeta(state.LastCommit).GitHead, snap.GitHead, StringComparison.Ordinal);
                    ReportSlow("commit-exists", existsClock.ElapsedMilliseconds);
                }
                string commit;
                if (reuse)
                {
                    commit = state.LastCommit;
                }
                else
                {
                    var commitClock = Stopwatch.StartNew();
                    var text = CommitMessage(message, turnId, model, "base", "");
                    var run = await GitAsync(token, "commit-tree", tree, "-m", text).ConfigureAwait(false);
                    commit = run.Out.Trim();
                    ReportSlow("commit-tree", commitClock.ElapsedMilliseconds);
                    if (TimeoutHit()) return TimedOut("commit-tree");
                    if (run.Code != 0 || run.OutputIncomplete || commit.Length == 0)
                        return Fail((run.OutputIncomplete ? "commit-tree output incomplete: " : "commit-tree failed: ") +
                                    FirstLine(run.Err));
                    WriteMeta(commit, meta);
                }

                var seq = state.Sequence + 1;
                var stamp = (FixedUtcNowForTest ?? DateTime.UtcNow).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
                var reference = $"refs/turns/{stamp}-{seq:D4}-base";
                var updateClock = Stopwatch.StartNew();
                var update = await GitAsync(token, "update-ref", reference, commit).ConfigureAwait(false);
                if (TimeoutHit()) return TimedOut("update-ref");
                if (update.Code != 0 || update.OutputIncomplete)
                {
                    ReportSlow("update-ref", updateClock.ElapsedMilliseconds);
                    return Fail((update.OutputIncomplete ? "update-ref output incomplete: " : "update-ref failed: ") +
                                FirstLine(update.Err));
                }

                var headUpdate = await GitAsync(token, "update-ref", "--no-deref", "HEAD", commit).ConfigureAwait(false);
                ReportSlow("update-ref", updateClock.ElapsedMilliseconds);
                if (TimeoutHit()) return TimedOut("update-ref");
                if (headUpdate.Code != 0 || headUpdate.OutputIncomplete)
                    return Fail((headUpdate.OutputIncomplete ? "update-ref HEAD output incomplete: " : "update-ref HEAD failed: ") +
                                FirstLine(headUpdate.Err));
                WriteState(next with { LastCommit = commit, LastTree = tree, Sequence = seq, LastTurnId = turnId });
                if (snap.SkippedNow > 0) _log($"回合快照跳过 {snap.SkippedNow} 个二进制 / 超大文件");
                return new TurnBaseline(true, turnId, commit, reference, stamp, seq, tree, "");
            }
            catch (OperationCanceledException) when (TimeoutHit())
            {
                return TimedOut("capture");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 外部取消不吞成冷却：向上传播。
                throw;
            }
            catch (Exception ex)
            {
                if (TimeoutHit()) return TimedOut("exception");
                return Fail(ex.Message);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (TimeoutHit())
        {
            return TimedOut("start");
        }
    }

    /// <summary>
    /// 首次回合结束后再跑一次启动清理，避开启动窗口与发送链路争抢 _gate。
    /// 需要先调用 <see cref="Start"/>；未调用时不启动延后清理（与 6 小时定时清理同一开关）。
    /// </summary>
    private void TriggerDeferredCleanup()
    {
        if (!_started || Volatile.Read(ref _disposed) != 0) return;
        lock (_deferredCleanupLock)
        {
            // 退避检查与抢占放在同一把锁里：避免读到旧退避后抢在失败复位前启动。
            if (Volatile.Read(ref _deferredCleanupStarted) != 0) return;
            if (Environment.TickCount64 < Volatile.Read(ref _deferredCleanupRetryAt)) return;
            Volatile.Write(ref _deferredCleanupStarted, 1);
        }
        Volatile.Write(ref _deferredCleanupTask, Task.Run(async () =>
        {
            Interlocked.Increment(ref _deferredCleanupAttempts);
            var ok = false;
            try { ok = await CleanupAsync(_disposeCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; /* 退出取消：不复位重试 */ }
            catch (Exception ex) { _log($"回合快照清理失败：{ex.Message}"); }
            if (ok) return;
            // 失败 / 超时复位并退避：下一次回合结束再重试；成功才永久置位。
            var retryMs = DeferredCleanupRetryOverrideMs ?? DeferredCleanupRetryMs;
            lock (_deferredCleanupLock)
            {
                Volatile.Write(ref _deferredCleanupRetryAt, Environment.TickCount64 + retryMs);
                Volatile.Write(ref _deferredCleanupStarted, 0);
            }
        }));
    }

    /// <summary>
    /// 回合完成：以发送时的 base 为起点拍 end，写 <c>refs/turns/&lt;utc&gt;-&lt;seq&gt;-end</c>。
    /// 与 base 相同则不产生新提交，end ref 直接指向 base；base 拿不到时回退到上一轮 end 并标记。
    /// </summary>
    public async Task<TurnSnapshotResult> EndTurnAsync(string message, string turnId, string model,
        TurnBaseline? baseline, Func<bool>? stillCurrent = null, CancellationToken ct = default)
    {
        try
        {
            return await EndTurnCoreAsync(message, turnId, model, baseline, stillCurrent, ct).ConfigureAwait(false);
        }
        finally
        {
            // 任何出口（Paused / 探测超时 / 抢 gate 失败 / 主流程）都触发一次延后清理。
            TriggerDeferredCleanup();
        }
    }

    private async Task<TurnSnapshotResult> EndTurnCoreAsync(string message, string turnId, string model,
        TurnBaseline? baseline, Func<bool>? stillCurrent, CancellationToken ct)
    {
        if (Paused) return TurnSnapshotResult.Skipped("Turn snapshots paused");
        using var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeDeadline.CancelAfter(EndTurnGateTimeoutMs);
        bool isRepo;
        try
        {
            isRepo = await IsGitWorkspaceAsync(probeDeadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log($"回合结束快照超时（>{EndTurnGateTimeoutMs}ms，步骤 status-probe）");
            return TurnSnapshotResult.Skipped($"Turn end timed out (>{EndTurnGateTimeoutMs}ms, probing the Git workspace)");
        }
        if (!isRepo)
        {
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            if (probeDeadline.IsCancellationRequested)
            {
                _log($"回合结束快照超时（>{EndTurnGateTimeoutMs}ms，步骤 status-probe）");
                return TurnSnapshotResult.Skipped($"Turn end timed out (>{EndTurnGateTimeoutMs}ms, probing the Git workspace)");
            }
            return TurnSnapshotResult.Skipped("Not a Git workspace");
        }

        using var gateDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        gateDeadline.CancelAfter(EndTurnGateTimeoutMs);
        try
        {
            await _gate.WaitAsync(gateDeadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 队列拥塞超时与 git 自身慢分开处理：这里不进基线冷却。
            _log($"回合结束快照超时（等待快照队列 >{EndTurnGateTimeoutMs}ms）");
            return TurnSnapshotResult.Skipped("Turn end timed out (waiting for the snapshot queue)");
        }

        var workTimeoutMs = EndTurnWorkTimeoutOverrideMs ?? EndTurnWorkTimeoutMs;
        using var workDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        workDeadline.CancelAfter(workTimeoutMs);
        var token = workDeadline.Token;
        var workClock = Stopwatch.StartNew();
        bool TimedOut() => workDeadline.IsCancellationRequested && !ct.IsCancellationRequested;
        TurnSnapshotResult SkippedTimeout(string step)
        {
            _log($"回合结束快照超时（>{workTimeoutMs}ms，步骤 {step}，已用 {workClock.ElapsedMilliseconds}ms）");
            return TurnSnapshotResult.Skipped($"Turn end timed out (>{workTimeoutMs}ms)");
        }
        try
        {
            if (stillCurrent is not null && !stillCurrent())
                return TurnSnapshotResult.Skipped("Next turn already started");

            if (!await EnsureRepositoryAsync(token).ConfigureAwait(false))
            {
                if (TimedOut()) return SkippedTimeout("ensure-repo");
                return TurnSnapshotResult.Skipped("Shadow repository unavailable");
            }
            if (TimedOut()) return SkippedTimeout("ensure-repo");
            var state = ReadState();
            var baseCommit = baseline?.BaseCommit ?? "";
            var fallback = false;
            if (baseCommit.Length == 0 && state.LastCommit.Length > 0 &&
                await CommitExistsAsync(state.LastCommit, token).ConfigureAwait(false))
            {
                baseCommit = state.LastCommit;
                fallback = true;
            }
            if (TimedOut()) return SkippedTimeout("base-check");

            var snap = await BuildSnapshotAsync(state, token).ConfigureAwait(false);
            if (TimedOut()) return SkippedTimeout("snapshot");
            if (!snap.Ok) return TurnSnapshotResult.Skipped(snap.Note);
            var next = state with { Skipped = snap.Skipped };
            var tree = snap.Tree;

            // 只有真正拍到的基线才沿用它的序号；跳过 / 超时的基线序号是 0，必须按当前状态递增，避免回退或 -0000-end。
            var seq = baseline is { Recorded: true } ? baseline.Sequence : state.Sequence + 1;
            var stamp = baseline is { Recorded: true } ? baseline.Stamp : "";
            if (string.IsNullOrEmpty(stamp))
                stamp = (FixedUtcNowForTest ?? DateTime.UtcNow).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var reference = $"refs/turns/{stamp}-{seq:D4}-end";

            var changed = baseCommit.Length == 0 ||
                          !string.Equals(tree, state.LastTree, StringComparison.Ordinal);
            string commit;
            string note;
            if (!changed)
            {
                commit = baseCommit;
                note = "No changes this turn";
            }
            else
            {
                var text = CommitMessage(message, turnId, model, "end", baseCommit);
                var run = await GitAsync(token, "commit-tree", tree, "-m", text).ConfigureAwait(false);
                if (TimedOut()) return SkippedTimeout("commit-tree");
                commit = run.Out.Trim();
                if (run.Code != 0 || run.OutputIncomplete || commit.Length == 0)
                    return TurnSnapshotResult.Skipped((run.OutputIncomplete ? "commit-tree output incomplete: " : "commit-tree failed: ") +
                                                      FirstLine(run.Err));
                WriteMeta(commit, new SnapshotMeta(snap.GitHead, snap.Statuses,
                    snap.Skipped.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()));
                note = text;
            }

            var update = await GitAsync(token, "update-ref", reference, commit).ConfigureAwait(false);
            if (TimedOut()) return SkippedTimeout("update-ref");
            if (update.Code != 0 || update.OutputIncomplete)
                return TurnSnapshotResult.Skipped((update.OutputIncomplete ? "update-ref output incomplete: " : "update-ref failed: ") +
                                                  FirstLine(update.Err));
            var headUpdate = await GitAsync(token, "update-ref", "--no-deref", "HEAD", commit).ConfigureAwait(false);
            if (TimedOut()) return SkippedTimeout("update-ref");
            if (headUpdate.Code != 0 || headUpdate.OutputIncomplete)
                return TurnSnapshotResult.Skipped((headUpdate.OutputIncomplete ? "update-ref HEAD output incomplete: " : "update-ref HEAD failed: ") +
                                                  FirstLine(headUpdate.Err));

            WriteState(next with { LastCommit = commit, LastTree = tree, Sequence = seq, LastTurnId = turnId });
            if (snap.SkippedNow > 0) _log($"回合快照跳过 {snap.SkippedNow} 个二进制 / 超大文件");
            return new TurnSnapshotResult(changed, commit, reference, tree, note)
            {
                PrevCommit = baseCommit,
                BaselineFallback = fallback,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (TimedOut())
        {
            return SkippedTimeout("exception");
        }
        catch (Exception ex)
        {
            if (TimedOut()) return SkippedTimeout("exception");
            return TurnSnapshotResult.Skipped(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 回合列表（新的在前）：每轮一行，base / end 按 ref 前缀配对。
    /// 只有 base 的未完成轮（发送后崩溃）不列出；它们的提交仍由 base ref 保活到过期清理。
    /// </summary>
    public async Task<IReadOnlyList<TurnRecord>> ListAsync(CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureRepositoryAsync(ct).ConfigureAwait(false)) return [];
            var run = await GitAsync(ct, "for-each-ref", "--sort=-refname",
                "--format=%(refname)%09%(objectname)%09%(creatordate:iso8601)%09%(subject)", "refs/turns")
                .ConfigureAwait(false);
            if (run.Code != 0 || run.OutputIncomplete) return [];

            var groups = new Dictionary<string, TurnGroup>(StringComparer.Ordinal);
            foreach (var line in run.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;
                var name = parts[0].Trim();
                var suffix = name.EndsWith("-base", StringComparison.Ordinal) ? "-base"
                    : name.EndsWith("-end", StringComparison.Ordinal) ? "-end" : "";
                if (suffix.Length == 0) continue;
                var key = name[..^suffix.Length];
                if (!groups.TryGetValue(key, out var group)) group = new TurnGroup(key);
                if (suffix == "-base")
                {
                    group.BaseCommit = parts[1];
                    group.BaseRef = ShortRef(name);
                }
                else
                {
                    group.EndCommit = parts[1];
                    group.EndRef = ShortRef(name);
                    group.CreatedAt = parts[2];
                    group.Subject = parts[3];
                }
                groups[key] = group;
            }

            return groups.Values
                .Where(g => g.EndCommit.Length > 0)
                .OrderByDescending(g => g.Key, StringComparer.Ordinal)
                .Select(g => new TurnRecord(g.EndRef, g.EndCommit, g.CreatedAt, g.Subject)
                {
                    BaseCommit = g.BaseCommit,
                    BaseRef = g.BaseRef,
                })
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>两轮之间的 diff；<paramref name="from"/> 为空时显示该轮相对空树的全部内容。</summary>
    public async Task<string> DiffAsync(string? from, string to, CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return "";
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureRepositoryAsync(ct).ConfigureAwait(false)) return "Shadow repository unavailable";
            var run = string.IsNullOrEmpty(from)
                ? await GitAsync(ct, "diff-tree", "--root", "-p", "--stat", "--patch", to).ConfigureAwait(false)
                : await GitAsync(ct, "diff", "--stat", "--patch", from, to).ConfigureAwait(false);
            return run.Code == 0 && !run.OutputIncomplete ? run.Out : "diff failed: " + FirstLine(run.Err);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 指定提交里某文件的整文件内容（当前回合的写前基线）。<paramref name="commit"/> 为空时取最近一次提交。
    /// 工作区外路径、没有快照、文件不在快照里都返回 null。
    /// </summary>
    public async Task<string?> BaselineOfFileAsync(string absolutePath, string commit = "",
        CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return null;
        if (!TryRelative(absolutePath, out var relative)) return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var target = commit.Length > 0 ? commit : ReadState().LastCommit;
            if (target.Length == 0) return null;
            var blob = await SnapshotFileBytesAsync(target, relative, ct).ConfigureAwait(false);
            return blob is null ? null : DecodeText(blob);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 读取快照里某路径的文本字节：优先影子快照树；不在树里且该快照未标记为删除时，
    /// 回落到快照记录的 Git HEAD 版本（干净仓库的写前基线就是 Git HEAD 内容）。
    /// </summary>
    private async Task<byte[]?> SnapshotFileBytesAsync(string commit, string path, CancellationToken ct)
    {
        if (commit.Length == 0) return null;
        var size = await GitAsync(ct, "cat-file", "-s", $"{commit}:{path}").ConfigureAwait(false);
        if (size.Code == 0)
        {
            if (!long.TryParse(size.Out.Trim(), out var bytes) || bytes > MaxTextBytes) return null;
            return await GitBytesAsync(ct, "cat-file", "blob", $"{commit}:{path}").ConfigureAwait(false);
        }
        var meta = ReadMeta(commit);
        if (IsDeletedCode(meta.Statuses.TryGetValue(path, out var code) ? code : null)) return null;
        var repo = await GetRealRepoAsync(ct).ConfigureAwait(false);
        if (repo is null) return null;
        var real = await RealBlobBytesAsync(meta.GitHead, repo, path, ct).ConfigureAwait(false);
        return real is null || LooksBinary(real) ? null : real;
    }

    /// <summary>供工作区运行时判断是否启用回合快照（非 Git 工作区不提供 Undo）。</summary>
    public Task<bool> CheckGitWorkspaceAsync(CancellationToken ct = default) =>
        IsGitWorkspaceAsync(ct);

    /// <summary>
    /// 两轮之间的文本变更（台账来源）。影子树里只存「有变更的文本文件」，差异按三方来源合并：
    /// 影子树 diff、前后快照记录的真实 git status、期间 Git HEAD 变化；干净基线的写前内容
    /// 从基线记录的真实 Git HEAD 读取。
    /// </summary>
    public async Task<IReadOnlyList<TurnChange>> ChangesAsync(string prev, string curr,
        CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false) || curr.Length == 0 || prev.Length == 0) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var repo = await GetRealRepoAsync(ct).ConfigureAwait(false);
            if (repo is null) return [];
            var prevMeta = ReadMeta(prev);
            var currMeta = ReadMeta(curr);

            var candidates = new Dictionary<string, (int Added, int Removed)>(StringComparer.OrdinalIgnoreCase);
            var numstat = await GitAsync(ct, "diff", "--numstat", "-z", "--no-renames", prev, curr)
                .ConfigureAwait(false);
            if (numstat.Code == 0)
            {
                foreach (var (added, removed, path) in ParseNumstat(numstat.Out))
                    candidates[path] = (Math.Max(added, 0), Math.Max(removed, 0));
            }
            foreach (var path in prevMeta.Statuses.Keys) candidates.TryAdd(path, (0, 0));
            foreach (var path in currMeta.Statuses.Keys) candidates.TryAdd(path, (0, 0));
            if (prevMeta.GitHead.Length > 0 && currMeta.GitHead.Length > 0 &&
                !string.Equals(prevMeta.GitHead, currMeta.GitHead, StringComparison.Ordinal))
            {
                var headDiff = await RealGitAsync(ct, "diff-tree", "-r", "-z", "--no-renames", "--name-only",
                    prevMeta.GitHead, currMeta.GitHead).ConfigureAwait(false);
                if (headDiff.Code == 0)
                {
                    foreach (var repoPath in headDiff.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var path = TranslateFromRepo(repo, repoPath);
                        if (path is not null) candidates.TryAdd(path, (0, 0));
                    }
                }
            }

            var changes = new List<TurnChange>();
            foreach (var (path, stat) in candidates)
            {
                var resolved = await ResolveChangeAsync(prev, curr, prevMeta, currMeta, repo, path, ct)
                    .ConfigureAwait(false);
                if (resolved is null) continue;
                var (status, existedBefore, before, after) = resolved.Value;
                changes.Add(new TurnChange(path, status, stat.Added, stat.Removed, existedBefore, before, after));
            }
            return changes;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(string Status, bool ExistedBefore, string Before, string After)?> ResolveChangeAsync(
        string prev, string curr, SnapshotMeta prevMeta, SnapshotMeta currMeta, RealRepo repo, string path,
        CancellationToken ct)
    {
        var before = await ReadSnapshotStateAsync(prev, prevMeta, repo, path, ct).ConfigureAwait(false);
        var after = await ReadSnapshotStateAsync(curr, currMeta, repo, path, ct).ConfigureAwait(false);
        if (before.Exists && !before.IsText) return null;
        if (after.Exists && !after.IsText) return null;
        if (!before.Exists && !after.Exists) return null;
        if (before.Exists && after.Exists &&
            string.Equals(before.Text, after.Text, StringComparison.Ordinal))
            return null;
        var status = !before.Exists ? "A" : !after.Exists ? "D" : "M";
        return (status, before.Exists, before.Exists ? before.Text : "", after.Exists ? after.Text : "");
    }

    /// <summary>快照时刻某路径的状态：影子树优先；树里没有时按快照的 git status / Git HEAD 判断。</summary>
    private async Task<(bool Exists, bool IsText, string Text)> ReadSnapshotStateAsync(string commit,
        SnapshotMeta meta, RealRepo repo, string path, CancellationToken ct)
    {
        if (await BlobExistsAsync(commit, path, ct).ConfigureAwait(false))
        {
            var text = await BlobTextAsync(commit, path, ct).ConfigureAwait(false);
            return (true, text is not null, text ?? "");
        }
        if (IsDeletedCode(meta.Statuses.TryGetValue(path, out var code) ? code : null))
            return (false, true, "");
        if (!await RealPathExistsAsync(meta.GitHead, repo, path, ct).ConfigureAwait(false))
            return (false, true, "");
        var bytes = await RealBlobBytesAsync(meta.GitHead, repo, path, ct).ConfigureAwait(false);
        if (bytes is null || LooksBinary(bytes)) return (true, false, "");
        return (true, true, DecodeText(bytes));
    }

    /// <summary>
    /// 按影子快照撤销单个文件：先核对磁盘仍是本轮快照的字节（hash-object 对比 curr blob），
    /// 再把 prev blob 的原始字节写回（保留 BOM / 换行 / 编码）；本轮新增的文件删除。
    /// </summary>
    public async Task<(bool Ok, string Message)> UndoFileAsync(string prevCommit, string currCommit,
        string relativePath, bool existedBefore, CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return (false, "Not a Git workspace");
        var full = SafeCombine(relativePath);
        if (full is null) return (false, "Undo is not available for paths outside the workspace");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var repo = await GetRealRepoAsync(ct).ConfigureAwait(false);
            if (repo is null) return (false, "Cannot locate the Git repository root");
            var diskExists = File.Exists(full);
            var currMeta = ReadMeta(currCommit);
            if (await BlobExistsAsync(currCommit, relativePath, ct).ConfigureAwait(false))
            {
                if (!diskExists) return (false, "The file was deleted after the turn snapshot; refusing to recreate it from old content");
                var diskHash = await GitAsync(ct, "hash-object", "--no-filters", "--", relativePath)
                    .ConfigureAwait(false);
                var currHash = await RevParseAsync($"{currCommit}:{relativePath}", ct).ConfigureAwait(false);
                if (diskHash.Code != 0 || diskHash.OutputIncomplete || currHash is null ||
                    !string.Equals(diskHash.Out.Trim(), currHash, StringComparison.Ordinal))
                    return (false, "The file was modified after the turn snapshot; refusing to overwrite");
            }
            else if (IsDeletedCode(currMeta.Statuses.TryGetValue(relativePath, out var currCode) ? currCode : null))
            {
                // 回合结束时该文件处于删除态：磁盘上也不该有；有就是快照后的新内容。
                if (diskExists) return (false, "The file was recreated after the turn snapshot; refusing to overwrite");
            }
            else if (currMeta.GitHead.Length > 0 &&
                     await RealPathExistsAsync(currMeta.GitHead, repo, relativePath, ct).ConfigureAwait(false))
            {
                // 回合结束时文件干净（内容 = Git HEAD）：核对磁盘仍与 HEAD 一致。
                if (!diskExists) return (false, "The file was deleted after the turn snapshot; refusing to recreate it from old content");
                var clean = await RealGitAsync(ct, "--no-optional-locks", "diff", "--quiet",
                    currMeta.GitHead, "--", ToRepoPath(repo, relativePath)).ConfigureAwait(false);
                if (clean.Code != 0 || clean.OutputIncomplete) return (false, "The file was modified after the turn snapshot; refusing to overwrite");
            }
            else
            {
                if (diskExists) return (false, "The file was recreated after the turn snapshot; refusing to overwrite");
            }

            if (!existedBefore)
            {
                if (diskExists) File.Delete(full);
                return (true, $"Reverted added file {relativePath}");
            }

            var blob = await SnapshotFileBytesAsync(prevCommit, relativePath, ct).ConfigureAwait(false);
            if (blob is null) return (false, "The pre-write snapshot is unreadable");

            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = full + ".coax-undo-" + Guid.NewGuid().ToString("N")[..8];
            await File.WriteAllBytesAsync(temp, blob, ct).ConfigureAwait(false);
            File.Move(temp, full, overwrite: true);
            return (true, $"Reverted {relativePath}");
        }
        catch (Exception ex)
        {
            return (false, "Undo failed: " + FirstLine(ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> CommitExistsAsync(string commit, CancellationToken ct)
    {
        if (commit.Length == 0) return false;
        var run = await GitAsync(ct, "cat-file", "-e", commit + "^{commit}").ConfigureAwait(false);
        return run.Code == 0 && !run.OutputIncomplete;
    }

    private async Task<bool> BlobExistsAsync(string commit, string path, CancellationToken ct)
    {
        var run = await GitAsync(ct, "cat-file", "-e", $"{commit}:{path}").ConfigureAwait(false);
        return run.Code == 0 && !run.OutputIncomplete;
    }

    private async Task<string?> BlobTextAsync(string commit, string path, CancellationToken ct)
    {
        var size = await GitAsync(ct, "cat-file", "-s", $"{commit}:{path}").ConfigureAwait(false);
        if (size.Code != 0 || size.OutputIncomplete || !long.TryParse(size.Out.Trim(), out var bytes) ||
            bytes > MaxTextBytes) return null;
        var blob = await GitBytesAsync(ct, "cat-file", "blob", $"{commit}:{path}").ConfigureAwait(false);
        return blob is null ? null : DecodeText(blob);
    }

    private async Task<string?> RevParseAsync(string spec, CancellationToken ct)
    {
        var run = await GitAsync(ct, "rev-parse", "--verify", "--quiet", spec).ConfigureAwait(false);
        return run.Code == 0 && !run.OutputIncomplete ? run.Out.Trim() : null;
    }

    /// <summary>解析 <c>git diff --numstat -z</c>：<c>added\tremoved\tpath\0</c>。</summary>
    private static List<(int Added, int Removed, string Path)> ParseNumstat(string output)
    {
        var list = new List<(int, int, string)>();
        foreach (var item in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var first = item.IndexOf('\t');
            var second = first < 0 ? -1 : item.IndexOf('\t', first + 1);
            if (first <= 0 || second <= 0) continue;
            var added = int.TryParse(item.AsSpan(0, first), out var a) ? a : -1;
            var removed = int.TryParse(item.AsSpan(first + 1, second - first - 1), out var r) ? r : -1;
            var path = item[(second + 1)..];
            if (path.Length > 0) list.Add((added, removed, path));
        }
        return list;
    }

    /// <summary>
    /// 回到 <paramref name="commit"/> 的工作区状态。影子快照只存有变更的文本文件：
    /// 守卫核对当前快照跟踪/删除/跳过的路径及快照之后的新文本改动；
    /// 恢复按「当前快照 ∪ 目标快照」涉及的文件逐个回到目标三态（快照内容 / 删除态 / Git HEAD 干净内容）。
    /// </summary>
    public async Task<(bool Ok, string Message)> RestoreAsync(string commit, CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return (false, "Not a Git workspace");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureRepositoryAsync(ct).ConfigureAwait(false)) return (false, "Shadow repository unavailable");
            var state = ReadState();
            var conflict = await FindRestoreConflictAsync(state, ct).ConfigureAwait(false);
            if (conflict is not null) return (false, "The file no longer matches the latest snapshot; refusing to overwrite: " + conflict);
            var repo = await GetRealRepoAsync(ct).ConfigureAwait(false);
            if (repo is null) return (false, "Cannot locate the Git repository root");

            var targetMeta = ReadMeta(commit);
            var currMeta = ReadMeta(state.LastCommit);
            var targetTreePaths = await TreePathsAsync(commit, ct).ConfigureAwait(false);
            var currTreePaths = await TreePathsAsync(state.LastCommit, ct).ConfigureAwait(false);
            var currSkipped = state.Skipped;
            var targetSkipped = new HashSet<string>(targetMeta.Skipped, StringComparer.OrdinalIgnoreCase);

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in targetTreePaths) paths.Add(p);
            foreach (var p in currTreePaths) paths.Add(p);
            foreach (var p in targetMeta.Statuses.Keys) paths.Add(p);
            foreach (var p in currMeta.Statuses.Keys) paths.Add(p);

            var restored = 0;
            foreach (var path in paths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (currSkipped.ContainsKey(path) || targetSkipped.Contains(path)) continue;
                var full = SafeCombine(path);
                if (full is null) continue;
                if (targetTreePaths.Contains(path))
                {
                    var blob = await GitBytesAsync(ct, "cat-file", "blob", $"{commit}:{path}").ConfigureAwait(false);
                    if (blob is null) continue;
                    await WriteDiskFileAsync(full, blob, ct).ConfigureAwait(false);
                    restored++;
                    continue;
                }
                if (IsDeletedCode(targetMeta.Statuses.TryGetValue(path, out var targetCode) ? targetCode : null))
                {
                    // 目标快照里该文件是「已删除」的脏状态。
                    if (File.Exists(full))
                    {
                        File.Delete(full);
                        restored++;
                    }
                    continue;
                }
                if (targetMeta.GitHead.Length > 0 &&
                    await RealPathExistsAsync(targetMeta.GitHead, repo, path, ct).ConfigureAwait(false))
                {
                    // 目标快照里该文件干净：恢复成目标时刻的 Git HEAD 内容。
                    var bytes = await RealBlobBytesAsync(targetMeta.GitHead, repo, path, ct).ConfigureAwait(false);
                    if (bytes is null) continue;
                    await WriteDiskFileAsync(full, bytes, ct).ConfigureAwait(false);
                    restored++;
                    continue;
                }
                // 目标快照里不存在且 Git 中也没有：本轮/快照后新建的未跟踪文件，删除。
                if (File.Exists(full))
                {
                    File.Delete(full);
                    restored++;
                }
            }

            var readTree = await GitAsync(ct, "read-tree", commit).ConfigureAwait(false);
            if (readTree.Code != 0 || readTree.OutputIncomplete)
                return (false, "Failed to align the index: " + FirstLine(readTree.Err));
            await GitAsync(ct, "update-ref", "--no-deref", "HEAD", commit).ConfigureAwait(false);
            var targetTree = await GitAsync(ct, "rev-parse", $"{commit}^{{tree}}").ConfigureAwait(false);
            var nextTree = targetTree.Code == 0 && targetTree.Out.Trim().Length > 0
                ? targetTree.Out.Trim()
                : state.LastTree;
            var nextSkipped = new Dictionary<string, SkippedFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in targetSkipped)
            {
                if (currSkipped.TryGetValue(path, out var cached)) nextSkipped[path] = cached;
            }
            WriteState(state with { LastCommit = commit, LastTree = nextTree, Skipped = nextSkipped });
            return (true, $"Restored to {commit[..Math.Min(12, commit.Length)]} ({restored} files)");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task WriteDiskFileAsync(string full, byte[] bytes, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(full, bytes, ct).ConfigureAwait(false);
    }

    private async Task<HashSet<string>> TreePathsAsync(string commit, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (commit.Length == 0) return set;
        var run = await GitAsync(ct, "ls-tree", "-r", "-z", "--name-only", commit).ConfigureAwait(false);
        if (run.Code != 0 || run.OutputIncomplete) return set;
        foreach (var path in run.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries)) set.Add(path);
        return set;
    }

    /// <summary>
    /// 恢复守卫：当前快照跟踪的文本文件必须仍与快照字节一致；快照里记为删除的路径必须仍不存在；
    /// 当前真实 git status 里出现快照之外的新文本改动即冲突（跳过的二进制 / 超大文件不参与）。
    /// </summary>
    private async Task<string?> FindRestoreConflictAsync(TurnState state, CancellationToken ct)
    {
        if (state.LastCommit.Length == 0) return null;
        var repo = await GetRealRepoAsync(ct).ConfigureAwait(false);
        if (repo is null) return "Cannot locate the Git repository root";
        var meta = ReadMeta(state.LastCommit);

        var tracked = await TreePathsAsync(state.LastCommit, ct).ConfigureAwait(false);
        foreach (var path in tracked)
        {
            if (state.Skipped.ContainsKey(path)) continue;
            var full = SafeCombine(path);
            if (full is null) continue;
            if (!File.Exists(full)) return path;
            var diskHash = await GitAsync(ct, "hash-object", "--no-filters", "--", path).ConfigureAwait(false);
            var blobHash = await RevParseAsync($"{state.LastCommit}:{path}", ct).ConfigureAwait(false);
            if (diskHash.Code != 0 || diskHash.OutputIncomplete || blobHash is null ||
                !string.Equals(diskHash.Out.Trim(), blobHash, StringComparison.Ordinal))
                return path;
        }

        foreach (var (path, code) in meta.Statuses)
        {
            if (!IsDeletedCode(code)) continue;
            if (state.Skipped.ContainsKey(path)) continue;
            var full = SafeCombine(path);
            if (full is not null && File.Exists(full)) return path;
        }

        var statusRun = await RealGitAsync(ct, "--no-optional-locks", "status", "--porcelain=v1", "-z",
            "--no-renames", "--untracked-files=all").ConfigureAwait(false);
        if (statusRun.Code != 0 || statusRun.OutputIncomplete) return "Failed to verify the workspace: " + FirstLine(statusRun.Err);
        foreach (var (_, repoPath) in ParseStatus(statusRun.Out))
        {
            var path = TranslateFromRepo(repo, repoPath);
            if (path is null) continue;
            if (meta.Statuses.ContainsKey(path)) continue;
            if (state.Skipped.ContainsKey(path)) continue;
            var full = SafeCombine(path);
            if (full is null || !File.Exists(full)) continue;
            var info = new FileInfo(full);
            if (info.Length > MaxTextBytes || !IsTextFile(full, info.Length)) continue;
            return path;
        }
        return null;
    }

    /// <summary>删除超过保留期的 ref，再清 reflog、孤立的快照元数据与不可达对象；超时上限避免独占 _gate。</summary>
    /// <returns>清理完整跑完返回 true；超时 / 中途失败返回 false（延后清理据此复位重试）。</returns>
    public async Task<bool> CleanupAsync(CancellationToken ct = default)
    {
        var cleanupTimeoutMs = CleanupTimeoutOverrideMs ?? CleanupTimeoutMs;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(cleanupTimeoutMs);
        var token = deadline.Token;
        var clock = Stopwatch.StartNew();
        Interlocked.Increment(ref _cleanupRuns);
        void ReportTimeout(string step) =>
            _log($"回合快照清理超时（>{cleanupTimeoutMs}ms，步骤 {step}，已用 {clock.ElapsedMilliseconds}ms）");
        bool TimedOut() => deadline.IsCancellationRequested && !ct.IsCancellationRequested;

        try
        {
            bool isRepo;
            try
            {
                isRepo = await IsGitWorkspaceAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                ReportTimeout("status-probe");
                return false;
            }
            if (!isRepo)
            {
                if (TimedOut()) { ReportTimeout("status-probe"); return false; }
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                return true;
            }
            try
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                ReportTimeout("gate");
                return false;
            }
            try
            {
                if (!await EnsureRepositoryAsync(token).ConfigureAwait(false))
                {
                    if (TimedOut()) ReportTimeout("ensure-repo");
                    return false;
                }
                if (TimedOut()) { ReportTimeout("ensure-repo"); return false; }
                var list = await GitAsync(token, "for-each-ref", "--format=%(refname)", "refs/turns")
                    .ConfigureAwait(false);
                if (TimedOut()) { ReportTimeout("for-each-ref"); return false; }
                if (list.Code != 0 || list.OutputIncomplete) return false;
                var cutoff = DateTime.UtcNow.AddHours(-RetentionHours);
                foreach (var reference in list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (TimedOut()) { ReportTimeout("delete-ref"); return false; }
                    var name = reference.Trim();
                    if (!TryParseStamp(name, out var stamp) || stamp >= cutoff) continue;
                    var delete = await GitAsync(token, "update-ref", "-d", name).ConfigureAwait(false);
                    if (delete.Code == 0) _log($"回合快照过期删除：{name}");
                    if (TimedOut()) { ReportTimeout("delete-ref"); return false; }
                }
                if (TimedOut()) { ReportTimeout("park-head"); return false; }
                if (!await ParkHeadAsync(token).ConfigureAwait(false))
                {
                    if (TimedOut()) ReportTimeout("park-head");
                    return false;
                }
                if (TimedOut()) { ReportTimeout("park-head"); return false; }
                var reflog = await GitAsync(token, "reflog", "expire", "--expire=now", "--all")
                    .ConfigureAwait(false);
                if (TimedOut()) { ReportTimeout("reflog"); return false; }
                if (reflog.Code != 0 || reflog.OutputIncomplete) return false;
                var gc = await GitAsync(token, "gc", "--prune=now", "--quiet").ConfigureAwait(false);
                if (TimedOut()) { ReportTimeout("gc"); return false; }
                if (gc.Code != 0 || gc.OutputIncomplete) return false;
                if (!await PruneMetaAsync(token).ConfigureAwait(false))
                {
                    if (TimedOut()) ReportTimeout("prune-meta");
                    if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                    return false;
                }
                return true;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ReportTimeout("exception");
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"回合快照清理失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>删掉不再被任何回合 ref / state 引用的快照元数据文件；ref 清单不完整时不删。</summary>
    private async Task<bool> PruneMetaAsync(CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(_metaDir)) return true;
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var refs = await GitAsync(ct, "for-each-ref", "--format=%(objectname)", "refs/turns")
                .ConfigureAwait(false);
            // ref 清单失败 / 超时 / 截断 / 取消时直接返回：不完整的 keep 会误删仍被引用的 meta/*.json。
            if (refs.Code != 0 || refs.OutputIncomplete || ct.IsCancellationRequested) return false;
            foreach (var line in refs.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                keep.Add(line.Trim());
            var state = ReadState();
            if (state.LastCommit.Length > 0) keep.Add(state.LastCommit);
            foreach (var file in Directory.EnumerateFiles(_metaDir, "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (keep.Contains(name)) continue;
                try { File.Delete(file); } catch (Exception) { /* 占用 / 并发删除 */ }
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _log($"回合快照元数据清理失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>清空全部回合记录（删掉整个 turn-history\&lt;hash&gt; 目录，删除前走安全校验）。</summary>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        if (!await IsGitWorkspaceAsync(ct).ConfigureAwait(false)) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(_gitDir))
            {
                var list = await GitAsync(ct, "for-each-ref", "--format=%(refname)", "refs/turns")
                    .ConfigureAwait(false);
                if (list.Code == 0 && !list.OutputIncomplete)
                {
                    foreach (var reference in list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        await GitAsync(ct, "update-ref", "-d", reference.Trim()).ConfigureAwait(false);
                }
                await GitAsync(ct, "reflog", "expire", "--expire=now", "--all").ConfigureAwait(false);
                await GitAsync(ct, "gc", "--prune=now", "--quiet").ConfigureAwait(false);
            }
            DeleteRoot();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── 仓库与状态 ──

    /// <summary>cwd 必须在 Git 工作树里；非 Git 工作区不建目录、不开影子仓库。</summary>
    private async Task<bool> IsGitWorkspaceAsync(CancellationToken ct)
    {
        if (_gitWorkspace is { } cached) return cached;
        GitRun run;
        try
        {
            run = await RunProcessAsync(["rev-parse", "--is-inside-work-tree"], withIndex: false, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消 / 超时都不缓存判定，交给调用方按自己的 deadline 处理。
            if (!ct.IsCancellationRequested) return false;
            throw;
        }
        if (ct.IsCancellationRequested) return false;
        // 超时 / 截断 / 未知结果不缓存：下次还能重新探测。
        if (run.OutputIncomplete) return false;
        if (run.Code == 0)
        {
            var text = run.Out.Trim();
            if (string.Equals(text, "true", StringComparison.Ordinal))
            {
                _gitWorkspace = true;
                return true;
            }
            if (string.Equals(text, "false", StringComparison.Ordinal))
            {
                _gitWorkspace = false;
                return false;
            }
            return false;
        }
        // 只有 git 明确报非仓库错误才缓存 false；启动失败等非零结果留给下次重试。
        if (IsExplicitNotGitRepository(run))
        {
            _gitWorkspace = false;
            return false;
        }
        return false;
    }

    private static bool IsExplicitNotGitRepository(GitRun run)
    {
        if (run.Code == 0 || run.OutputIncomplete) return false;
        return run.Err.Contains("not a git repository", StringComparison.OrdinalIgnoreCase) ||
               run.Out.Contains("not a git repository", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>只有明确仓库结构损坏 / 非仓库特征才判 Corrupt；权限、ownership、config、OOM 等环境类归 Indeterminate。</summary>
    private static bool IsExplicitGitFatal(GitRun run)
    {
        if (run.Code == 0 || run.OutputIncomplete) return false;
        var text = run.Err + "\n" + run.Out;
        // 环境类 fatal 先排除：不删除 shadow.git，留给下次重试。
        if (text.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("unable to read config", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("could not read config", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("bad config", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("config file", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("malloc", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cannot allocate", StringComparison.OrdinalIgnoreCase))
            return false;
        return text.Contains("not a git repository", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("invalid gitfile format", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("bad object", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("fatal: bad", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 确保影子仓库可用。影子仓库只记录「真实 git status 报告有变更」的文本文件，
    /// 干净仓库里影子索引为空（没有任何文件跟踪）。
    /// </summary>
    private async Task<bool> EnsureRepositoryAsync(CancellationToken ct)
    {
        if (_repoVerified && Directory.Exists(_gitDir))
        {
            Directory.CreateDirectory(_metaDir);
            return true;
        }
        try
        {
            var valid = false;
            if (Directory.Exists(_gitDir))
            {
                var validity = await IsValidBareRepositoryAsync(ct).ConfigureAwait(false);
                if (validity == RepoValidity.Indeterminate)
                {
                    _log("影子仓库校验结果不确定，本次跳过");
                    return false;
                }
                if (validity == RepoValidity.Valid)
                {
                    valid = true;
                }
                else
                {
                    // 只有 git 明确报错才认定为损坏并删除重建；删除失败返回 false，不置 verified。
                    DeleteShadowGitDir();
                }
            }
            if (!valid)
            {
                if (!Directory.Exists(_gitDir))
                    await CreateBareRepositoryAsync(ct).ConfigureAwait(false);
                // 重建后必须再次校验通过才算成功，避免半成品被缓存成 verified。
                if (await IsValidBareRepositoryAsync(ct).ConfigureAwait(false) != RepoValidity.Valid)
                {
                    _log("影子仓库重建校验失败");
                    return false;
                }
            }
            _repoVerified = true;
            Directory.CreateDirectory(_metaDir);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"影子仓库重置失败：{ex.Message}");
            return false;
        }
    }

    private enum RepoValidity
    {
        Valid,
        Corrupt,
        Indeterminate,
    }

    /// <summary>校验影子仓库：超时 / 截断 / 启动失败属不确定结果，不得判损坏；只有明确 fatal 才判损坏。</summary>
    private async Task<RepoValidity> IsValidBareRepositoryAsync(CancellationToken ct)
    {
        GitRun run;
        try
        {
            run = await RunProcessAsync(["--git-dir=" + _gitDir, "rev-parse", "--git-dir"],
                withIndex: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return RepoValidity.Indeterminate;
        }
        if (run.OutputIncomplete) return RepoValidity.Indeterminate;
        if (run.Code == 0)
            return run.Out.Trim().Length > 0 ? RepoValidity.Valid : RepoValidity.Indeterminate;
        if (IsExplicitNotGitRepository(run) || IsExplicitGitFatal(run))
            return RepoValidity.Corrupt;
        return RepoValidity.Indeterminate;
    }

    private async Task CreateBareRepositoryAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_metaDir);
        var init = await RunProcessAsync(["init", "--bare", "--quiet", _gitDir], withIndex: false,
            ct: ct).ConfigureAwait(false);
        if (init.Code != 0 || init.OutputIncomplete)
            throw new InvalidOperationException("init 失败：" + FirstLine(init.Err));
        Directory.CreateDirectory(Path.Combine(_gitDir, "info"));
        await File.WriteAllTextAsync(Path.Combine(_gitDir, "info", "exclude"), DefaultExcludes)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 删掉损坏 / 半成品的影子仓库目录：解析 junction / symlink 后确认仍在影子根之下再删；
    /// 守卫失败或删除失败都抛出，不吞异常后继续。
    /// </summary>
    private void DeleteShadowGitDir()
    {
        var full = ResolveRealPath(_gitDir);
        var root = ResolveRealPath(_root);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ||
            !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("影子仓库重置被拒绝（目标不在受管根下）：" + full);
        if (!Directory.Exists(full)) return;
        foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, FileAttributes.Normal);
            }
            catch (Exception)
            {
                // 单个文件清理失败交给下面 Directory.Delete 报错。
            }
        }
        Directory.Delete(full, recursive: true);
    }

    /// <summary>解析路径上每一级 junction / symlink 的真实目标，供删除守卫比较。</summary>
    private static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var rest = full[root.Length..];
        var current = root;
        foreach (var part in rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            for (var depth = 0; depth < 8; depth++)
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) == 0) break;
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null)
                    throw new IOException("无法解析链接目标：" + current);
                current = Path.GetFullPath(target.FullName);
            }
        }
        return current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>解析真实仓库顶层目录与 cwd 相对顶层的路径前缀（子目录工作区）；只读 rev-parse。</summary>
    private async Task<RealRepo?> GetRealRepoAsync(CancellationToken ct)
    {
        if (_realRepoResolved) return _realRepo;
        var probe = await RealGitAsync(ct, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        // 只有成功、top 非空且 cwd 在 top 之下（相等或子目录）才缓存；其它情况本次返回 null 后可重试。
        if (probe.Code != 0 || probe.OutputIncomplete) return null;
        var top = probe.Out.Trim();
        if (top.Length == 0) return null;
        var topFull = NormalizePath(top);
        var cwdFull = NormalizePath(_cwd);
        RealRepo repo;
        if (string.Equals(topFull, cwdFull, StringComparison.OrdinalIgnoreCase))
        {
            repo = new RealRepo(topFull, "");
        }
        else
        {
            string rel;
            try { rel = Path.GetRelativePath(topFull, cwdFull).Replace('\\', '/'); }
            catch (Exception) { return null; }
            if (rel.Length == 0 || rel == "." || rel.StartsWith("..", StringComparison.Ordinal) ||
                Path.IsPathRooted(rel))
                return null;
            repo = new RealRepo(topFull, rel.TrimEnd('/') + "/");
        }
        _realRepo = repo;
        _realRepoResolved = true;
        return repo;
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private sealed record SnapshotData(bool Ok, string Note, string Tree, string GitHead,
        Dictionary<string, string> Statuses, List<string> TextPaths,
        Dictionary<string, SkippedFile> Skipped, int SkippedNow);

    private sealed record SnapshotMeta(string GitHead, Dictionary<string, string> Statuses, List<string> Skipped)
    {
        public static SnapshotMeta Empty { get; } = new("", new(StringComparer.OrdinalIgnoreCase), []);
    }

    private static SnapshotData SnapFailed(string note) =>
        new(false, note, "", "", new(StringComparer.OrdinalIgnoreCase), [], new(StringComparer.OrdinalIgnoreCase), 0);

    /// <summary>
    /// 拍一次「已变更文件」快照：真实 git status（只读，--no-optional-locks）给出改动清单 →
    /// 只挑文本文件重建影子索引（read-tree --empty 清空后 add -f）→ write-tree。
    /// 干净仓库得到空树，影子仓库不跟踪任何文件。
    /// </summary>
    private async Task<SnapshotData> BuildSnapshotAsync(TurnState state, CancellationToken ct,
        Action<string, long>? reportSlow = null)
    {
        var statusClock = Stopwatch.StartNew();
        var repo = await GetRealRepoAsync(ct).ConfigureAwait(false);
        if (repo is null)
            return SnapFailed("Cannot locate the Git repository root");

        var statusRun = await RealGitAsync(ct, "--no-optional-locks", "status", "--porcelain=v1", "-z",
            "--no-renames", "--untracked-files=all").ConfigureAwait(false);
        if (statusRun.Code != 0 || statusRun.OutputIncomplete)
            return SnapFailed((statusRun.OutputIncomplete ? "status output incomplete: " : "status failed: ") +
                              FirstLine(statusRun.Err));

        var statuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string Code, string Path)>();
        foreach (var (code, repoPath) in ParseStatus(statusRun.Out))
        {
            var path = TranslateFromRepo(repo, repoPath);
            if (path is null) continue; // 工作区之外（仓库子目录模式）
            statuses[path] = code;
            candidates.Add((code, path));
        }

        var headRun = await RealGitAsync(ct, "rev-parse", "--verify", "--quiet", "HEAD").ConfigureAwait(false);
        if (headRun.OutputIncomplete) return SnapFailed("HEAD read incomplete");
        var gitHead = headRun.Code == 0 ? headRun.Out.Trim() : "";
        reportSlow?.Invoke("status", statusClock.ElapsedMilliseconds);

        var skipped = new Dictionary<string, SkippedFile>(state.Skipped, StringComparer.OrdinalIgnoreCase);
        var skippedNow = 0;
        var add = new List<string>();
        foreach (var (code, path) in candidates)
        {
            if (code.Contains('D')) continue; // 删除：快照不存文件，差异阶段按 GitHead / 上一快照还原
            var full = SafeCombine(path);
            if (full is null || !File.Exists(full))
            {
                skippedNow++;
                continue;
            }
            var info = new FileInfo(full);
            if (info.Length > MaxTextBytes)
            {
                skipped[path] = new SkippedFile(info.Length, info.LastWriteTimeUtc.Ticks);
                skippedNow++;
                continue;
            }
            // 上次已判定为非文本且 size + mtime 未变：不再重复读盘嗅探。
            if (skipped.TryGetValue(path, out var cached) && cached.Size == info.Length &&
                cached.Mtime == info.LastWriteTimeUtc.Ticks)
            {
                skippedNow++;
                continue;
            }
            if (!IsTextFile(full, info.Length))
            {
                skipped[path] = new SkippedFile(info.Length, info.LastWriteTimeUtc.Ticks);
                skippedNow++;
                continue;
            }
            skipped.Remove(path);
            add.Add(path);
        }

        // 重建影子索引：只含本轮改动清单里的文本文件；干净时索引为空。
        var addClock = Stopwatch.StartNew();
        var reset = await GitAsync(ct, "read-tree", "--empty").ConfigureAwait(false);
        if (reset.Code != 0 || reset.OutputIncomplete)
        {
            reportSlow?.Invoke("add", addClock.ElapsedMilliseconds);
            return SnapFailed((reset.OutputIncomplete ? "shadow index reset output incomplete: " : "shadow index reset failed: ") +
                              FirstLine(reset.Err));
        }
        foreach (var chunk in Chunk(add, AddBatchSize))
        {
            var run = await GitAsync(ct, ["add", "-f", "--", .. chunk]).ConfigureAwait(false);
            if (run.Code != 0 || run.OutputIncomplete)
            {
                reportSlow?.Invoke("add", addClock.ElapsedMilliseconds);
                return SnapFailed((run.OutputIncomplete ? "add output incomplete: " : "add failed: ") + FirstLine(run.Err));
            }
        }
        reportSlow?.Invoke("add", addClock.ElapsedMilliseconds);
        var writeClock = Stopwatch.StartNew();
        var writeTree = await GitAsync(ct, "write-tree").ConfigureAwait(false);
        var tree = writeTree.Out.Trim();
        reportSlow?.Invoke("write-tree", writeClock.ElapsedMilliseconds);
        if (writeTree.Code != 0 || writeTree.OutputIncomplete || tree.Length == 0)
            return SnapFailed((writeTree.OutputIncomplete ? "write-tree output incomplete: " : "write-tree failed: ") +
                              FirstLine(writeTree.Err));

        return new SnapshotData(true, "", tree, gitHead, statuses, add, skipped, skippedNow);
    }

    private static string? TranslateFromRepo(RealRepo repo, string repoPath)
    {
        if (repo.Prefix.Length == 0) return repoPath;
        if (!repoPath.StartsWith(repo.Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return repoPath[repo.Prefix.Length..];
    }

    private static string ToRepoPath(RealRepo repo, string path) =>
        repo.Prefix.Length == 0 ? path : repo.Prefix + path;

    private static bool IsDeletedCode(string? code) => code is not null && code.Contains('D');

    private string MetaPath(string commit) => Path.Combine(_metaDir, commit + ".json");

    private void WriteMeta(string commit, SnapshotMeta meta)
    {
        try
        {
            Directory.CreateDirectory(_metaDir);
            var statuses = new JsonObject();
            foreach (var (path, code) in meta.Statuses) statuses[path] = code;
            var skipped = new JsonArray();
            foreach (var path in meta.Skipped) skipped.Add((JsonNode?)JsonValue.Create(path));
            var json = new JsonObject
            {
                ["gitHead"] = meta.GitHead,
                ["statuses"] = statuses,
                ["skipped"] = skipped,
            };
            File.WriteAllText(MetaPath(commit), json.ToJsonString());
        }
        catch (Exception ex)
        {
            _log($"回合快照元数据写入失败：{ex.Message}");
        }
    }

    private SnapshotMeta ReadMeta(string commit)
    {
        if (commit.Length == 0) return SnapshotMeta.Empty;
        try
        {
            var full = MetaPath(commit);
            if (!File.Exists(full)) return SnapshotMeta.Empty;
            if (JsonNode.Parse(File.ReadAllText(full)) is not JsonObject json) return SnapshotMeta.Empty;
            var statuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (json["statuses"] is JsonObject map)
            {
                foreach (var (path, node) in map)
                {
                    var code = node?.GetValue<string>();
                    if (!string.IsNullOrEmpty(code)) statuses[path] = code;
                }
            }
            var skipped = new List<string>();
            if (json["skipped"] is JsonArray arr)
            {
                foreach (var node in arr)
                {
                    var path = node?.GetValue<string>();
                    if (!string.IsNullOrEmpty(path)) skipped.Add(path);
                }
            }
            return new SnapshotMeta(json["gitHead"]?.GetValue<string>() ?? "", statuses, skipped);
        }
        catch (Exception)
        {
            return SnapshotMeta.Empty;
        }
    }

    private static bool IsTextFile(string full, long length)
    {
        if (BinaryExtensions.Contains(Path.GetExtension(full))) return false;
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[(int)Math.Min(SniffBytes, Math.Max(length, 1))];
            var read = stream.Read(buffer, 0, buffer.Length);
            return read == 0 || !LooksBinary(buffer.AsSpan(0, read));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool LooksBinary(ReadOnlySpan<byte> bytes) => bytes.Contains((byte)0);

    /// <summary>修改的文本路径按批传给 git，避免一次塞满命令行。</summary>
    private static IEnumerable<string[]> Chunk(List<string> paths, int size)
    {
        for (var i = 0; i < paths.Count; i += size)
        {
            var take = Math.Min(size, paths.Count - i);
            yield return paths.GetRange(i, take).ToArray();
        }
    }

    private static List<(string Code, string Path)> ParseStatus(string output)
    {
        var list = new List<(string, string)>();
        // -z：每条记录是 `XY <path>\0`（无重命名），路径里的空格不转义。
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.Length < 4) continue;
            var path = record[3..];
            if (path.Length == 0) continue;
            list.Add((record[..2], path));
        }
        return list;
    }

    /// <summary>把 HEAD 移到剩余最新一条记录；一条不剩时回到 unborn 分支，旧提交才能被 gc 回收。</summary>
    private async Task<bool> ParkHeadAsync(CancellationToken ct)
    {
        var remaining = await GitAsync(ct, "for-each-ref", "--sort=-refname",
            "--format=%(objectname)", "refs/turns").ConfigureAwait(false);
        if (remaining.Code != 0 || remaining.OutputIncomplete) return false;
        var latest = remaining.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .FirstOrDefault(x => x.Length > 0);
        if (latest is not null)
        {
            var run = await GitAsync(ct, "update-ref", "--no-deref", "HEAD", latest).ConfigureAwait(false);
            return run.Code == 0 && !run.OutputIncomplete;
        }
        var sym = await GitAsync(ct, "symbolic-ref", "HEAD", "refs/heads/coax-empty").ConfigureAwait(false);
        return sym.Code == 0 && !sym.OutputIncomplete;
    }

    private void DeleteRoot()
    {
        var baseDir = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Coax", "turn-history"));
        var full = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar);
        var baseFull = baseDir.TrimEnd(Path.DirectorySeparatorChar);
        if (!full.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            _log($"回合快照清除跳过（目录不在受管根下）：{full}");
            return;
        }
        if (!Directory.Exists(full)) return;
        try
        {
            // git 对象文件默认只读，Windows 下递归删除会拒绝访问，先清掉只读属性。
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, FileAttributes.Normal);
                }
                catch (Exception)
                {
                    // 单个文件清理失败交给下面 Directory.Delete 报错。
                }
            }
            Directory.Delete(full, recursive: true);
            _log($"已清除回合快照：{full}");
        }
        catch (Exception ex)
        {
            _log($"回合快照清除失败：{ex.Message}");
        }
    }

    private TurnState ReadState()
    {
        try
        {
            if (!File.Exists(_statePath))
                return new TurnState(_cwd, "", "", 0, new(StringComparer.OrdinalIgnoreCase), "");
            if (JsonNode.Parse(File.ReadAllText(_statePath)) is not JsonObject json)
                return new TurnState(_cwd, "", "", 0, new(StringComparer.OrdinalIgnoreCase), "");
            var skipped = new Dictionary<string, SkippedFile>(StringComparer.OrdinalIgnoreCase);
            if (json["skipped"] is JsonObject map)
            {
                foreach (var (key, node) in map)
                {
                    if (node is not JsonObject item) continue;
                    skipped[key] = new SkippedFile(
                        item["size"]?.GetValue<long>() ?? 0,
                        item["mtime"]?.GetValue<long>() ?? 0);
                }
            }
            return new TurnState(
                json["workspace"]?.GetValue<string>() ?? _cwd,
                json["lastCommit"]?.GetValue<string>() ?? "",
                json["lastTree"]?.GetValue<string>() ?? "",
                json["sequence"]?.GetValue<int>() ?? 0,
                skipped,
                json["lastTurnId"]?.GetValue<string>() ?? "");
        }
        catch (Exception)
        {
            return new TurnState(_cwd, "", "", 0, new(StringComparer.OrdinalIgnoreCase), "");
        }
    }

    private void WriteState(TurnState state)
    {
        try
        {
            Directory.CreateDirectory(_root);
            var skipped = new JsonObject();
            foreach (var (path, file) in state.Skipped)
            {
                skipped[path] = new JsonObject
                {
                    ["size"] = file.Size,
                    ["mtime"] = file.Mtime,
                };
            }
            var json = new JsonObject
            {
                ["workspace"] = state.Workspace,
                ["lastCommit"] = state.LastCommit,
                ["lastTree"] = state.LastTree,
                ["sequence"] = state.Sequence,
                ["lastTurnId"] = state.LastTurnId,
                ["updatedAt"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["skipped"] = skipped,
            };
            File.WriteAllText(_statePath, json.ToJsonString());
        }
        catch (Exception ex)
        {
            _log($"回合快照状态写入失败：{ex.Message}");
        }
    }

    // ── git 子进程 ──

    private IEnumerable<string> GitGlobalArgs(bool withWorkTree)
    {
        yield return "--git-dir=" + _gitDir;
        if (withWorkTree) yield return "--work-tree=" + _cwd;
        yield return "-c";
        yield return "core.autocrlf=false";
        yield return "-c";
        yield return "core.fileMode=false";
        yield return "-c";
        yield return "core.longpaths=true";
    }

    private Task<GitRun> GitAsync(CancellationToken ct, params string[] args) =>
        RunProcessAsync([.. GitGlobalArgs(true), .. args], withIndex: true, ct: ct);

    private Task<byte[]?> GitBytesAsync(CancellationToken ct, params string[] args) =>
        RunGitBytesProcessAsync(CreateInfo([.. GitGlobalArgs(false), .. args], withIndex: false), ct);

    /// <summary>测试缝：一次性 git 延时（放在 try 外，取消直接向上传播以便验证超时降级）。</summary>
    private Task DelayGitOnceAsync(CancellationToken ct)
    {
        var delayMs = Interlocked.Exchange(ref _gitDelayOnceMs, 0);
        return delayMs > 0 ? Task.Delay(delayMs, ct) : Task.CompletedTask;
    }

    private async Task<GitRun> RunProcessAsync(string[] args, bool withIndex, CancellationToken ct)
    {
        await DelayGitOnceAsync(ct).ConfigureAwait(false);
        if (GitRunnerOverride is { } hook)
        {
            var hooked = await hook(args, ct).ConfigureAwait(false);
            if (hooked is { } run) return run;
        }
        return await RunGitProcessAsync(CreateInfo(args, withIndex), ct).ConfigureAwait(false);
    }

    /// <summary>跑 git 子进程：外部取消抛出；git 自身超时杀进程树并有限等待退出，返回 TimedOut 结果。</summary>
    private async Task<GitRun> RunGitProcessAsync(ProcessStartInfo info, CancellationToken ct)
    {
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return new GitRun(-1, "", "process did not start");
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return new GitRun(-1, "", ex.Message);
        }
        // 读输出不挂取消 token：超时后统一杀进程并有限等待，避免泄漏管道 / 未观察任务异常。
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GitTimeoutOverrideMs ?? GitTimeoutMs);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            _ = await ReadOrEmptyAsync(stdout).ConfigureAwait(false);
            _ = await ReadOrEmptyAsync(stderr).ConfigureAwait(false);
            // 外部取消向上抛；git 自身超时返回 TimedOut（调用方不得当成真实结果缓存）。
            ct.ThrowIfCancellationRequested();
            return new GitRun(-1, "", "git timed out", TimedOut: true);
        }
        // 正常退出也限时读完：超 500ms 或读异常置截断标志，不把空串当真实输出。
        var (outText, outIncomplete) = await ReadOrEmptyAsync(stdout).ConfigureAwait(false);
        var (errText, errIncomplete) = await ReadOrEmptyAsync(stderr).ConfigureAwait(false);
        return new GitRun(process.ExitCode, outText, errText,
            StdoutTruncated: outIncomplete, StderrTruncated: errIncomplete);
    }

    private static void KillProcessTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch (Exception) { /* 已退出 */ }
        try { process.WaitForExit(500); } catch (Exception) { /* 已退出 */ }
    }

    private static async Task<(string Text, bool Incomplete)> ReadOrEmptyAsync(Task<string> read)
    {
        try
        {
            var text = await read.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            return (text, false);
        }
        catch (Exception)
        {
            ObserveOrDiscard(read);
            return ("", true);
        }
    }

    private static async Task DrainTaskAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ObserveOrDiscard(task);
        }
    }

    private static void ObserveOrDiscard(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<byte[]?> RunGitBytesProcessAsync(ProcessStartInfo info, CancellationToken ct)
    {
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return null;
        }
        catch (Exception)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return null;
        }
        await using var stdout = new MemoryStream();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GitTimeoutOverrideMs ?? GitTimeoutMs);
        // copy / err / 退出等待共用同一 deadline：子进程退出后若孙进程仍占 stdout 管道，超时杀树而不是永久挂起。
        var copy = process.StandardOutput.BaseStream.CopyToAsync(stdout, timeout.Token);
        var err = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(copy, err, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            await DrainTaskAsync(copy).ConfigureAwait(false);
            _ = await ReadOrEmptyAsync(err).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            KillProcessTree(process);
            await DrainTaskAsync(copy).ConfigureAwait(false);
            _ = await ReadOrEmptyAsync(err).ConfigureAwait(false);
            return null;
        }
        if (process.ExitCode != 0) return null;
        return stdout.ToArray();
    }

    private ProcessStartInfo CreateInfo(string[] args, bool withIndex)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = _cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // GIT_INDEX_FILE 只注入子进程：不能改进程全局环境，否则真实仓库的 status 会误用影子索引。
        if (withIndex) info.Environment["GIT_INDEX_FILE"] = _gitIndex;
        info.Environment["GIT_AUTHOR_NAME"] = "Coax Turn History";
        info.Environment["GIT_AUTHOR_EMAIL"] = "turn-history@coax.local";
        info.Environment["GIT_COMMITTER_NAME"] = "Coax Turn History";
        info.Environment["GIT_COMMITTER_EMAIL"] = "turn-history@coax.local";
        // 明确关闭全局配置里的换行 / 行尾转换，保存磁盘字节原样。
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        return info;
    }

    // ── 真实仓库只读访问（不注入影子 GIT_DIR / GIT_INDEX_FILE，保留用户完整配置） ──

    private async Task<GitRun> RealGitAsync(CancellationToken ct, params string[] args)
    {
        await DelayGitOnceAsync(ct).ConfigureAwait(false);
        if (GitRunnerOverride is { } hook)
        {
            var hooked = await hook(args, ct).ConfigureAwait(false);
            if (hooked is { } run) return run;
        }
        return await RunGitProcessAsync(CreateRealInfo(args), ct).ConfigureAwait(false);
    }

    private Task<byte[]?> RealGitBytesAsync(CancellationToken ct, params string[] args) =>
        RunGitBytesProcessAsync(CreateRealInfo(args), ct);

    private ProcessStartInfo CreateRealInfo(string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = _cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        return info;
    }

    private async Task<bool> RealPathExistsAsync(string gitHead, RealRepo repo, string path, CancellationToken ct)
    {
        if (gitHead.Length == 0) return false;
        var run = await RealGitAsync(ct, "cat-file", "-e", $"{gitHead}:{ToRepoPath(repo, path)}")
            .ConfigureAwait(false);
        return run.Code == 0 && !run.OutputIncomplete;
    }

    private async Task<byte[]?> RealBlobBytesAsync(string gitHead, RealRepo repo, string path, CancellationToken ct)
    {
        if (gitHead.Length == 0) return null;
        var spec = $"{gitHead}:{ToRepoPath(repo, path)}";
        var size = await RealGitAsync(ct, "cat-file", "-s", spec).ConfigureAwait(false);
        if (size.Code != 0 || size.OutputIncomplete || !long.TryParse(size.Out.Trim(), out var bytes) ||
            bytes > MaxTextBytes) return null;
        return await RealGitBytesAsync(ct, "cat-file", "blob", spec).ConfigureAwait(false);
    }

    // ── 工具方法 ──

    /// <summary>快照文本按原始字节解码；BOM 保留在字符串里，写回时由字节路径保证逐字节一致。</summary>
    private static string DecodeText(byte[] bytes) =>
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes);

    private static string CommitMessage(string message, string turnId, string model, string kind, string baseCommit)
    {
        var first = (message ?? "").Replace('\r', ' ').Split('\n')[0].Trim();
        if (first.Length > 120) first = first[..120] + "…";
        if (first.Length == 0) first = "(no input text)";
        var time = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var meta = string.IsNullOrWhiteSpace(model) ? turnId : $"{turnId} · {model}";
        var trailer = $"\n\nCoax-Turn: {turnId}\nCoax-Kind: {kind}";
        if (kind == "end" && baseCommit.Length > 0) trailer += $"\nCoax-Base: {baseCommit}";
        return $"{first}\n\nTurn: {meta}\nTime: {time}" + trailer;
    }

    /// <summary>refs/turns/... 去掉 refs/ 前缀，供列表显示。</summary>
    private static string ShortRef(string reference) =>
        reference.StartsWith("refs/", StringComparison.Ordinal) ? reference["refs/".Length..] : reference;

    /// <summary>绝对路径转影子仓库内的相对路径；工作区外返回 false。</summary>
    private bool TryRelative(string absolutePath, out string relative)
    {
        relative = "";
        try
        {
            var full = Path.GetFullPath(absolutePath);
            var root = _cwd.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            relative = Path.GetRelativePath(_cwd, full).Replace('\\', '/');
            return !relative.StartsWith("..", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string? SafeCombine(string relative)
    {
        try
        {
            var full = Path.GetFullPath(Path.Combine(_cwd, relative));
            var root = _cwd.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryParseStamp(string reference, out DateTime stamp)
    {
        stamp = default;
        var slash = reference.LastIndexOf('/');
        if (slash < 0) return false;
        var token = reference[(slash + 1)..];
        var dash = token.IndexOf('-');
        if (dash > 0) token = token[..dash];
        return DateTime.TryParseExact(token, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out stamp);
    }

    private static string WorkspaceKey(string cwd)
    {
        var normalized = cwd.TrimEnd('\\', '/').ToLowerInvariant().Replace('\\', '/');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static string FirstLine(string text)
    {
        var line = text.Replace('\r', ' ').Split('\n')[0].Trim();
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>ListAsync 的配对中间态：同一 ref 前缀下的 base / end。</summary>
    private sealed class TurnGroup(string key)
    {
        public string Key { get; } = key;
        public string BaseCommit { get; set; } = "";
        public string BaseRef { get; set; } = "";
        public string EndCommit { get; set; } = "";
        public string EndRef { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string Subject { get; set; } = "";
    }

    private sealed record RealRepo(string TopLevel, string Prefix);

    private sealed record TurnState(string Workspace, string LastCommit, string LastTree, int Sequence,
        Dictionary<string, SkippedFile> Skipped, string LastTurnId);

    private readonly record struct SkippedFile(long Size, long Mtime);

    internal readonly record struct GitRun(int Code, string Out, string Err, bool TimedOut = false,
        bool StdoutTruncated = false, bool StderrTruncated = false)
    {
        /// <summary>超时或任一输出读取不完整：结果不得当作真实内容使用或缓存。</summary>
        public bool OutputIncomplete => TimedOut || StdoutTruncated || StderrTruncated;
    }

    /// <summary>扩展名预筛：已知二进制不读盘；未知扩展名再按 NUL 嗅探兜底。</summary>
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".so", ".dylib", ".a", ".lib", ".obj", ".bin", ".dat",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".tif", ".tiff",
        ".pdf", ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz", ".zst",
        ".mp4", ".mov", ".avi", ".mkv", ".mp3", ".wav", ".flac", ".ogg",
        ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".onnx", ".gguf", ".pt", ".pth", ".nupkg", ".snupkg",
    };

    private const string DefaultExcludes = """
        # Coax 回合快照默认排除（不依赖工作区 .gitignore）
        .git/
        .vs/
        .idea/
        .vscode/extensions/
        bin/
        obj/
        node_modules/
        artifacts/
        dist/
        build/
        target/
        out/
        TestResults/
        coverage/
        .next/
        .nuxt/
        packages/
        __pycache__/
        .venv/
        venv/
        Library/
        Temp/
        Logs/
        Intermediate/
        Saved/
        DerivedDataCache/
        Binaries/
        Build/
        *.pdb
        *.log
        """;
}

/// <summary>一轮里某个文件的文本变化（影子快照视角）。</summary>
public sealed record TurnChange(
    string RelativePath, string Status, int Added, int Removed, bool ExistedBefore, string Before, string After);

/// <summary>回合列表的一行（ref / commit / 创建时间 / 提交说明首行）。</summary>
public sealed record TurnRecord(string Ref, string Commit, string CreatedAt, string Subject)
{
    /// <summary>本轮发送时的基线提交（diff 左栏与撤销来源）。</summary>
    public string BaseCommit { get; init; } = "";

    /// <summary>本轮基线的 ref（诊断用）。</summary>
    public string BaseRef { get; init; } = "";

    public string ShortCommit => Commit.Length > 12 ? Commit[..12] : Commit;

    public string Label => $"{CreatedAt} · {Subject}";
}
