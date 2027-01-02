using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coax.Desktop.Services.Notifications;

namespace Coax.Desktop.Services;

/// <summary>
/// 一条 cron 作业（对齐 cronConfig.ts 的形状；持久化到 <c>~/.chatacp/cron.json</c>）。
/// <see cref="Workspace"/> 是触发目标工作区：进程内只应有一个调度所有者，作业按它投递到所属工作区。
/// 旧文件没有该字段（空串）时按第一个驻留工作区处理。
/// <para>F6：<see cref="Precheck"/> 非零退出时本次不投递；<see cref="ReuseSession"/> 让提醒直接续到当前会话；
/// <see cref="MissedRunGraceMinutes"/> 超过多少分钟的错点直接跳过（只记录）。</para>
/// </summary>
public sealed record CronJob(
    string Id, string Cron, string Prompt, bool Enabled,
    DateTimeOffset? NextRun, DateTimeOffset? LastRun, string Workspace = "", string Name = "",
    string? Precheck = null, bool ReuseSession = false, int MissedRunGraceMinutes = 0,
    string Trigger = "cron", string? Task = null, string? Script = null,
    string Input = "", IReadOnlyList<string>? Channels = null,
    bool RunAgent = false, string? AgentPrompt = null, int? AgentTimeoutMs = null,
    CronJobAction? Action = null,
    // 运行态（对齐 ChatACP CronJobState.lastStatus / detail）：只留在进程内存里，
    // 不写入 cron.json（ChatACP 重启后同样清空），由 SetJobState 触发刷新。
    string? LastStatus = null, string? Detail = null)
{
    /// <summary>脚本跑完后是否把日志路径交给 agent 分析（<see cref="CronAgentChannel"/>）。</summary>
    public bool HasAgentSegment => CronAgentPrompt.ShouldRun(RunAgent, AgentPrompt);

    /// <summary>
    /// 是否声明了推送渠道：空 = 不推送（对齐 ChatACP <c>channels: []</c>）；
    /// <c>*</c> / <c>@all</c> = 全部启用渠道。
    /// </summary>
    public bool WantsPush => Channels is { Count: > 0 };

    /// <summary>主回合后触发（<c>turn</c>）时不参与 cron 计时。</summary>
    public bool IsTurn => string.Equals(Trigger, "turn", StringComparison.OrdinalIgnoreCase);

    /// <summary>脚本输入模式；空串按触发方式归一化为 none / primaryOutput。</summary>
    public string EffectiveInput =>
        !string.IsNullOrEmpty(Input)
            ? Input
            : IsTurn
                ? "primaryOutput"
                : "none";
}

/// <summary>
/// 到点执行的动作（2026-12-17）：任务 2 / 3 用 <c>jobToggle</c> 直接启停任务 1。
/// 不跑脚本、不开 agent 回合；首版只接受 <c>jobToggle</c>。
/// </summary>
public sealed record CronJobAction(string Kind, string TargetId, bool Enabled)
{
    public const string JobToggle = "jobToggle";

    public static CronJobAction? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var kind = o["kind"] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : null;
        if (string.IsNullOrWhiteSpace(kind)) return null;
        var target = o["targetId"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;
        var enabled = o["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var flag) && flag;
        return new CronJobAction(kind.Trim(), target?.Trim() ?? "", enabled);
    }

    public JsonObject ToJson() => new()
    {
        ["kind"] = Kind,
        ["targetId"] = TargetId,
        ["enabled"] = Enabled,
    };
}

/// <summary>目标为 Agent 的一次到点派发的去向。</summary>
public enum CronSuperOutcome
{
    /// <summary>已在 Super 会话开了一轮回合。</summary>
    Sent,

    /// <summary>Super 正在跑回合 / 暂未接受：已进入延迟派发队列。</summary>
    Queued,

    /// <summary>无窗口宿主 / 模型未就绪 / 提示词为空：本拍到点放弃。</summary>
    Unavailable,
}

public sealed record CronSuperDispatch(CronSuperOutcome Outcome, string? Reason = null);

/// <summary>一次被跳过的 cron 投递（F6：precheck 非零 / 错过宽限），供面板与日志展示。</summary>
public sealed record CronSkipRecord(string JobId, string Workspace, string Reason, DateTimeOffset At);

/// <summary>
/// 自动化运行事件（对齐 ChatACP <c>validationEvent</c> 的 level + message）：
/// level 取 <c>info</c> / <c>success</c> / <c>warn</c> / <c>error</c>；
/// SessionId / TurnId 用来把事件贴回触发它的会话（定时作业为空 → 当前会话）。
/// </summary>
public sealed record AutomationEvent(CronJob Job, string Level, string Message,
    string? SessionId = null, int? TurnId = null);

/// <summary>auto-continue 判定结果；<see cref="Continue"/> 为 true 时 <see cref="Prompt"/> 是要重发的提示。</summary>
public sealed record AutoContinueDecision(bool Continue, string? Prompt, string Reason);

/// <summary>工作区 git 快照；git 缺失或非仓库时 <see cref="Available"/> 为 false 并带 <see cref="Error"/>。</summary>
public sealed record GitSnapshot(bool Available, string? Head, string? Branch, int ChangedFiles, string? DiffStat, string? Porcelain, string? Error);

/// <summary>
/// 自动化聚合（plan §4.9）：cron 调度 + 任务执行 + auto-continue 判定 + git 快照 + 飞书推送 + 上下文构建。
///
/// 配置只读共用来源（§11-8）：auto-continue 读 <c>~/.chatacp/auto-continue.json</c>、
/// webhook 读 <c>agents.json</c>；cron 作业写桌面版自己的 <c>~/.chatacp/cron.json</c>。
///
/// cron 的存储与计时器是进程级共享的：每个工作区一个服务实例只负责「显示自己的作业 + 接收到点事件」，
/// 作业带工作区目标，由唯一调度所有者按目标投递。这样两个驻留工作区不会各触发一次、也不会互相覆盖配置。
/// </summary>
public sealed class AutomationService : IAsyncDisposable
{
    private const int GitTimeoutMs = 20_000;
    /// <summary>一次上下文构建里 4 条 git 命令的整体时间预算（单条仍受 GitTimeoutMs 限制）。</summary>
    private const int GitSnapshotBudgetMs = 30_000;

    // ── cron 共享存储由 AutomationCronHost 持有（B4-2：组合根注册单例）──
    private const int SkipLogLimit = 50;
    internal const int SchedulerIntervalMs = 20_000;
    internal static AutomationCronHost Host => AutomationCronHost.Current;

    /// <summary>自动化目标直选 Agent 的 sentinel（2026-12-16 设计）：存进既有 Workspace 字段。</summary>
    public const string SuperTarget = CronTargets.SuperTarget;

    /// <summary>所有工作区的 sentinel：只用于主 turn 作业（2026-12-17 决策）。</summary>
    public const string AllWorkspacesTarget = CronTargets.AllWorkspacesTarget;

    /// <summary>全局控制作业（启停其它作业）的内部 sentinel；界面不显示工作区。</summary>
    public const string ControlTarget = CronTargets.ControlTarget;

    /// <summary>目标是否是 Agent（大小写不敏感，忽略尾部分隔符）。</summary>
    public static bool IsSuperTarget(string? workspace) => CronTargets.IsSuperTarget(workspace);

    /// <summary>目标是否是「所有工作区」（仅主 turn 有效）。</summary>
    public static bool IsAllWorkspacesTarget(string? workspace) => CronTargets.IsAllWorkspacesTarget(workspace);

    /// <summary>目标是否是全局控制作业（启停其它作业）。</summary>
    public static bool IsControlTarget(string? workspace) => CronTargets.IsControlTarget(workspace);

    /// <summary>跨工作区目标：只含 @all（主 turn）。</summary>
    public static bool IsCrossWorkspaceTarget(string? workspace) => CronTargets.IsCrossWorkspaceTarget(workspace);

    /// <summary>
    /// 跨工作区作业的脚本路径校验：相对路径会随触发工作区变化，只允许绝对路径。
    /// 返回 null 表示通过；否则返回可直接展示的错误文案。
    /// </summary>
    public static string? ValidateCrossWorkspaceScript(string? workspace, string? script) =>
        CronTargets.ValidateCrossWorkspaceScript(workspace, script);

    /// <summary>到点是否交给 Super 回合派发（只剩 @super）。</summary>
    public static bool IsGlobalTarget(string? workspace) => CronTargets.IsGlobalTarget(workspace);
    /// <summary>cron 目标为 Super 时的派发去向（窗口注入；生产只有一个窗口）。</summary>
    public static Func<CronJob, CancellationToken, Task<CronSuperDispatch>>? SuperTurn { get; set; }

    private readonly string _cwd;
    private readonly Action<string>? _log;
    private readonly TaskRunner _tasks;

    public AutomationService(string cwd, Action<string>? log = null)
    {
        _cwd = cwd;
        _log = log;
        _tasks = new TaskRunner(cwd, log);
        lock (Host.Gate)
        {
            Host.Owners.RemoveAll(w =>
            {
                if (!w.TryGetTarget(out var target)) return true;
                return ReferenceEquals(target, this);
            });
            Host.Owners.Add(new WeakReference<AutomationService>(this));
            Host.KnownWorkspaces.Add(Normalize(cwd));
            EnsureCronLoadedLocked();
        }
    }

    /// <summary>共享 cron 文件：只保留全局 / 特殊目标作业；具体工作区作业在各自工作区。</summary>
    public static string CronPath => Path.Combine(SharedConfig.Home, "cron.json");

    /// <summary>工作区级任务定义：<c>&lt;workspace&gt;/.vscode/.wci/automation/jobs.json</c>（SSH 模式在远端工作区）。</summary>
    public static string WorkspaceJobsPath(string workspace) =>
        Path.Combine(workspace, ".vscode", ".wci", "automation", "jobs.json");

    private static bool IsWorkspaceScoped(CronJob job) =>
        !string.IsNullOrWhiteSpace(job.Workspace)
        && !IsSuperTarget(job.Workspace)
        && !IsAllWorkspacesTarget(job.Workspace)
        && !IsControlTarget(job.Workspace);

    private static bool SafeWorkspaceDirExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return WorkspaceStore.DirectoryExists(path); }
        catch (Exception) { return false; }
    }

    /// <summary>本实例负责的工作区根（邮箱等外部事件按路径找实例时用）。</summary>
    public string Cwd => _cwd;

    /// <summary>找该工作区当前驻留的实例；没有（窗口未打开 / 已释放）返回 null。</summary>
    public static AutomationService? FindByWorkspace(string cwd)
    {
        var target = Normalize(cwd);
        lock (Host.Gate)
        {
            foreach (var weak in Host.Owners)
            {
                if (!weak.TryGetTarget(out var owner)) continue;
                if (string.Equals(Normalize(owner.Cwd), target, StringComparison.OrdinalIgnoreCase))
                    return owner;
            }
        }
        return null;
    }

    public IReadOnlyList<CronJob> Jobs
    {
        get
        {
            lock (Host.Gate)
            {
                EnsureCronLoadedLocked();
                return Host.Jobs.Where(Owns).ToList();
            }
        }
    }

    /// <summary>该实例是否负责这条作业（作业未标工作区时按「本工作区」显示）。</summary>
    private bool Owns(CronJob job) =>
        !IsGlobalTarget(job.Workspace)
        && (string.IsNullOrEmpty(job.Workspace)
            || string.Equals(Normalize(job.Workspace), Normalize(_cwd), StringComparison.OrdinalIgnoreCase));

    /// <summary>任务执行器（<c>.vscode/tasks.json</c> 的 shell/process 任务；面板直接驱动）。</summary>
    public TaskRunner Tasks => _tasks;

    /// <summary>Validation 配置（读写 <c>agents.json</c> 的 <c>validation</c> 段）。</summary>
    public ValidationSettings LoadValidation() => ValidationSettings.Load();

    /// <summary>保存 Validation 配置；写盘失败返回 false（原因由 <see cref="SharedConfig.SaveFailureText"/> 给出）。</summary>
    public bool SaveValidation(ValidationSettings settings) => settings.Save();

    /// <summary>按当前配置跑一次 Validation（source=task → tasks.json；source=script → 直接命令）。</summary>
    public Task<ValidationResult> RunValidationAsync(ValidationSettings settings) =>
        settings.RunAsync(_cwd, _log);

    public event Action? Changed;

    /// <summary>到点事件：谁订阅谁负责真正跑，服务本身只负责计时与重算 NextRun。</summary>
    public event Action<CronJob>? JobFired;

    /// <summary>
    /// 运行事件（脚本完成 / agent 段 / 推送结果 / 跳过）：订阅方负责写会话流；
    /// 回调可能来自后台线程，订阅方自行回 UI 线程。
    /// </summary>
    public event Action<AutomationEvent>? EventRaised;

    /// <summary>事件文案里的作业名：与卡片标题同口径（名称缺失用 id）。</summary>
    private static string JobName(CronJob job) => string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name;

    /// <summary>发一条运行事件（对齐 ChatACP <c>validationEvent</c>）；订阅方异常不影响作业执行。</summary>
    private void Emit(CronJob job, string level, string message, string? sessionId = null, int? turnId = null)
    {
        try { EventRaised?.Invoke(new AutomationEvent(job, level, message, sessionId, turnId)); }
        catch (Exception ex) { _log?.Invoke($"[automation] 事件回调异常：{ex.GetType().Name}"); }
    }

    /// <summary>
    /// 更新作业的运行态（lastStatus / detail，对齐 ChatACP <c>emitStateChange</c>）：
    /// 只改内存共享表，不落盘；更新后通知面板刷新。
    /// </summary>
    private CronJob SetJobState(CronJob job, string? status, string? detail = null, bool keepDetail = false,
        string? sessionId = null)
    {
        CronJob updated;
        string resolvedDetail;
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var target = Normalize(job.Workspace);
            var index = Host.Jobs.FindIndex(j => j.Id == job.Id
                && string.Equals(Normalize(j.Workspace), target, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                resolvedDetail = detail ?? "";
                updated = job with { LastStatus = status, Detail = keepDetail ? job.Detail : detail };
            }
            else
            {
                var current = Host.Jobs[index];
                resolvedDetail = keepDetail ? current.Detail ?? "" : detail ?? "";
                updated = current with
                {
                    LastStatus = status,
                    Detail = keepDetail ? current.Detail : detail,
                };
                Host.Jobs[index] = updated;
            }
        }
        RecordTurnSessionStatus(sessionId, job, status, resolvedDetail);
        NotifyShared();
        return updated;
    }

    /// <summary>
    /// agent 段通道：由窗口注入（把提示词投给本工作区的会话，等回合结束取最终回答）。
    /// 未注入（无窗口 / 探针无 UI）时 agent 段按 <c>skipped: agent 通道未就绪</c> 处理，不静默跑空。
    /// </summary>
    public Func<CronAgentRequest, CancellationToken, Task<CronAgentResult>>? RunAgentPrompt { get; set; }

    /// <summary>
    /// turn 校验失败回传原会话的通道（由窗口注入）。对齐 ChatACP ValidationOracle 的 fix 回合：
    /// 把失败日志路径交给原会话，等 agent 修完这一轮再复检；未注入（无窗口 / 探针）时跳过回传。
    /// </summary>
    public Func<TurnFixRequest, CancellationToken, Task<CronAgentResult>>? TurnFixPrompt { get; set; }

    // ─────────────────────────── cron（cronScheduler.ts + cronConfig.ts） ───────────────────────────

    public CronJob AddJob(string id, string cron, string prompt, bool enabled = true)
    {
        CronJob job;
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var index = Host.Jobs.FindIndex(j => j.Id == id
                && string.Equals(Normalize(j.Workspace), Normalize(_cwd), StringComparison.OrdinalIgnoreCase));
            var last = index >= 0 ? Host.Jobs[index].LastRun : null;
            Host.KnownWorkspaces.Add(Normalize(_cwd));
            job = new CronJob(id, cron, prompt, enabled, enabled ? NextOrNull(cron, _log) : null, last, Normalize(_cwd));
            if (index >= 0) Host.Jobs[index] = job;
            else Host.Jobs.Add(job);
            Host.DeletedKeys.Remove(CronKey(job));
            PersistLocked();
        }
        NotifyOwners();
        return job;
    }

    public bool RemoveJob(string id)
    {
        bool removed;
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var keys = Host.Jobs.Where(j => j.Id == id && Owns(j)).Select(CronKey).ToList();
            removed = Host.Jobs.RemoveAll(j => j.Id == id && Owns(j)) > 0;
            if (removed)
            {
                foreach (var key in keys) Host.DeletedKeys.Add(key);
                PersistLocked();
            }
        }
        if (removed) NotifyOwners();
        return removed;
    }

    // ─────────────────── 顶层自动化页：跨工作区的共享作业面 ───────────────────

    /// <summary>全部工作区的作业（自动化任务页按工作区标注展示，不按当前工作区过滤）。</summary>
    public static IReadOnlyList<CronJob> AllJobs
    {
        get
        {
            lock (Host.Gate)
            {
                EnsureCronLoadedLocked();
                return Host.Jobs.ToList();
            }
        }
    }

    /// <summary>新增或更新一条作业（按 id + 工作区定位）。返回落盘后的作业。</summary>
    public static CronJob UpsertJob(string id, string name, string cron, string prompt, string workspace,
        bool enabled = true, string? precheck = null, bool reuseSession = false, int missedRunGraceMinutes = 0,
        string trigger = "cron", string? task = null, string? script = null, string input = "",
        IReadOnlyList<string>? channels = null, bool runAgent = false, string? agentPrompt = null,
        int? agentTimeoutMs = null, CronJobAction? action = null)
    {
        if (ValidateCrossWorkspaceScript(workspace, script) is { } scriptError)
            throw new ArgumentException(scriptError, nameof(script));
        CronJob job;
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var target = Normalize(workspace);
            if (target.Length > 0) Host.KnownWorkspaces.Add(target);
            var index = Host.Jobs.FindIndex(j => j.Id == id
                && string.Equals(Normalize(j.Workspace), target, StringComparison.OrdinalIgnoreCase));
            var last = index >= 0 ? Host.Jobs[index].LastRun : null;
            var triggerKind = string.Equals(trigger, "turn", StringComparison.OrdinalIgnoreCase) ? "turn" : "cron";
            job = new CronJob(id, cron, prompt, enabled,
                enabled && triggerKind == "cron" ? NextOrNull(cron) : null, last, target, name,
                string.IsNullOrWhiteSpace(precheck) ? null : precheck.Trim(), reuseSession,
                Math.Max(0, missedRunGraceMinutes), triggerKind,
                string.IsNullOrWhiteSpace(task) ? null : task.Trim(),
                string.IsNullOrWhiteSpace(script) ? null : script.Trim(),
                string.IsNullOrWhiteSpace(input) ? "" : input.Trim(),
                channels is { Count: > 0 } ? [.. channels] : null,
                runAgent,
                string.IsNullOrWhiteSpace(agentPrompt) ? null : agentPrompt,
                agentTimeoutMs is { } t && t > 0 ? t : null,
                action);
            if (index >= 0) Host.Jobs[index] = job;
            else Host.Jobs.Add(job);
            Host.DeletedKeys.Remove(CronKey(job));
            PersistLocked();
        }
        NotifyOwners();
        return job;
    }

    /// <summary>删除指定工作区的作业（id 在不同工作区可重复，不能只按 id 删）。</summary>
    public static bool DeleteJob(string id, string workspace)
    {
        bool removed;
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var target = Normalize(workspace);
            if (target.Length > 0) Host.KnownWorkspaces.Add(target);
            removed = Host.Jobs.RemoveAll(j => j.Id == id
                && string.Equals(Normalize(j.Workspace), target, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                // 写盘时会重新读磁盘合并；不记墓碑的话，刚删掉的作业会被磁盘副本加回来。
                Host.DeletedKeys.Add(target + "|" + id);
                PersistLocked();
            }
        }
        if (removed) NotifyOwners();
        return removed;
    }

    public static void SetJobEnabled(string id, string workspace, bool enabled)
    {
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var target = Normalize(workspace);
            var index = Host.Jobs.FindIndex(j => j.Id == id
                && string.Equals(Normalize(j.Workspace), target, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;
            var job = Host.Jobs[index];
            Host.Jobs[index] = job with
            {
                Enabled = enabled,
                NextRun = enabled && !job.IsTurn ? NextOrNull(job.Cron) : null,
            };
            PersistLocked();
        }
        NotifyOwners();
    }

    /// <summary>立即触发一次（不改下次计划）：落到目标工作区的 JobFired，与到点路径同一处理。</summary>
    public static bool FireNow(string id, string workspace)
    {
        CronJob fired;
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var target = Normalize(workspace);
            var index = Host.Jobs.FindIndex(j => j.Id == id
                && string.Equals(Normalize(j.Workspace), target, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return false;
            fired = Host.Jobs[index] with { LastRun = DateTimeOffset.Now };
            Host.Jobs[index] = fired;
            PersistLocked();
        }
        NotifyOwners();
        if (fired.Action is { } action) { _ = Task.Run(() => ApplyJobAction(fired, action)); return true; }
        if (IsAllWorkspacesTarget(fired.Workspace) && !fired.IsTurn) return false;
        if (fired.IsTurn && IsAllWorkspacesTarget(fired.Workspace))
        {
            // @all 没有自己的所属工作区：优先交给有最近主输出的实例，否则交给任意注入了
            // 会话输入提供者的实例（它能看到所有驻留工作区的会话），最后退回首个驻留实例。
            AutomationService? primaryOwner = null;
            AutomationService? fallback = null;
            lock (Host.Gate)
            {
                foreach (var reference in Host.Owners)
                {
                    if (!reference.TryGetTarget(out var candidate)) continue;
                    fallback ??= candidate;
                    if (candidate.LastPrimaryOutput is not null)
                    {
                        primaryOwner = candidate;
                        break;
                    }
                    if (primaryOwner is null && candidate.TurnRunNowInputProvider is not null)
                        primaryOwner = candidate;
                }
            }
            primaryOwner ??= fallback;
            if (primaryOwner is null) return false;
            _ = primaryOwner.FireTurnJobAsync(fired);
            return true;
        }
        if (IsGlobalTarget(fired.Workspace))
        {
            _ = Task.Run(() => DispatchSuperAsync(fired));
            return true;
        }
        var owner = OwnerFor(fired);
        if (owner is null) return false;
        if (fired.IsTurn)
        {
            _ = owner.FireTurnJobAsync(fired);
            return true;
        }
        if (!string.IsNullOrWhiteSpace(fired.Task) || !string.IsNullOrWhiteSpace(fired.Script))
        {
            _ = Task.Run(() => owner.ExecuteCronJobAsync(fired));
            return true;
        }
        try { owner.JobFired?.Invoke(fired); }
        catch (Exception ex) { owner._log?.Invoke($"[automation] 手动触发异常：{ex.GetType().Name}"); }
        return true;
    }

    public void SetJobEnabled(string id, bool enabled)
    {
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var index = Host.Jobs.FindIndex(j => j.Id == id && Owns(j));
            if (index < 0) return;
            var job = Host.Jobs[index];
            Host.Jobs[index] = job with
            {
                Enabled = enabled,
                NextRun = enabled && !job.IsTurn ? NextOrNull(job.Cron, _log) : null,
                // 旧作业没有目标：启用时绑定到当前工作区，之后的触发不会再落到所有工作区。
                Workspace = string.IsNullOrEmpty(job.Workspace) ? Normalize(_cwd) : job.Workspace,
            };
            PersistLocked();
        }
        NotifyOwners();
    }

    /// <summary>启动进程级唯一调度（20s 一次）；B4-2 后转发到组合根托管的 <see cref="AutomationCronHost"/>。</summary>
    public void StartScheduler() => Host.Start();

    internal static void Tick()
    {
        List<CronJob> fired;
        List<(CronJob Job, string Reason)> missed = [];
        try
        {
            var now = DateTimeOffset.Now;
            fired = [];
            lock (Host.Gate)
            {
                EnsureCronLoadedLocked();
                for (var i = 0; i < Host.Jobs.Count; i++)
                {
                    var job = Host.Jobs[i];
                    if (!job.Enabled || job.NextRun is null || now < job.NextRun.Value) continue;
                    // F6：错点超过宽限只记录，不补发（避免休眠 / 断网恢复后一次性刷屏）。
                    var overdue = now - job.NextRun.Value;
                    if (job.MissedRunGraceMinutes > 0 && overdue > TimeSpan.FromMinutes(job.MissedRunGraceMinutes))
                    {
                        var rescheduled = job with { NextRun = NextOrNull(job.Cron) };
                        Host.Jobs[i] = rescheduled;
                        missed.Add((rescheduled,
                            $"Missed the grace window (late by {overdue.TotalMinutes:F1} min > {job.MissedRunGraceMinutes})"));
                        continue;
                    }
                    var updated = job with { LastRun = now, NextRun = NextOrNull(job.Cron) };
                    Host.Jobs[i] = updated;
                    fired.Add(updated);
                }
                if (fired.Count > 0 || missed.Count > 0) PersistLocked();
            }
        }
        catch (Exception ex)
        {
            LogOwners($"[automation] cron 检查异常：{ex.GetType().Name}");
            return;
        }

        foreach (var (job, reason) in missed) RecordSkip(job, reason);
        if (fired.Count == 0) return;
        // 事件在锁外触发，避免订阅方回调里再进锁造成死锁。
        NotifyOwners();
        foreach (var job in fired)
        {
            // 启停作业动作不依赖工作区 / agent：全局执行，不参与 @super / @all 的派发匹配。
            if (job.Action is { } action)
            {
                _ = Task.Run(() => ApplyJobAction(job, action));
                continue;
            }
            if (IsAllWorkspacesTarget(job.Workspace) && !job.IsTurn)
            {
                RecordSkip(job, "@all is only supported for primary turn triggers");
                continue;
            }
            if (IsGlobalTarget(job.Workspace))
            {
                _ = Task.Run(() => DispatchSuperAsync(job));
                continue;
            }
            var owner = OwnerFor(job);
            if (owner is null)
            {
                LogOwners($"[automation] cron {job.Id} 到点，但目标工作区未驻留（{job.Workspace}）");
                continue;
            }
            // F6：precheck 非零不投递；进程由后台跑，避免拖慢下一轮计时。
            if (!string.IsNullOrWhiteSpace(job.Precheck))
            {
                var target = owner;
                _ = Task.Run(async () =>
                {
                    var code = await CronPrecheck.RunAsync(job.Precheck!, 60_000).ConfigureAwait(false);
                    if (code != 0)
                    {
                        RecordSkip(job, $"precheck exited with code {code}");
                        return;
                    }
                    Dispatch(target, job);
                });
                continue;
            }
            Dispatch(owner, job);
        }
    }

    /// <summary>Super 目标到点：交给窗口注入的 Hook；本方法只做日志与跳过记录。</summary>
    private static async Task DispatchSuperAsync(CronJob job)
    {
        if (SuperTurn is not { } hook)
        {
            RecordSkip(job, "Coordinator channel not ready (no window host)");
            return;
        }
        try
        {
            var result = await hook(job, CancellationToken.None).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case CronSuperOutcome.Sent:
                    LogOwners($"[automation] cron {job.Id} 到点 → Coordinator 已开回合");
                    break;
                case CronSuperOutcome.Queued:
                    LogOwners($"[automation] cron {job.Id} 到点 → Coordinator 忙，已排队");
                    break;
                default:
                    RecordSkip(job, result.Reason ?? "Coordinator is not ready");
                    break;
            }
        }
        catch (Exception ex)
        {
            RecordSkip(job, "Coordinator dispatch failed: " + ex.GetType().Name);
        }
    }

    /// <summary>延迟队列丢弃条目（过期 / 超上限）时上报，自动化面板的跳过记录可见。</summary>
    public static void ReportSuperSkip(string jobId, string reason)
    {
        lock (Host.Gate)
        {
            Host.SkipLog.Add(new CronSkipRecord(jobId, SuperTarget, reason, DateTimeOffset.Now));
            if (Host.SkipLog.Count > SkipLogLimit) Host.SkipLog.RemoveRange(0, Host.SkipLog.Count - SkipLogLimit);
        }
        LogOwners($"[automation] cron {jobId} 跳过：{reason}");
    }

    /// <summary>有 task / script 的 cron 作业跑脚本；否则维持提醒。</summary>
    private static void Dispatch(AutomationService owner, CronJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.Task) || !string.IsNullOrWhiteSpace(job.Script))
        {
            // 执行异常必须落地：Task.Run 里未观察的异常会让作业「到点但无日志、无产物」。
            _ = Task.Run(async () =>
            {
                try { await owner.ExecuteCronJobAsync(job).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    owner._log?.Invoke($"[automation] cron {job.Id} 执行异常：{ex.GetType().Name}: {ex.Message}");
                }
            });
            return;
        }
        Fire(owner, job);
    }

    private static void Fire(AutomationService owner, CronJob job)
    {
        try { owner.JobFired?.Invoke(job); }
        catch (Exception ex) { owner._log?.Invoke($"[automation] JobFired 处理异常：{ex.GetType().Name}"); }
    }

    // ─────────────────── turn 触发（cronScheduler.ts onPrimaryTurn） ───────────────────

    /// <summary>某个会话最近一次主回合后任务的状态：按会话 ID 独立保存，多个会话互不覆盖。</summary>
    public sealed record TurnSessionStatus(string JobId, string JobName, string Status, string Detail,
        DateTimeOffset At);

    /// <summary>最后一次成功主回合的输出（上限 200,000 字符，对齐 ChatACP）。</summary>
    public sealed record PrimaryTurnOutput(string Text, int TurnId, string? SessionId, DateTimeOffset At,
        string? AgentName = null);

    /// <summary>turn 校验失败后回传原会话的请求：只带日志路径，不内联日志正文。</summary>
    public sealed record TurnFixRequest(string JobId, string Workspace, string SessionId, string Prompt,
        string LogPath, int TimeoutMs);

    private const int LastPrimaryOutputMax = 200_000;
    private PrimaryTurnOutput? _lastPrimaryOutput;
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _runningJobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TurnSessionStatus> _turnSessionStatus = new(StringComparer.Ordinal);

    /// <summary>当前工作区生效的已启用主回合后任务（本工作区 + 所有工作区的 <c>@all</c>）。</summary>
    public IReadOnlyList<CronJob> ActiveTurnJobs
    {
        get
        {
            lock (Host.Gate)
            {
                EnsureCronLoadedLocked();
                return Host.Jobs
                    .Where(j => j.Enabled && j.IsTurn && (Owns(j) || IsAllWorkspacesTarget(j.Workspace)))
                    .ToList();
            }
        }
    }

    /// <summary>取某个会话最近一次主回合后任务状态；没有运行记录返回 false。</summary>
    public bool TryGetTurnSessionStatus(string? sessionId, out TurnSessionStatus status)
    {
        status = null!;
        if (string.IsNullOrEmpty(sessionId)) return false;
        return _turnSessionStatus.TryGetValue(sessionId, out status!);
    }

    private void RecordTurnSessionStatus(string? sessionId, CronJob job, string? status, string? detail = null)
    {
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(status)) return;
        _turnSessionStatus[sessionId] = new TurnSessionStatus(job.Id, JobName(job), status,
            detail ?? "", DateTimeOffset.Now);
    }

    /// <summary>
    /// 手动「直接运行」turn 作业时取脚本正文的来源：参数是作业目标工作区（含 <c>@all</c>）。
    /// 窗口宿主注入后，从该工作区已激活且最近回合完成的会话里取最后一条回答；返回 null 表示没有可用会话。
    /// 未注入（无窗口 / 探针）时回退到进程内最近一次主输出。
    /// </summary>
    public Func<string, Task<PrimaryTurnOutput?>>? TurnRunNowInputProvider { get; set; }

    /// <summary>没有激活会话、也没有历史主输出时，手动运行喂给脚本的默认正文。</summary>
    public const string DefaultTurnRunNowInput = "(no active session)";

    public PrimaryTurnOutput? LastPrimaryOutput
    {
        get { lock (Host.Gate) return _lastPrimaryOutput; }
    }

    /// <summary>
    /// 成功用户回合结束：记录主输出，按启用顺序串行执行本工作区的 turn 作业。
    /// 前一条失败不打断后一条；没有脚本目标的作业维持 <see cref="JobFired"/> 提醒。
    /// </summary>
    public async Task OnPrimaryTurnAsync(string agentText, int turnId, string? sessionId = null,
        string? agentName = null)
    {
        // 比对 ChatACP：落盘的 lastPrimaryOutput 截断到 200K，但本回合触发的作业拿到完整正文。
        var text = agentText;
        var stored = text.Length > LastPrimaryOutputMax ? text[..LastPrimaryOutputMax] : text;
        lock (Host.Gate)
            _lastPrimaryOutput = new PrimaryTurnOutput(stored, turnId, sessionId, DateTimeOffset.Now, agentName);

        List<CronJob> jobs;
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            jobs = Host.Jobs.Where(j => j.Enabled && j.IsTurn && (Owns(j) || IsAllWorkspacesTarget(j.Workspace))).ToList();
        }
        if (jobs.Count == 0) return;

        await _turnGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var job in jobs)
            {
                try
                {
                    await ExecuteTurnJobAsync(job, text, turnId, sessionId, agentName).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[automation] turn 作业 {job.Id} 异常：{ex.GetType().Name}");
                    RecordTurnSessionStatus(sessionId, job, "error", ex.Message);
                    NotifyShared();
                    Emit(job, "error", $"Job {JobName(job)}: turn trigger failed — {ex.Message}", sessionId, turnId);
                }
            }
        }
        finally
        {
            _turnGate.Release();
        }
    }

    /// <summary>
    /// 手动触发一条 turn 作业（不依赖调度）：先问窗口宿主「该工作区已激活且最近回合完成的会话」最后一条回答，
    /// 没有就用默认正文；未注入宿主（无窗口 / 探针）时回退到进程内最近一次主输出。
    /// </summary>
    public async Task FireTurnJobAsync(CronJob job)
    {
        PrimaryTurnOutput? source;
        string text;
        var fallbackInput = false;
        if (TurnRunNowInputProvider is { } provider)
        {
            try
            {
                source = await provider(job.Workspace).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[automation] turn {job.Id} 手动运行取会话输入失败：{ex.GetType().Name}");
                source = null;
            }
            fallbackInput = string.IsNullOrEmpty(source?.Text);
            text = fallbackInput ? DefaultTurnRunNowInput : source!.Text;
        }
        else
        {
            source = LastPrimaryOutput;
            fallbackInput = string.IsNullOrEmpty(source?.Text);
            text = fallbackInput ? DefaultTurnRunNowInput : source!.Text;
        }
        await ExecuteTurnJobAsync(job, text, source?.TurnId ?? 0, source?.SessionId, source?.AgentName,
                fallbackInput, allowAutoFix: false)
            .ConfigureAwait(false);
    }

    /// <summary>执行启停作业动作：不跑 task / script / agent，只切换目标作业的 enabled。</summary>
    private static void ApplyJobAction(CronJob job, CronJobAction action)
    {
        try
        {
            if (!string.Equals(action.Kind, CronJobAction.JobToggle, StringComparison.OrdinalIgnoreCase))
            {
                LogOwners($"[automation] {job.Id} 动作类型不受支持：{action.Kind}");
                return;
            }
            if (string.IsNullOrWhiteSpace(action.TargetId)
                || string.Equals(action.TargetId, job.Id, StringComparison.Ordinal))
            {
                LogOwners($"[automation] {job.Id} 启停目标无效：{action.TargetId}");
                return;
            }
            CronJob? target;
            lock (Host.Gate)
            {
                EnsureCronLoadedLocked();
                target = Host.Jobs.FirstOrDefault(j => string.Equals(j.Id, action.TargetId, StringComparison.Ordinal)
                    && IsAllWorkspacesTarget(j.Workspace));
            }
            if (target is null)
            {
                LogOwners($"[automation] {job.Id} 启停目标不存在：{action.TargetId}");
                return;
            }
            SetJobEnabled(target.Id, target.Workspace, action.Enabled);
            LogOwners($"[automation] {job.Id} 已{(action.Enabled ? "启用" : "停用")}作业 {target.Id}");
        }
        catch (Exception ex)
        {
            LogOwners($"[automation] {job.Id} 启停动作失败：{ex.GetType().Name}");
        }
    }

    /// <summary>cron 到点的脚本作业；<c>input=primaryOutput</c> 时喂最近一次主输出。</summary>
    public async Task ExecuteCronJobAsync(CronJob job)
    {
        if (job.Action is { } action)
        {
            ApplyJobAction(job, action);
            return;
        }
        var key = job.Id + "|" + Normalize(job.Workspace);
        if (!_runningJobs.TryAdd(key, 0))
        {
            _log?.Invoke($"[automation] cron 作业 {job.Id} 上一次仍在运行，跳过本次触发");
            Emit(job, "warn", $"Job {JobName(job)}: the previous run is still going; skipped this trigger");
            return;
        }
        try
        {
            SetJobState(job, "running");
            var primary = job.EffectiveInput == "primaryOutput" ? LastPrimaryOutput?.Text : null;
            await ExecuteJobAsync(job, primary, null, null).ConfigureAwait(false);
        }
        finally
        {
            _runningJobs.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 执行一条 turn 作业：同一作业上一次仍在跑时跳过（对齐 ChatACP <c>sj.running</c> 的门闩，避免串行队列堆重复运行）；
    /// 开跑前把 lastRun 写回共享表，自动化页能看到最近一次触发时间。
    /// </summary>
    private async Task ExecuteTurnJobAsync(CronJob job, string primaryText, int turnId, string? sessionId,
        string? agentName = null, bool fallbackInput = false, bool allowAutoFix = true)
    {
        var key = job.Id + "|" + Normalize(job.Workspace);
        if (!_runningJobs.TryAdd(key, 0))
        {
            _log?.Invoke($"[automation] turn 作业 {job.Id} 上一次仍在运行，跳过本次触发");
            Emit(job, "warn", $"Job {JobName(job)}: the previous run is still going; skipped this trigger", sessionId, turnId);
            return;
        }
        try
        {
            MarkJobRun(job, sessionId);
            await ExecuteJobAsync(job, primaryText, turnId, sessionId, agentName, fallbackInput, allowAutoFix)
                .ConfigureAwait(false);
        }
        finally
        {
            _runningJobs.TryRemove(key, out _);
        }
    }

    /// <summary>把一次 turn 触发的 lastRun 与 running 状态写回进程级共享表（与 cron / 手动触发同一字段）。</summary>
    private void MarkJobRun(CronJob job, string? sessionId)
    {
        lock (Host.Gate)
        {
            EnsureCronLoadedLocked();
            var target = Normalize(job.Workspace);
            var index = Host.Jobs.FindIndex(j => j.Id == job.Id
                && string.Equals(Normalize(j.Workspace), target, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                Host.Jobs[index] = Host.Jobs[index] with
                {
                    LastRun = DateTimeOffset.Now,
                    LastStatus = "running",
                    Detail = null,
                };
                PersistLocked();
            }
        }
        RecordTurnSessionStatus(sessionId, job, "running");
        NotifyOwners();
    }

    /// <summary>
    /// 给自动化子进程注入影子仓库坐标。<c>CHATACP_SHADOW_AVAILABLE=0</c> 表示「拿不到」，
    /// 脚本必须据此 SKIP，不能当成「没有变更」。
    /// </summary>
    private void AddShadowEnv(Dictionary<string, string> env)
    {
        var workspace = _cwd;
        try { workspace = Path.GetFullPath(_cwd); } catch (Exception) { /* 保留原值 */ }
        var root = TurnHistoryService.RootFor(workspace);
        var gitDir = Path.Combine(root, "shadow.git");
        var state = Path.Combine(root, "state.json");
        env["CHATACP_WORKSPACE"] = workspace;
        env["CHATACP_TURN_HISTORY_ROOT"] = root;
        env["CHATACP_SHADOW_GIT"] = gitDir;
        env["CHATACP_SHADOW_INDEX"] = Path.Combine(root, "shadow.index");
        env["CHATACP_SHADOW_STATE"] = state;
        env["CHATACP_SHADOW_AVAILABLE"] =
            Directory.Exists(gitDir) && File.Exists(state) ? "1" : "0";
    }

    /// <summary>
    /// turn 校验失败的回传回合：调用窗口注入的通道，等原会话跑完一轮修复。
    /// 会话已关闭 / 忙 / 通道未注入时返回 null，调用方据此不做复检。
    /// </summary>
    private async Task<CronAgentResult?> RunTurnFixAsync(CronJob job, string sessionId, TaskRunResult failure)
    {
        if (TurnFixPrompt is not { } channel)
        {
            _log?.Invoke($"[automation] turn {job.Id} 校验失败，但会话通道未就绪，跳过自动修复");
            return null;
        }

        var timeoutMs = CronAgentPrompt.ResolveTimeout(job.AgentTimeoutMs);
        var prompt = CronAgentPrompt.ComposeFix(job.Id, job.AgentPrompt, failure.ExitCode, failure.LogPath);
        _log?.Invoke($"[automation] turn {job.Id} 校验失败（exit={failure.ExitCode?.ToString() ?? "-"}），" +
                     $"回传原会话自动修复 1/1（超时 {timeoutMs / 1000}s，日志={(failure.LogPath is null ? "无" : "有")}）");
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var result = await channel(new TurnFixRequest(job.Id, _cwd, sessionId, prompt,
                failure.LogPath ?? "", timeoutMs), cts.Token).ConfigureAwait(false);
            _log?.Invoke($"[automation] turn {job.Id} 自动修复回合{(result.Ok ? "完成" : "失败")}" +
                         (result.Error is null ? "" : $"：{result.Error}"));
            return result;
        }
        catch (OperationCanceledException)
        {
            _log?.Invoke($"[automation] turn {job.Id} 自动修复回合超时（{timeoutMs / 1000}s）");
            return new CronAgentResult(false, null, "agent timeout", true);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[automation] turn {job.Id} 自动修复回合异常：{ex.GetType().Name}: {ex.Message}");
            return new CronAgentResult(false, null, ex.Message, false);
        }
    }

    /// <summary>
    /// 执行作业目标（tasks.json label 或脚本命令），喂入参、写验证日志，完成后按结果推送飞书卡片。
    /// 没有 task / script 的 turn 作业：声明了渠道时直接推主输出，否则维持提醒语义。
    /// </summary>
    private async Task ExecuteJobAsync(CronJob job, string? primaryText, int? turnId, string? sessionId,
        string? agentName = null, bool fallbackInput = false, bool allowAutoFix = true)
    {
        var hasTask = !string.IsNullOrWhiteSpace(job.Task);
        var hasScript = !string.IsNullOrWhiteSpace(job.Script);
        if (!hasTask && !hasScript)
        {
            // 主回合全工作区推送：无脚本时直接推回答段；空渠道 = 不推送（对齐 ChatACP）。
            // 空正文也推占位（对齐 ChatACP turn 作业），避免「回合完成但没有卡片」的静默。
            // 例外：手动运行且没有任何会话回答时，默认正文只是脚本输入，不拿它冒充推送内容。
            if (turnId is not null && job.WantsPush)
            {
                if (fallbackInput)
                {
                    _log?.Invoke($"[automation] turn {job.Id} 没有可用的会话回答，跳过本次推送");
                }
                else
                {
                    await DispatchCardAsync(job, FeishuCardStatus.Passed, TurnCardBody(primaryText), null,
                            sessionId, turnId, 0, agentName)
                        .ConfigureAwait(false);
                }
            }
            else if (turnId is not null)
            {
                Fire(this, job);
            }
            if (turnId is not null && sessionId is { Length: > 0 } && (!job.WantsPush || fallbackInput))
            {
                RecordTurnSessionStatus(sessionId, job, "passed", fallbackInput ? "No usable session reply" : "Reminder triggered");
                NotifyShared();
            }
            return;
        }

        // task 目标先在 tasks.json 里解析：找不到时对齐 ChatACP「无法解析目标」，
        // 不进入 TaskRunner（它不会落验证日志，事件里也没法给出 exit 与日志路径）。
        if (hasTask && !TaskTargetExists(job.Task))
        {
            await ResolveTargetFailedAsync(job, primaryText, turnId, sessionId, agentName).ConfigureAwait(false);
            return;
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CHATACP_JOB_ID"] = job.Id,
        };
        if (turnId is not null) env["CHATACP_TURN_ID"] = turnId.Value.ToString();
        AddShadowEnv(env);
        var validation = ValidationSettings.Load();
        var options = BuildCronRunOptions(validation, job.Id, turnId, primaryText, job.EffectiveInput, env);

        var started = Environment.TickCount64;
        async Task<TaskRunResult> RunTargetAsync() => hasTask
            ? await _tasks.RunAsync(job.Task!, options).ConfigureAwait(false)
            : await _tasks.RunCommandAsync(job.Script!, options).ConfigureAwait(false);

        var result = await RunTargetAsync().ConfigureAwait(false);
        var ok = result.Ok && result.ExitCode == 0 && result.Error is null;
        _log?.Invoke($"[automation] job {job.Id} exit={result.ExitCode?.ToString() ?? "-"} " +
                     $"{(ok ? "ok" : "fail")} {Environment.TickCount64 - started}ms" +
                     (result.Error is null ? "" : $" error={result.Error}"));
        // 脚本 exit=0 却一个字都没打印：多半根本没执行（cmd 直接跑 .ps1 的旧假成功），留一行可观测信号。
        if (ok && hasScript && string.IsNullOrWhiteSpace(result.Output))
            _log?.Invoke($"[automation] job {job.Id} 脚本 exit=0 但无任何输出（可能未真正执行）");

        // turn 作业的校验失败：把日志路径回传原会话，自动修复 1 轮，再跑一次只做复检。
        // 复检失败不再回传（对齐 ChatACP ValidationOracle 的 autoFixRemaining 配额）。
        if (allowAutoFix && job.IsTurn && job.RunAgent && sessionId is { Length: > 0 } && !ok)
        {
            if (await RunTurnFixAsync(job, sessionId, result).ConfigureAwait(false) is { Ok: true })
            {
                result = await RunTargetAsync().ConfigureAwait(false);
                ok = result.Ok && result.ExitCode == 0 && result.Error is null;
                _log?.Invoke($"[automation] turn {job.Id} 修复后复检 exit={result.ExitCode?.ToString() ?? "-"} " +
                             $"{(ok ? "ok" : "fail")}（不再自动回传）");
            }
        }

        // ── agent 段（ChatACP cronScheduler runAgent）：脚本跑完后让 agent 看日志，卡片发它的结论 ──
        // 普通 cron 作业进入 agent 段时不发脚本结果事件（ChatACP 同路径只走 agent 段的事件）。
        if (!job.IsTurn && job.RunAgent)
        {
            await RunAgentSegmentAsync(job, ok, result.LogPath, sessionId, turnId, result.DurationMs)
                .ConfigureAwait(false);
            return;
        }

        // 脚本结果写进作业状态与事件（对齐 ChatACP：通过/失败 + exit 码 + 日志路径）。
        var exitText = result.ExitCode?.ToString() ?? "?";
        SetJobState(job, ok ? "passed" : "failed", $"exit {exitText} · {result.LogPath}", sessionId: sessionId);
        Emit(job, ok ? "success" : "error",
            $"Job {JobName(job)}: {(ok ? "passed" : "failed")} (exit {exitText}) · {result.LogPath}",
            sessionId, turnId);

        var body = turnId is not null
            ? TurnCardBody(primaryText)
            : string.IsNullOrWhiteSpace(primaryText)
                ? $"Job executed: exit={result.ExitCode?.ToString() ?? "-"} · {result.DurationMs}ms"
                : primaryText!;
        await DispatchCardAsync(job, ok ? FeishuCardStatus.Passed : FeishuCardStatus.Failed, body,
            result.LogPath, sessionId, turnId, result.DurationMs, agentName).ConfigureAwait(false);
    }

    /// <summary>
    /// C-09 残留：cron 执行预算与面板同源（<see cref="ValidationSettings.Load"/> 的 timeoutMs / maxLogBytes），
    /// 避免 cron 路径显式传 0 后输出整份累积；<see cref="TaskRunOptions"/> 默认 0 的既有语义不变。
    /// </summary>
    internal static TaskRunOptions BuildCronRunOptions(
        ValidationSettings validation,
        string jobId,
        int? turnId,
        string? primaryText,
        string jobInput,
        IReadOnlyDictionary<string, string> env) =>
        new(
            TimeoutMs: validation.TimeoutMs,
            MaxLogBytes: validation.MaxLogBytes,
            InputText: jobInput == "primaryOutput" ? primaryText : null,
            InputLabel: jobId,
            ExtraEnv: env,
            LogLabel: "cron-" + jobId);

    /// <summary>task 目标（tasks.json label）是否存在；查找口径与 <see cref="TaskRunner.RunAsync"/> 一致。</summary>
    private bool TaskTargetExists(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        var wanted = label.Trim();
        return _tasks.List().Any(t =>
            string.Equals(t.Label, wanted, StringComparison.Ordinal)
            || string.Equals(t.Label, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>无法解析 task / script 目标（对齐 ChatACP）：状态 error、warn 事件；turn 作业照常推卡片。</summary>
    private async Task ResolveTargetFailedAsync(CronJob job, string? primaryText, int? turnId, string? sessionId,
        string? agentName)
    {
        const string detail = "cannot resolve task/script target";
        SetJobState(job, "error", detail, sessionId: sessionId);
        _log?.Invoke($"[automation] job {job.Id} {detail}（task={job.Task ?? ""} script={job.Script ?? ""}）");
        Emit(job, "warn", $"Job {JobName(job)}: cannot resolve the target (task={job.Task ?? ""} script={job.Script ?? ""})",
            sessionId, turnId);
        if (turnId is not null && job.WantsPush)
        {
            await DispatchCardAsync(job, FeishuCardStatus.Error, primaryText ?? "", null, sessionId, turnId, 0,
                agentName).ConfigureAwait(false);
        }
    }

    /// <summary>turn 作业的卡片正文：主回合没有文本时用与 ChatACP 相同的占位，不吞掉这次推送。</summary>
    private const string EmptyTurnBody = "_(no text output from Primary this turn)_";

    private static string TurnCardBody(string? primaryText) =>
        string.IsNullOrWhiteSpace(primaryText) ? EmptyTurnBody : primaryText;

    /// <summary>
    /// <c>runAgent=true</c> 的脚本作业收尾：把日志<b>路径</b>交给 agent，卡片正文换成 agent 的最终回答。
    /// 空模板 / 通道未就绪时不发卡片（对齐 ChatACP：只记事件与 lastStatus）；
    /// 超时 / 失败以 <c>skipped: …</c> 落卡片，不留下空白正文。
    /// </summary>
    private async Task RunAgentSegmentAsync(CronJob job, bool taskOk, string? logPath,
        string? sessionId, int? turnId, long durationMs)
    {
        if (!job.HasAgentSegment)
        {
            _log?.Invoke($"[automation] {job.Id} runAgent=true 但 agentPrompt 为空，跳过 agent");
            SetJobState(job, "error", "runAgent=true but agentPrompt is empty; agent skipped");
            Emit(job, "warn",
                $"Job {JobName(job)}: runAgent=true but agentPrompt is empty; agent skipped and no Feishu card sent",
                sessionId, turnId);
            return;
        }
        if (RunAgentPrompt is not { } channel)
        {
            _log?.Invoke($"[automation] {job.Id} agent 通道未就绪，跳过 agent");
            SetJobState(job, "error", "runAgentPrompt channel not injected (session not ready)");
            Emit(job, "warn",
                $"Job {JobName(job)}: agent channel not ready; agent skipped and no Feishu card sent",
                sessionId, turnId);
            return;
        }

        var timeoutMs = CronAgentPrompt.ResolveTimeout(job.AgentTimeoutMs);
        var timeoutSeconds = (int)Math.Round(timeoutMs / 1000.0, MidpointRounding.AwayFromZero);
        var prompt = CronAgentPrompt.Compose(job.AgentPrompt ?? "", logPath ?? "");
        _log?.Invoke($"[automation] {job.Id} agent 段开始（超时 {timeoutMs / 1000}s，日志={(logPath is null ? "无" : "有")}）");
        SetJobState(job, "agent_running", $"agent running (timeout {timeoutSeconds}s)");

        CronAgentResult agent;
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            agent = await channel(new CronAgentRequest(job.Id, _cwd, prompt, logPath ?? "", timeoutMs), cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            agent = new CronAgentResult(false, null, "agent timeout", true);
        }
        catch (Exception ex)
        {
            agent = new CronAgentResult(false, null, ex.GetType().Name + ": " + ex.Message, false);
        }

        FeishuCardStatus status;
        string body;
        if (agent.TimedOut)
        {
            status = FeishuCardStatus.Error;
            body = string.IsNullOrWhiteSpace(agent.FinalText)
                ? $"skipped: agent timeout ({timeoutMs / 1000}s)"
                : agent.FinalText!;
            _log?.Invoke($"[automation] {job.Id} agent 段超时（{timeoutMs / 1000}s）");
            SetJobState(job, "error", "agent timed out");
            Emit(job, "warn", $"Job {JobName(job)}: agent timed out ({timeoutSeconds}s)", sessionId, turnId);
        }
        else if (!agent.Ok)
        {
            status = FeishuCardStatus.Error;
            body = string.IsNullOrWhiteSpace(agent.FinalText)
                ? "skipped: " + (agent.Error ?? "agent failed")
                : agent.FinalText!;
            _log?.Invoke($"[automation] {job.Id} agent 段失败：{agent.Error}");
            var reason = agent.Error ?? "unknown";
            SetJobState(job, "error", $"agent failed: {reason}");
            Emit(job, "error", $"Job {JobName(job)}: agent failed — {reason}", sessionId, turnId);
        }
        else
        {
            status = taskOk ? FeishuCardStatus.Passed : FeishuCardStatus.Failed;
            body = agent.FinalText ?? "";
            _log?.Invoke($"[automation] {job.Id} agent 段完成（{body.Length} 字）");
            SetJobState(job, "agent_done", "agent done");
            Emit(job, "success", $"Job {JobName(job)}: agent finished ({body.Length} chars)", sessionId, turnId);
        }

        await DispatchCardAsync(job, status, body, logPath, sessionId, turnId, durationMs).ConfigureAwait(false);
    }

    /// <summary>按作业声明的渠道推卡片；空渠道不推送，日志只记渠道结果，不出现密钥。</summary>
    private async Task DispatchCardAsync(CronJob job, FeishuCardStatus status, string body, string? logPath,
        string? sessionId, int? turnId, long durationMs, string? agentName = null)
    {
        if (!job.WantsPush)
        {
            _log?.Invoke($"[automation] {job.Id} 未声明渠道，跳过卡片推送");
            return;
        }
        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(sessionId)) meta.Add("session: " + sessionId);
        if (!string.IsNullOrWhiteSpace(agentName)) meta.Add("agent: " + agentName);
        var bits = new List<string>();
        if (turnId is not null) bits.Add("turn #" + turnId);
        bits.Add((durationMs / 1000.0).ToString("0.0") + "s");
        meta.Add(string.Join(" · ", bits));

        var title = string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name;
        var result = await FeishuCard.SendAsync(new FeishuCardOptions(
            JobName: title,
            Status: status,
            FinalText: body,
            LogPath: DisplayPath(logPath),
            Meta: meta), job.Channels).ConfigureAwait(false);
        _log?.Invoke(result.Ok
            ? $"[automation] {job.Id} 飞书卡片已推送（{result.Via}）"
            : $"[automation] {job.Id} 飞书卡片未推送：{result.Error}");
        // 对齐 ChatACP dispatchFeishuChannels：推送结果覆盖 lastStatus（detail 保留脚本 / agent 段的读数）。
        var channelText = job.Channels is { Count: > 0 } channels
            ? (channels.Any(FeishuCard.IsAllChannels) ? "all enabled channels" : string.Join(", ", channels))
            : "";
        SetJobState(job, result.Ok ? "pushed" : "push_failed", keepDetail: true, sessionId: sessionId);
        if (result.Ok)
        {
            Emit(job, "success",
                $"Job {JobName(job)}: Feishu card pushed to {channelText} ({result.Via})",
                sessionId, turnId);
        }
        else
        {
            Emit(job, "error",
                $"Job {JobName(job)}: Feishu push failed ({channelText}): {result.Error}",
                sessionId, turnId);
        }
    }

    /// <summary>
    /// 按作业声明的渠道推一张卡片（Super / 跨工作区回合复用）。
    /// 走 <see cref="FeishuCard.SendAsync"/> 的三路投递；返回结果供调用方记日志。
    /// </summary>
    public static Task<FeishuPushResult> PushCardAsync(CronJob job, FeishuCardStatus status, string body,
        IReadOnlyList<string>? meta = null) =>
        FeishuCard.SendAsync(new FeishuCardOptions(
            JobName: string.IsNullOrWhiteSpace(job.Name) ? job.Id : job.Name,
            Status: status,
            FinalText: body,
            Meta: meta), job.Channels);

    /// <summary>卡片脚注用工作区相对路径（正斜杠），不暴露机器路径前缀。</summary>
    private string? DisplayPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var rel = Path.GetRelativePath(_cwd, path);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                return rel.Replace('\\', '/');
        }
        catch (Exception) { /* 非预期路径原样返回 */ }
        return path;
    }

    /// <summary>最近被跳过的投递（F6：precheck 非零 / 错过宽限），面板与诊断共用。</summary>
    public static IReadOnlyList<CronSkipRecord> RecentSkips
    {
        get { lock (Host.Gate) return Host.SkipLog.ToList(); }
    }

    private static void RecordSkip(CronJob job, string reason)
    {
        lock (Host.Gate)
        {
            Host.SkipLog.Add(new CronSkipRecord(job.Id, job.Workspace, reason, DateTimeOffset.Now));
            if (Host.SkipLog.Count > SkipLogLimit) Host.SkipLog.RemoveRange(0, Host.SkipLog.Count - SkipLogLimit);
        }
        LogOwners($"[automation] cron {job.Id} 跳过：{reason}");
    }

    /// <summary>到点作业的目标实例；旧作业（无工作区）交给第一个驻留工作区。</summary>
    private static AutomationService? OwnerFor(CronJob job)
    {
        List<AutomationService> owners;
        lock (Host.Gate)
        {
            owners = Host.Owners
                .Select(w => w.TryGetTarget(out var target) ? target : null)
                .Where(o => o is not null)
                .Select(o => o!)
                .ToList();
        }
        if (owners.Count == 0) return null;
        if (string.IsNullOrEmpty(job.Workspace)) return owners[0];
        var target = Normalize(job.Workspace);
        return owners.FirstOrDefault(o => string.Equals(Normalize(o._cwd), target, StringComparison.OrdinalIgnoreCase));
    }

    private static void NotifyOwners()
    {
        List<AutomationService> owners;
        lock (Host.Gate)
        {
            owners = Host.Owners
                .Select(w => w.TryGetTarget(out var target) ? target : null)
                .Where(o => o is not null)
                .Select(o => o!)
                .ToList();
        }
        foreach (var owner in owners)
        {
            try { owner.Changed?.Invoke(); }
            catch (Exception) { /* 单个面板回调失败不影响其他工作区 */ }
        }
        // 顶层自动化页监听共享表：任何工作区增删改都能刷新。
        NotifyShared();
    }

    /// <summary>共享表变更广播（面板侧自行回 UI 线程）；不触碰实例级 <see cref="Changed"/>。</summary>
    private static void NotifyShared()
    {
        try { ChangedShared?.Invoke(); }
        catch (Exception) { /* 页面未挂载或已释放 */ }
    }

    /// <summary>共享 cron 表的变更（任意工作区）；回调可能来自调度线程，订阅方自行回 UI 线程。</summary>
    public static event Action? ChangedShared;

    private static void LogOwners(string message)
    {
        List<Action<string>> callbacks;
        lock (Host.Gate)
        {
            callbacks = [];
            foreach (var reference in Host.Owners)
            {
                if (reference.TryGetTarget(out var owner) && owner._log is { } log)
                    callbacks.Add(log);
            }
        }
        // 锁外回调：持 Host.Gate 调外部日志回调会阻塞调度线程 / 阻塞其他实例入锁。
        foreach (var log in callbacks)
        {
            try { log(message); }
            catch (Exception) { /* 日志回调失败不影响调度 */ }
        }
    }

    private static string Normalize(string path) => CronTargets.Normalize(path);

    private static DateTimeOffset? NextOrNull(string cron, Action<string>? log = null)
    {
        if (!CronExpression.TryParse(cron, out var expr, out var error) || expr is null)
        {
            log?.Invoke($"[automation] cron 表达式无效（{cron}）：{error}");
            return null;
        }
        var next = expr.Next(DateTimeOffset.Now);
        return next == DateTimeOffset.MaxValue ? null : next;
    }

    /// <summary>首次访问时读一次共享文件；损坏文件移出隔离，不以空表覆盖原始字节。</summary>
    internal static void EnsureCronLoadedLocked()
    {
        if (Host.Loaded) return;
        Host.Loaded = true;
        var jobs = ReadDiskJobsLocked();
        Host.Rev = ReadDiskRevLocked();
        Host.Jobs.Clear();
        Host.Jobs.AddRange(jobs);
        if (!Host.WorkspaceMigrationTried)
        {
            Host.WorkspaceMigrationTried = true;
            // 旧版把工作区任务混在全局 cron.json：首次加载时迁到各工作区的 .vscode/.wci/automation/jobs.json。
            var legacy = jobs.Where(j => IsWorkspaceScoped(j)
                && SafeWorkspaceDirExists(j.Workspace)).ToList();
            if (legacy.Count > 0) PersistLocked();
        }
    }

    /// <summary>
    /// 重读共享 cron 文件（进入 Automation 页 / <c>automation.refresh</c> 时调用）。
    /// 换掉内存作业表并广播共享变更；不写盘。
    /// </summary>
    public static void ReloadFromDisk()
    {
        lock (Host.Gate)
        {
            Host.Loaded = true;
            var jobs = ReadDiskJobsLocked();
            Host.Rev = ReadDiskRevLocked();
            Host.Jobs.Clear();
            Host.Jobs.AddRange(jobs);
        }
        NotifyShared();
    }

    /// <summary>读全部持久化作业：全局 <c>~/.chatacp/cron.json</c> + 各已登记工作区 <c>&lt;ws&gt;/.vscode/.wci/automation/jobs.json</c>。</summary>
    private static List<CronJob> ReadDiskJobsLocked()
    {
        var byKey = new Dictionary<string, CronJob>(StringComparer.OrdinalIgnoreCase);
        var global = ReadJobsFileLocked(CronPath, "cron.json", null, quarantineOnError: true);
        foreach (var job in global)
        {
            if (IsWorkspaceScoped(job)) Host.KnownWorkspaces.Add(Normalize(job.Workspace));
            byKey[CronKey(job)] = job;
        }
        foreach (var ws in CollectWorkspaceCandidatesLocked(global))
        {
            var path = WorkspaceJobsPath(ws);
            try
            {
                if (!WorkspaceStore.FileExists(path)) continue;
                var text = WorkspaceStore.ReadAllText(path);
                if (text is null) continue;
                foreach (var job in ParseJobsLocked(text, "automation/jobs.json", ws, path))
                {
                    var scoped = string.IsNullOrWhiteSpace(job.Workspace) ? job with { Workspace = ws } : job;
                    byKey[CronKey(scoped)] = scoped;
                }
            }
            catch (Exception ex)
            {
                LogOwners($"[automation] 读取工作区任务失败 {ws}：{ex.GetType().Name}");
            }
        }
        return byKey.Values.ToList();
    }

    private static HashSet<string> CollectWorkspaceCandidatesLocked(IEnumerable<CronJob> diskGlobal)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var normalized = Normalize(path);
            if (normalized.Length > 0) set.Add(normalized);
        }
        foreach (var weak in Host.Owners)
            if (weak.TryGetTarget(out var owner)) Add(owner._cwd);
        foreach (var known in Host.KnownWorkspaces) Add(known);
        try
        {
            foreach (var entry in WorkspaceLauncher.List()) Add(entry.Path);
        }
        catch (Exception)
        {
            // 工作区列表损坏不影响任务加载。
        }
        foreach (var job in diskGlobal)
            if (IsWorkspaceScoped(job)) Add(job.Workspace);
        foreach (var job in Host.Jobs)
            if (IsWorkspaceScoped(job)) Add(job.Workspace);
        return set;
    }

    /// <summary>读单个作业文件（本机路径）；解析失败按 quarantineOnError 隔离后返回空集。</summary>
    private static List<CronJob> ReadJobsFileLocked(string path, string label, string? defaultWorkspace,
        bool quarantineOnError)
    {
        try
        {
            if (!File.Exists(path)) return [];
            return ParseJobsLocked(File.ReadAllText(path), label, defaultWorkspace,
                quarantineOnError ? path : null);
        }
        catch (Exception ex)
        {
            if (quarantineOnError)
            {
                var quarantined = AtomicFile.TryQuarantine(path);
                LogOwners($"[automation] {label} 损坏（{ex.GetType().Name}），已隔离：{quarantined ?? "未隔离"}");
            }
            return [];
        }
    }

    private static List<CronJob> ParseJobsLocked(string text, string label, string? defaultWorkspace,
        string? quarantinePath)
    {
        var list = new List<CronJob>();
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root) return list;
            if (root["jobs"] is not JsonArray array) return list;
            foreach (var item in array)
            {
                if (item is not JsonObject o) continue;
                var id = Str(o, "id");
                if (id is null)
                {
                    LogOwners($"[automation] {label} 跳过一条无 id 的作业");
                    continue;
                }
                // 触发方式先读：turn 作业合法地没有 cron 表达式，写盘形状是 "cron":""（键缺失同为空）。
                // 这个形状必须读得回来——写出的空串若被当「缺字段」丢弃，重启后就从内存消失，
                // 下一次整表写回会把磁盘上的这条一并抹掉。
                var trigger = string.Equals(Str(o, "trigger"), "turn", StringComparison.OrdinalIgnoreCase)
                    ? "turn"
                    : "cron";
                var cronText = Str(o, "cron");
                // turn 作业空串合法；cron 作业缺表达式才算损坏，跳过但留下可追的日志。
                if (cronText is null && trigger != "turn")
                {
                    LogOwners($"[automation] {label} 跳过作业 {id}：trigger=cron 但缺少 cron 表达式");
                    continue;
                }
                var cron = cronText ?? "";
                var enabled = o["enabled"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
                var input = Str(o, "input") ?? "";
                if (input is not ("none" or "primaryOutput")) input = "";
                var workspace = Str(o, "workspace");
                if (string.IsNullOrWhiteSpace(workspace)) workspace = defaultWorkspace ?? "";
                list.Add(new CronJob(
                    id,
                    cron,
                    Str(o, "prompt") ?? "继续",
                    enabled,
                    enabled && trigger == "cron" ? NextOrNull(cron) : null,
                    ParseTime(o["lastRun"]),
                    workspace,
                    Str(o, "name") ?? "",
                    Str(o, "precheck"),
                    o["reuseSession"] is JsonValue rv && rv.TryGetValue<bool>(out var reuse) && reuse,
                    o["missedRunGraceMinutes"] is JsonValue mv && mv.TryGetValue<int>(out var grace) ? grace : 0,
                    trigger,
                    Str(o, "task"),
                    Str(o, "script"),
                    input,
                    StringList(o["channels"]),
                    o["runAgent"] is JsonValue av && av.TryGetValue<bool>(out var runAgent) && runAgent,
                    Str(o, "agentPrompt"),
                    o["agentTimeoutMs"] is JsonValue tv && tv.TryGetValue<int>(out var timeoutMs) && timeoutMs > 0
                        ? timeoutMs
                        : null,
                    CronJobAction.Parse(o["action"])));
            }
            return list;
        }
        catch (Exception ex)
        {
            if (quarantinePath is not null)
            {
                var quarantined = WorkspaceStore.TryQuarantine(quarantinePath);
                LogOwners($"[automation] {label} 损坏（{ex.GetType().Name}），已隔离：{quarantined ?? "未隔离"}");
            }
            return list;
        }
    }

    private static JsonObject JobToJson(CronJob job) => new()
    {
        ["id"] = job.Id,
        // 形状与 ParseJobsLocked 成对：turn 作业写空串，读取侧允许空串。
        ["cron"] = job.Cron,
        ["prompt"] = job.Prompt,
        ["name"] = job.Name,
        ["enabled"] = job.Enabled,
        ["lastRun"] = job.LastRun?.ToString("o"),
        ["workspace"] = job.Workspace,
        ["precheck"] = job.Precheck,
        ["reuseSession"] = job.ReuseSession,
        ["missedRunGraceMinutes"] = job.MissedRunGraceMinutes,
        ["trigger"] = job.Trigger,
        ["task"] = job.Task,
        ["script"] = job.Script,
        ["input"] = job.Input,
        ["channels"] = job.Channels is null
            ? null
            : new JsonArray([.. job.Channels.Select(c => (JsonNode?)JsonValue.Create(c))]),
        // agent 段（54a7c14）：只在非默认时才落盘，旧文件的键形状保持不变。
        ["runAgent"] = job.RunAgent ? true : null,
        ["agentPrompt"] = job.AgentPrompt,
        ["agentTimeoutMs"] = job.AgentTimeoutMs,
        ["action"] = job.Action?.ToJson(),
    };

    private static JsonArray JobsToJsonArray(IEnumerable<CronJob> jobs)
    {
        var array = new JsonArray();
        foreach (var job in jobs)
            array.AddNode((JsonNode)JobToJson(job));
        return array;
    }

    private static JsonSerializerOptions PrettyJson => new() { WriteIndented = true };

    /// <summary>
    /// 整表写回：全局文件只保留全局/特殊目标作业；具体工作区作业写回各自的
    /// <c>&lt;workspace&gt;/.vscode/.wci/automation/jobs.json</c>（SSH 模式在远端工作区）。
    /// 两个文件都按「读盘 → 合并 → 原子替换」做，删除墓碑在全部写成功后清空。
    /// </summary>
    private static void PersistLocked()
    {
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var workspaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in Host.Jobs)
            if (IsWorkspaceScoped(job)) workspaces.Add(Normalize(job.Workspace));
        foreach (var key in Host.DeletedKeys)
        {
            var bar = key.IndexOf('|');
            if (bar > 0)
            {
                var ws = key[..bar];
                if (ws.Length > 0 && SafeWorkspaceDirExists(ws)) workspaces.Add(ws);
            }
        }
        foreach (var known in Host.KnownWorkspaces)
        {
            if (!string.IsNullOrEmpty(known) && SafeWorkspaceDirExists(known)) workspaces.Add(known);
        }
        foreach (var ws in workspaces)
        {
            if (!PersistWorkspaceFileLocked(ws)) failed.Add(ws);
        }
        var globalOk = PersistGlobalLocked(failed);
        if (globalOk && failed.Count == 0) Host.DeletedKeys.Clear();
    }

    private static bool PersistWorkspaceFileLocked(string workspace)
    {
        var path = WorkspaceJobsPath(workspace);
        var hostJobs = Host.Jobs
            .Where(j => IsWorkspaceScoped(j)
                && string.Equals(Normalize(j.Workspace), workspace, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var deletedHere = Host.DeletedKeys.Any(k =>
            k.StartsWith(workspace + "|", StringComparison.OrdinalIgnoreCase));
        if (hostJobs.Count == 0 && !deletedHere && !WorkspaceStore.FileExists(path)) return true;
        try
        {
            using var gate = WorkspaceStore.Acquire(path, TimeSpan.FromSeconds(2));
            var byKey = new Dictionary<string, CronJob>(StringComparer.OrdinalIgnoreCase);
            if (WorkspaceStore.FileExists(path))
            {
                try
                {
                    var text = WorkspaceStore.ReadAllText(path);
                    if (text is not null)
                    {
                        foreach (var disk in ParseJobsLocked(text, "automation/jobs.json", workspace, path))
                        {
                            var scoped = string.IsNullOrWhiteSpace(disk.Workspace)
                                ? disk with { Workspace = workspace }
                                : disk;
                            if (Host.DeletedKeys.Contains(CronKey(scoped))) continue;
                            byKey[CronKey(scoped)] = scoped;
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogOwners($"[automation] 读取工作区任务失败 {workspace}：{ex.GetType().Name}");
                }
            }
            foreach (var job in hostJobs) byKey[CronKey(job)] = job;
            var rev = ReadWorkspaceRev(path) + 1;
            var array = JobsToJsonArray(byKey.Values.OrderBy(j => j.Id, StringComparer.OrdinalIgnoreCase));
            var payload = new JsonObject { ["version"] = 1, ["rev"] = rev, ["jobs"] = array };
            WorkspaceStore.WriteAllText(path, payload.ToJsonString(PrettyJson));
            return true;
        }
        catch (Exception ex)
        {
            LogOwners($"[automation] 工作区任务持久化失败 {workspace}：{ex.GetType().Name}");
            return false;
        }
    }

    private static bool PersistGlobalLocked(HashSet<string> failedWorkspaces)
    {
        try
        {
            using var gate = AtomicFile.Acquire(CronPath, TimeSpan.FromSeconds(2));
            const int maxAttempts = 3;
            for (var attempt = 1; ; attempt++)
            {
                var byKey = new Dictionary<string, CronJob>(StringComparer.OrdinalIgnoreCase);
                foreach (var job in ReadJobsFileLocked(CronPath, "cron.json", null, quarantineOnError: true))
                {
                    var key = CronKey(job);
                    if (Host.DeletedKeys.Contains(key)) continue;
                    // 已迁到工作区文件的作业从全局文件移除；写失败的工作区保留旧条目兜底。
                    if (IsWorkspaceScoped(job) && !failedWorkspaces.Contains(Normalize(job.Workspace))) continue;
                    byKey[key] = job;
                }
                foreach (var job in Host.Jobs)
                {
                    if (IsWorkspaceScoped(job)) continue;
                    byKey[CronKey(job)] = job;
                }

                var diskRev = ReadDiskRevLocked();
                if (diskRev != Host.Rev)
                    LogOwners($"[automation] cron.json 被其他进程写过（diskRev={diskRev} seen={Host.Rev}），已合并");
                var rev = Math.Max(diskRev, Host.Rev) + 1;

                var array = JobsToJsonArray(byKey.Values.OrderBy(j => j.Id, StringComparer.OrdinalIgnoreCase));
                var payload = new JsonObject { ["version"] = 1, ["rev"] = rev, ["jobs"] = array };
                AtomicFile.WriteAllText(CronPath, payload.ToJsonString(PrettyJson));
                Host.Rev = rev;

                // 换名后再读版次：无 rev 的覆盖、文件被删、读取失败都算冲突，重新合并。
                var after = ReadDiskRevLocked();
                if (after == rev) return true;
                if (attempt >= maxAttempts)
                {
                    LogOwners($"[automation] cron.json 写入后版次不一致（diskRev={after} expected={rev}），保留本次内容");
                    return true;
                }
                LogOwners($"[automation] cron.json 写入后被覆盖（diskRev={after} expected={rev}），重新合并");
            }
        }
        catch (TimeoutException)
        {
            LogOwners("[automation] cron.json 写锁等待超时，本次未写入（避免无锁覆盖）");
            return false;
        }
        catch (Exception ex)
        {
            LogOwners($"[automation] cron 持久化失败：{ex.GetType().Name}");
            return false;
        }
    }

    private static long ReadWorkspaceRev(string path)
    {
        try
        {
            var text = WorkspaceStore.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return 0;
            if (JsonNode.Parse(text) is not JsonObject root) return 0;
            return root["rev"] is JsonValue value && value.TryGetValue<long>(out var rev) ? rev : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static long ReadDiskRevLocked()
    {
        try
        {
            if (!File.Exists(CronPath)) return 0;
            if (JsonNode.Parse(File.ReadAllText(CronPath)) is not JsonObject root) return 0;
            return root["rev"] is JsonValue value && value.TryGetValue<long>(out var rev) ? rev : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string CronKey(CronJob job) =>
        Normalize(job.Workspace) + "|" + job.Id;

    // ─────────────────────────── auto-continue（autoContinue.ts） ───────────────────────────

    /// <summary>
    /// 读 <c>~/.chatacp/auto-continue.json</c> 判定是否续跑（fail-closed：缺 enabled / 超上限 / 未命中都不续跑）。
    /// pattern 采用「包含 + glob」语义，因为配置里放的是错误信息片段。
    /// </summary>
    public AutoContinueDecision EvaluateAutoContinue(string assistantText, string? stopReason, int consecutiveSoFar)
    {
        try
        {
            var cfg = SharedConfig.AutoContinue;
            if (cfg.GetBool("enabled") != true)
                return new AutoContinueDecision(false, null, "auto-continue 未启用（enabled != true）");

            var max = cfg.GetInt("maxConsecutive") ?? 3;
            if (consecutiveSoFar >= max)
                return new AutoContinueDecision(false, null, $"已连续续跑 {consecutiveSoFar} 次，达到上限 {max}");

            var prompt = cfg.GetString("prompt");
            if (string.IsNullOrWhiteSpace(prompt)) prompt = "继续";

            var text = assistantText ?? "";
            foreach (var pattern in cfg.GetStrings("patterns"))
            {
                if (pattern.Length > 0 && Glob(pattern, text))
                    return new AutoContinueDecision(true, prompt, $"命中续跑模式：{pattern}");
            }

            if (IsResumableStop(stopReason))
                return new AutoContinueDecision(true, prompt, $"可续跑的结束原因：{stopReason}");

            return new AutoContinueDecision(false, null, "未命中任何续跑模式");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[automation] auto-continue 判定异常：{ex.GetType().Name}");
            return new AutoContinueDecision(false, null, "判定异常，已跳过续跑");
        }
    }

    private static bool IsResumableStop(string? stopReason)
    {
        if (string.IsNullOrWhiteSpace(stopReason)) return false;
        return stopReason.Trim().ToLowerInvariant() switch
        {
            "max_tokens" or "max_output_tokens" or "length" or "token_limit" => true,
            _ => false,
        };
    }

    /// <summary>简单 glob：<c>*</c> 任意、<c>?</c> 单字，大小写不敏感；不锚定（含匹配语义）。</summary>
    private static bool Glob(string pattern, string text) => GlobMatcher.GlobMatch(pattern, text);

    /// <summary>
    /// glob 匹配：用 <see cref="RegexOptions.NonBacktracking"/> 保证线性时间（病态输入不回溯爆炸），
    /// 另带 200 ms 超时兜底；编译结果按 pattern 缓存。
    /// </summary>
    internal static bool GlobMatch(string pattern, string text) => GlobMatcher.GlobMatch(pattern, text);
    // ─────────────────────────── git 快照（gitSnapshot.ts） ───────────────────────────

    public async Task<GitSnapshot> CaptureGitSnapshotAsync(CancellationToken ct = default)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(GitSnapshotBudgetMs);
            var token = budget.Token;
            var head = await GitAsync(["rev-parse", "HEAD"], token).ConfigureAwait(false);
            if (!head.Ok)
                return new GitSnapshot(false, null, null, 0, null, null, head.Error ?? "not a git repository or git is unavailable");

            var branch = await GitAsync(["symbolic-ref", "--short", "HEAD"], token).ConfigureAwait(false);
            var status = await GitAsync(["status", "--porcelain"], token).ConfigureAwait(false);
            var diff = await GitAsync(["diff", "--stat"], token).ConfigureAwait(false);

            var porcelain = status.Ok ? status.Output.TrimEnd('\r', '\n') : null;
            var changed = string.IsNullOrEmpty(porcelain)
                ? 0
                : porcelain.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

            return new GitSnapshot(
                true,
                head.Output.Trim(),
                branch.Ok ? branch.Output.Trim() : null,
                changed,
                diff.Ok ? diff.Output.TrimEnd('\r', '\n') : null,
                porcelain,
                null);
        }
        catch (Exception ex)
        {
            return new GitSnapshot(false, null, null, 0, null, null, "git snapshot failed: " + ex.GetType().Name);
        }
    }

    private async Task<(bool Ok, string Output, string? Error)> GitAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (RemoteFs.IsRemote)
        {
            if (ct.IsCancellationRequested) return (false, "", "git command canceled");
            var result = SourceControlService.RunResult(_cwd, args.ToArray(), GitTimeoutMs);
            if (result.Ok) return (true, result.Stdout, null);
            var remoteError = result.Stderr.Trim();
            return (false, result.Stdout,
                remoteError.Length > 0 ? remoteError : $"git exited with code {result.ExitCode}");
        }
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = _cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(_cwd);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            // Win32Exception（git 不在 PATH）等都在这里收口，不向上抛。
            return (false, "", "failed to start git: " + ex.GetType().Name);
        }

        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(GitTimeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (Exception) { /* 已退出 */ }
            // 超时路径同样等读取任务收尾（各自 2 s 上限），避免管道句柄与任务残留。
            try { await outTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { /* 管道已关 */ }
            try { await errTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { /* 管道已关 */ }
            return (false, "", "git command timed out");
        }

        var stdout = await SafeAsync(outTask).ConfigureAwait(false);
        var stderr = await SafeAsync(errTask).ConfigureAwait(false);
        if (process.ExitCode == 0) return (true, stdout, null);
        var error = stderr.Trim();
        return (false, stdout, error.Length > 0 ? error : $"git exited with code {process.ExitCode}");
    }

    // ─────────────────────────── 诊断 / 文件建议 / 上下文 ───────────────────────────

    /// <summary>诊断汇聚：§11-2 不挂 LSP，保留调用点并返回空集 + 标注。</summary>
    public JsonObject CollectDiagnostics() => new()
    {
        ["items"] = new JsonArray(),
        ["note"] = "不挂 LSP（§11-2 决策）：返回空诊断集",
    };

    /// <summary>文件建议（fileSuggest.ts）：按查询词给工作区文件路径打分，返回相对路径。</summary>
    public IReadOnlyList<string> SuggestFiles(string query, int limit = 12)
    {
        if (limit <= 0) limit = 12;
        var terms = Split(query);
        var scored = new List<(string Rel, int Score)>();
        var seen = 0;
        IEnumerable<string> files = RemoteFs.IsRemote
            ? RemoteFs.WalkFilesCached(_cwd, 20_000)
            : Walk(_cwd).Select(file => Path.GetRelativePath(_cwd, file).Replace('\\', '/'));

        foreach (var rel in files)
        {
            var name = Path.GetFileName(rel);
            var score = 0;
            foreach (var term in terms)
            {
                if (name.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 8;
                else if (rel.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 4;
            }
            if (score > 0 || terms.Length == 0) scored.Add((rel, Math.Max(score, 1)));
            if (++seen >= 20_000) break;
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Rel, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(x => x.Rel)
            .ToList();
    }

    /// <summary>测试缝：替换 git 快照提供者，验证 <see cref="BuildContextAsync"/> 不阻塞调用线程。</summary>
    internal Func<CancellationToken, Task<GitSnapshot>>? GitSnapshotProviderForTest { get; set; }

    /// <summary>
    /// 上下文构建（contextBuilder.ts）。「已打开编辑器」改为由宿主补充：
    /// 这里返回工作区文件建议 + 诊断占位 + git 快照；git 快照走异步，调用方 await。
    /// </summary>
    public async Task<JsonObject> BuildContextAsync(string? query = null, int maxFiles = 8, CancellationToken ct = default)
    {
        var files = new JsonArray();
        foreach (var path in SuggestFiles(query ?? "", maxFiles)) files.AddValue(path);

        JsonObject git;
        var gitPath = Path.Combine(_cwd, ".git");
        if (WorkspaceStore.DirectoryExists(gitPath) || WorkspaceStore.FileExists(gitPath))
        {
            var snapshot = GitSnapshotProviderForTest is { } provider
                ? await provider(ct).ConfigureAwait(false)
                : await CaptureGitSnapshotAsync(ct).ConfigureAwait(false);
            git = new JsonObject
            {
                ["available"] = snapshot.Available,
                ["head"] = snapshot.Head,
                ["branch"] = snapshot.Branch,
                ["changedFiles"] = snapshot.ChangedFiles,
                ["diffStat"] = snapshot.DiffStat,
            };
        }
        else
        {
            git = new JsonObject { ["available"] = false, ["error"] = "工作区不是 git 仓库" };
        }

        return new JsonObject
        {
            ["cwd"] = _cwd,
            ["query"] = query,
            ["files"] = files,
            ["diagnostics"] = CollectDiagnostics(),
            ["git"] = git,
            ["openedFiles"] = new JsonArray(),
            ["note"] = "已打开文件由宿主（应用内会话/编辑器）补充；诊断见 §11-2。",
        };
    }

    // ─────────────────────────── 飞书推送（feishuPush.ts） ───────────────────────────

    /// <summary>
    /// 推送一张信息卡（面板「飞书推送」按钮 / automation 测试用）。
    /// 渠道走 <c>~/.chatacp/coax-channels.jsonc</c>（COAX 独立配置，不读 agents.json）。
    /// 任何失败返回 false，绝不抛；日志不出现 webhook / appSecret。
    /// </summary>
    public async Task<bool> PushFeishuAsync(string title, string body, CancellationToken ct = default)
    {
        var result = await FeishuCard.SendAsync(
            new FeishuCardOptions("panel", FeishuCardStatus.Info, body, Title: title,
                Meta: ["via automation panel"]), [FeishuCard.AllChannels], ct).ConfigureAwait(false);
        _log?.Invoke(result.Ok
            ? $"[automation] 飞书卡片已推送（{result.Via}）"
            : $"[automation] 飞书卡片未推送：{result.Error}");
        return result.Ok;
    }

    // ─────────────────────────── 小工具 ───────────────────────────

    /// <summary>
    /// B4-2：实例释放只注销本工作区的弱引用所有者，不再停掉进程级 cron 计时器
    /// （计时器由组合根的 <see cref="AutomationCronHost"/> 管理；关闭一个工作区不影响其他工作区）。
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (Host.Gate)
        {
            Host.Owners.RemoveAll(w => !w.TryGetTarget(out var target) || ReferenceEquals(target, this));
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>B4-2：集中复位进程级 cron 静态状态（测试隔离；同时停计时器）。</summary>
    internal static void ResetForTest() => Host.ResetForTest();

    private static readonly string[] SkipDirs =
        [".git", "bin", "obj", "node_modules", ".vs", "dist", "artifacts", ".playwright-cli", ".tmp"];

    private static IEnumerable<string> Walk(string root, int depth = 0)
    {
        if (depth > 12 || !Directory.Exists(root)) yield break;
        IEnumerable<string> files;
        IEnumerable<string> dirs;
        try
        {
            files = Directory.EnumerateFiles(root);
            dirs = Directory.EnumerateDirectories(root);
        }
        catch (Exception) { yield break; }

        foreach (var file in files) yield return file;
        foreach (var dir in dirs)
        {
            if (SkipDirs.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var file in Walk(dir, depth + 1)) yield return file;
        }
    }

    private static string[] Split(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? []
            : query.Split([' ', '\t', '，', ',', '/', '\\', ':', '.'], StringSplitOptions.RemoveEmptyEntries);

    private static async Task<string> SafeAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch (Exception) { return ""; }
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static IReadOnlyList<string>? StringList(JsonNode? node) =>
        node is JsonArray arr
            ? [.. arr.OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : "")
                .Where(s => s.Length > 0)]
            : null;

    private static DateTimeOffset? ParseTime(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var parsed)) return parsed;
            if (value.TryGetValue<long>(out var ms))
            {
                try { return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime(); }
                catch (ArgumentOutOfRangeException) { return null; }
            }
        }
        return null;
    }
}
