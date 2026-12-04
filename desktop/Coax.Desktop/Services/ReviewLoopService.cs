using System.Text;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using Coax.Acp;

namespace Coax.Desktop.Services;

/// <summary>复核回路阶段（对齐 ChatACP reviewLoopService 的 idle / armed / capture / review_wait）。</summary>
public enum ReviewLoopPhase
{
    Idle,
    Armed,
    Capturing,
    Waiting,
}

/// <summary>一次复核回路的对外状态（页头送审键与状态文案的输入）。</summary>
public sealed record ReviewLoopState(
    bool HasCarrier, bool Active, ReviewLoopPhase Phase, int Round,
    string? CarrierId, string? Reason, string? LastVerdict, string? Goal)
{
    public string Title => Active
        ? Phase switch
        {
            ReviewLoopPhase.Armed => $"复核中：等待交付（第 {Round + 1} 轮）",
            ReviewLoopPhase.Capturing => $"复核中：导出待审交付（第 {Round + 1} 轮）",
            _ => $"复核中：reviewer 正在出意见（第 {Round + 1} 轮）",
        }
        : HasCarrier ? "送审：启动复核回路" : "送审：当前没有 reviewer 载体";
}

/// <summary>reviewer 回复末尾的验收 JSON（对照 ChatACP REVIEW_LOOP_VERDICT_SCHEMA）。</summary>
public sealed record ReviewVerdict(
    string Verdict, string? Summary, bool Degraded, string Raw,
    IReadOnlyList<ReviewRequirement> Requirements,
    IReadOnlyList<string> P0, IReadOnlyList<string> P1, IReadOnlyList<string> P2);

/// <summary>requirementCheck 的一条：met 只有显式 true 才算达成，缺证据按未达成处理。</summary>
public sealed record ReviewRequirement(string Item, string? Source, bool Met, string? Evidence);

/// <summary>
/// 一次复核开始时的不可变快照：在所属会话的 UI 线程上生成，之后后台任务只读它，
/// 不再枚举可能正在变化的会话集合，也不会因为用户切标签读到另一个会话。
/// </summary>
public sealed record ReviewSnapshot(string Transcript, string? LastUserText);

/// <summary>
/// 武装复核回路时绑定的执行目标：会话键 + 武装时的回合序号 + 快照来源 + 返工投递入口。
/// 键与回合序号一起校验「这次回合结束是否属于本回路」；返工显式投递给原会话，不经过「当前会话」。
/// </summary>
public sealed record ReviewTarget(
    string Key,
    int Turn,
    Func<ReviewSnapshot> Capture,
    Func<string?> LastUserText,
    Func<string, Task> Send);

/// <summary>
/// Primary ↔ Reviewer 复核回路（对照 ChatACP <c>workers/reviewLoopService.ts</c> 的最小闭环）：
/// 送审后捕获主会话交付 → 交 reviewer worker 出 <c>{verdict, requirementCheck, p0/p1/p2}</c> →
/// PASS（且逐条有证据、P0/P1 为空）结束；FAIL 写意见文件并注入主会话，进入下一轮。
/// 与 ChatACP 的差异：不做 transcript mirror 的滚动窗口裁剪，待审交付直接取当前会话流的导出文本。
/// <para>
/// 目标绑定：武装时固定工作区（本服务实例）、会话键与返工投递入口；回合结束只在键匹配时触发，
/// 后台捕获使用武装后生成的快照。用户切标签 / 切工作区不改变任务归属。
/// </para>
/// </summary>
public sealed class ReviewLoopService
{
    private const int MaxRounds = 4;
    private const string ReviewerDuty = WorkerDutyId.Reviewer;

    private readonly WorkerPool _workers;
    private readonly Func<ReviewTarget?> _targetFactory;
    private readonly Action<Action> _post;
    private readonly Action<string, string> _log;
    private readonly string _cwd;

    private ReviewLoopPhase _phase = ReviewLoopPhase.Idle;
    private int _round;
    private int _lastTurn = -1;
    private string? _goal;
    private string? _carrierId;
    private string? _reason;
    private string? _lastVerdict;
    private ReviewTarget? _target;
    private CancellationTokenSource? _cts;
    private bool _captureActive;
    private string? _reviewerId;
    private bool _reviewerLeased;

    public ReviewLoopService(
        WorkerPool workers,
        Action<Action> post,
        Action<string, string> log,
        string cwd,
        Func<ReviewTarget?> targetFactory)
    {
        _workers = workers;
        _post = post;
        _log = log;
        _cwd = cwd;
        _targetFactory = targetFactory;
    }

    public event Action<ReviewLoopState>? Changed;

    public bool Active => _phase != ReviewLoopPhase.Idle;

    /// <summary>取证探针入口：回路绑定的 worker 池（断言后台回路用的是自己工作区的池）。</summary>
    internal WorkerPool WorkersForProbe => _workers;

    /// <summary>reviewer / designer+reviewer 职责的 worker 是否在场（送审键的唯一放行条件）。</summary>
    public bool HasCarrier()
    {
        try
        {
            return _workers.List().Any(w =>
                string.Equals(w.Duty, WorkerDutyId.Reviewer, StringComparison.Ordinal) ||
                string.Equals(w.Duty, WorkerDutyId.DesignerReviewer, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            // 吞掉会让界面显示「没有 reviewer 载体」而看不出真实原因（审计 D-10）。
            _log("复核载体探测失败：" + ex.Message, "review");
            return false;
        }
    }

    public ReviewLoopState Snapshot() => new(
        HasCarrier(), Active, _phase, _round, _carrierId, _reason, _lastVerdict, _goal);

    /// <summary>武装 / 停止的开关：已有载体且当前有会话时开始一轮，正在跑时停止。</summary>
    public void Toggle()
    {
        if (Active)
        {
            Stop("STOPPED");
            return;
        }
        if (!HasCarrier())
        {
            _reason = "NO_REVIEWER";
            Push();
            return;
        }
        // 目标在点击时解析一次：之后切标签 / 后台回合完成都沿用这一份绑定。
        var target = _targetFactory();
        if (target is null)
        {
            _reason = "NO_SESSION";
            Push();
            return;
        }
        Arm(target);
    }

    /// <summary>
    /// 绑定一个目标并进入等待交付：只接受该会话在武装之后完成的回合。
    /// 同一个回合序号最多触发一次捕获（重复的回合结束通知、续跑与排空交错都不会二次送审）。
    /// 返回 <see langword="true"/> 表示确实进入 Armed；编排的 Goal 回执读这个结果，
    /// 不能用 <see cref="HasCarrier"/> 代替（有载体不等于 Arm 成功）。
    /// </summary>
    internal bool Arm(ReviewTarget target, string? goal = null)
    {
        // 旧 CTS 必须释放：只 Cancel 不 Dispose 会让注册回调被 token 一直引用（审计 D-07）。
        // 捕获任务还在跑时由任务自己在 finally 释放；没有被任务接手的旧实例在这里释放。
        var previous = _cts;
        var busy = _captureActive;
        _cts = new CancellationTokenSource();
        if (previous is not null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { /* 已由任务释放 */ }
            if (!busy) previous.Dispose();
        }
        _round = 0;
        _target = target;
        _lastTurn = -1;
        _goal = (goal ?? target.LastUserText() ?? "").Trim();
        _lastVerdict = null;
        _reason = null;
        _phase = ReviewLoopPhase.Armed;
        _log($"复核回路已武装（{target.Key} · 回合 {target.Turn}）：" +
             $"基准 = {(string.IsNullOrEmpty(_goal) ? "（见待审文件首条用户输入）" : GoalPreview())}", "review");
        Push();
        return true;
    }

    /// <summary>该会话的这次回合结束是否属于本回路：武装阶段 + 键匹配 + 回合比武装时更新 + 未捕获过。</summary>
    public bool WantsTurnEnd(string key, int turn) =>
        _phase == ReviewLoopPhase.Armed && _target is { } target
        && string.Equals(target.Key, key, StringComparison.Ordinal)
        && turn > target.Turn && turn > _lastTurn;

    /// <summary>
    /// 会话被回收 / 关闭时中止绑定它的回路：返工入口指向的是已停止的运行时，继续跑只会注入到死会话。
    /// </summary>
    public void AbortIfSession(string key, string reason)
    {
        if (_phase == ReviewLoopPhase.Idle) return;
        if (_target is not { } target || !string.Equals(target.Key, key, StringComparison.Ordinal)) return;
        Stop(reason);
    }

    /// <summary>
    /// 登记「这一回合已送审」并进入捕获阶段；返回 false 表示这次回合结束不属于本回路
    /// （另一个会话、武装之前的回合、或同一回合的重复通知）。
    /// </summary>
    internal bool TryBeginTurn(string key, int turn)
    {
        if (!WantsTurnEnd(key, turn)) return false;
        _lastTurn = turn;
        _phase = ReviewLoopPhase.Capturing;
        return true;
    }

    /// <summary>
    /// 会话回合结束后由宿主调用；只有武装时绑定的那个会话、且回合序号前进时才捕获。
    /// <paramref name="snapshot"/> 由宿主在会话自己的 UI 线程生成，后台任务不再读界面集合。
    /// </summary>
    public void OnTurnEnd(string key, int turn, ReviewSnapshot snapshot)
    {
        if (!TryBeginTurn(key, turn)) return;
        // 先登记再投递：捕获任务启动前又收到同一个回合的通知时不会二次送审。
        if (_cts is not { } cts) return;
        _ = Task.Run(() => CaptureAndReviewAsync(snapshot, cts), cts.Token);
    }

    public void Stop(string reason)
    {
        var cts = _cts;
        _phase = ReviewLoopPhase.Idle;
        _target = null;
        _reason = reason;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { /* 已由任务释放 */ }
        // 武装后还没收到回合结束就没有捕获任务，CTS 在这里释放；捕获中的任务在 finally 释放自己的实例。
        if (!_captureActive) cts?.Dispose();
        Push();
    }

    private string GoalPreview() => _goal is { Length: > 40 } g ? g[..40] + "…" : _goal ?? "";

    private void Push()
    {
        // 快照在 post 的线程上算：HasCarrier() 会读 worker 池，跨线程在调用方算会读到半更新状态（审计 D-08）。
        _post(() => Changed?.Invoke(Snapshot()));
    }

    private async Task CaptureAndReviewAsync(ReviewSnapshot snapshot, CancellationTokenSource cts)
    {
        // 进入方式有两种：武装后收到回合结束（已在 OnTurnEnd 里置 Capturing），或直接续跑。
        // 不接手时也要释放 CTS：这条路径没有 finally。
        if (_phase is not (ReviewLoopPhase.Armed or ReviewLoopPhase.Capturing))
        {
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
            return;
        }
        var ct = cts.Token;
        _captureActive = true;
        _phase = ReviewLoopPhase.Capturing;
        Push();

        string dir;
        try
        {
            var transcript = snapshot.Transcript;
            if (string.IsNullOrWhiteSpace(transcript))
            {
                _reason = "NO_PRIMARY";
                Stop(_reason);
                return;
            }
            dir = Path.Combine(SharedConfig.Home, "review-loop", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(dir);
            var subject = Path.Combine(dir, $"round-{_round + 1:D2}-subject.md");
            var sb = new StringBuilder();
            sb.Append("# 复核对象（Primary 会话交付）\n\n");
            if (!string.IsNullOrWhiteSpace(_goal)) sb.Append("## 用户设定目标（验收基准）\n\n").Append(_goal).Append("\n\n");
            sb.Append(transcript);
            await File.WriteAllTextAsync(subject, sb.ToString(), ct).ConfigureAwait(false);

            _phase = ReviewLoopPhase.Waiting;
            Push();

            var prompt = BuildReviewerPrompt(subject);
            var (reply, reviewerId, reviewerLeased) = await AskReviewerAsync(prompt, ct).ConfigureAwait(false);
            _reviewerId = reviewerId;
            _reviewerLeased = reviewerLeased;
            if (reply is null)
            {
                Stop(ct.IsCancellationRequested ? "STOPPED" : "SEND_FAILED");
                return;
            }

            var verdict = ParseVerdict(reply);
            if (verdict is null && reviewerId is not null)
            {
                // One explicit "JSON only" resend on the same reviewer session (ChatACP F-ORC-3).
                var retry = await AskReviewerAsync(BuildVerdictRetryPrompt(subject), ct, reviewerId)
                    .ConfigureAwait(false);
                if (retry.Reply is not null)
                {
                    reply = retry.Reply;
                    verdict = ParseVerdict(reply);
                }
            }
            var rejection = verdict is null ? null : PassRejection(verdict);
            if (verdict is null)
            {
                verdict = new ReviewVerdict("FAIL", "reviewer 未在末尾给出可解析的验收 JSON（fail-closed）",
                    true, reply, [], [], [], []);
            }
            else if (rejection is not null)
            {
                verdict = verdict with
                {
                    Verdict = "FAIL",
                    Summary = $"PASS 被机械门拒收：{rejection}",
                    Degraded = true,
                };
            }

            _lastVerdict = verdict.Verdict;
            if (string.Equals(verdict.Verdict, "PASS", StringComparison.Ordinal))
            {
                _reason = "PASS";
                _phase = ReviewLoopPhase.Idle;
                _log($"复核通过（第 {_round + 1} 轮）：{verdict.Summary ?? "无摘要"}；文件 {subject}", "review");
                Push();
                return;
            }

            var advice = WriteAdviceFile(dir, verdict);
            _log($"复核未通过（第 {_round + 1} 轮）：见 {advice}", "review");
            _round++;
            if (_round >= MaxRounds)
            {
                _reason = "MAX_ROUNDS";
                _phase = ReviewLoopPhase.Idle;
                _log($"复核回路达到 {MaxRounds} 轮上限，停止：最后意见见 {advice}", "review");
                Push();
                return;
            }

            _phase = ReviewLoopPhase.Armed;
            Push();
            try
            {
                var send = _target?.Send;
                if (send is null) throw new InvalidOperationException("复核目标已失效（会话已关闭）");
                await send(BuildRevisePrompt(advice, _round)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log("复核意见注入主会话失败：" + ex.Message, "review");
                Stop("SEND_FAILED");
            }
        }
        catch (OperationCanceledException)
        {
            Stop("STOPPED");
        }
        catch (Exception ex)
        {
            _log("复核回路异常：" + ex.Message, "review");
            Stop("ERROR");
        }
        finally
        {
            // Lease release: the loop only removes the reviewer slot it created itself.
            if (_reviewerLeased && _reviewerId is { Length: > 0 } leased)
            {
                try { _workers.Remove(leased); }
                catch (Exception ex) { _log("复核 reviewer 释放失败：" + ex.Message, "review"); }
            }
            _reviewerId = null;
            _reviewerLeased = false;
            // 任务持有并释放自己的 CTS（Stop / 重新 Arm 只 Cancel，不抢先 Dispose）。
            _captureActive = false;
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* 已释放 */ }
        }
    }

    /// <summary>
    /// 派发一次 reviewer 回合。首次按角色解析职责（合并 duty <c>designer+reviewer</c> 也服务 reviewer），
    /// 同一次复核的 JSON-only 重试复用同一个 worker；只有本回路新建的槽位会在 finally 释放。
    /// </summary>
    private async Task<(string? Reply, string? WorkerId, bool Leased)> AskReviewerAsync(
        string prompt, CancellationToken ct, string? workerId = null)
    {
        var leased = false;
        try
        {
            if (workerId is null)
            {
                var duty = _workers.ResolveDutyForRole(ReviewerDuty);
                var before = _workers.List().Select(w => w.WorkerId).ToHashSet(StringComparer.Ordinal);
                var worker = await _workers.CreateAsync(duty, "复核 reviewer", ct: ct).ConfigureAwait(false);
                workerId = worker.WorkerId;
                leased = !before.Contains(workerId);
                _carrierId = workerId;
                Push();
            }
            var result = await _workers.SendAsync(workerId, prompt, ct: ct).ConfigureAwait(false);
            if (result["ok"]?.GetValue<bool>() != true)
            {
                _log("reviewer 回合失败：" + (result["error"]?.GetValue<string>() ?? "unknown"), "review");
                return (null, workerId, leased);
            }
            return (result["assistantText"]?.GetValue<string>() ?? "", workerId, leased);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log("reviewer 派遣失败：" + ex.Message, "review");
            return (null, workerId, leased);
        }
    }

    /// <summary>同一 reviewer 会话上的「只输出 JSON」重发（ChatACP <c>buildVerdictRetryPrompt</c>）。</summary>
    private string BuildVerdictRetryPrompt(string subjectPath) => $"""
        上一次回包没有可解析的复核结论。请只输出一个 JSON 对象（不要解释、不要代码围栏）：
        {VerdictSchemaLine}
        待审对象：{subjectPath}
        """;

    private string WriteAdviceFile(string dir, ReviewVerdict verdict)
    {
        var path = Path.Combine(dir, $"round-{_round + 1:D2}-for-primary.md");
        var sb = new StringBuilder();
        sb.Append("# 复核意见（第 ").Append(_round + 1).Append(" 轮）\n\n");
        sb.Append("- verdict: ").Append(verdict.Verdict).Append('\n');
        if (!string.IsNullOrWhiteSpace(verdict.Summary)) sb.Append("- summary: ").Append(verdict.Summary).Append('\n');
        if (verdict.Degraded) sb.Append("- degraded: true（reviewer 回复缺规范 JSON，按 fail-closed 处理）\n");
        sb.Append('\n');
        if (verdict.Requirements.Count > 0)
        {
            sb.Append("## 逐条验收\n\n");
            foreach (var item in verdict.Requirements)
            {
                sb.Append("- [").Append(item.Met ? 'x' : ' ').Append("] ").Append(item.Item);
                if (!string.IsNullOrWhiteSpace(item.Source)) sb.Append("（").Append(item.Source).Append('）');
                if (!string.IsNullOrWhiteSpace(item.Evidence)) sb.Append(" — ").Append(item.Evidence);
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        AppendList(sb, "P0", verdict.P0);
        AppendList(sb, "P1", verdict.P1);
        AppendList(sb, "P2", verdict.P2);
        sb.Append("## reviewer 原文\n\n").Append(verdict.Raw);
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    private static void AppendList(StringBuilder sb, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        sb.Append("## ").Append(title).Append("\n\n");
        foreach (var item in items) sb.Append("- ").Append(item).Append('\n');
        sb.Append('\n');
    }

    private static string BuildRevisePrompt(string advicePath, int round) =>
        $"""
        【复核未通过 · 第 {round} 轮】
        请按复核意见修改，修改完成后继续说明结果。意见文件：
        {advicePath}
        验收要求：逐条落实 met=false 的条目，并处理 p0/p1；不要只回「已修复」，要给出可核对的落点。
        """;

    private string BuildReviewerPrompt(string subjectPath) => $"""
        Review执行逻辑：
        工作区：{_cwd}　待审对象：{subjectPath}
        用户设定目标（本次送审的验收基准）：
        {(string.IsNullOrWhiteSpace(_goal) ? "（见待审文件首条用户输入）" : _goal)}

        要求：
        1. 以用户设定目标为验收基准拆成可判定条目；目标含糊时读切片提到的方案/设计文档具体化，并标注来源（user / plan:<path>）。
        2. 逐条自行验证（读代码、跑只读命令、看产物）；met=true 须附证据（文件:行 或 命令+输出），无证据视为未达成；报告自述「未开始/后续阶段」的模块必须计入且 met=false，不得以「部分完成/后续轮次/阶段 X」放行，也不得把需求未达成降级为 p1/p2 后 PASS。
        3. 只读，不改文件。

        回复末尾另起一行，只输出：
        {VerdictSchemaLine}
        （PASS 仅当 requirementCheck 非空、全部 met=true 且有证据、p0 与 p1 为空；否则 FAIL）
        """;

    /// <summary>验收 JSON 的示例行（放在普通常量里，避免插值原始字符串的花括号转义）。</summary>
    private const string VerdictSchemaLine =
        "{\"verdict\":\"PASS\"|\"FAIL\",\"summary\":\"一句话结论\"," +
        "\"requirementCheck\":[{\"item\":\"…\",\"source\":\"user|plan:<path>\",\"met\":true,\"evidence\":\"…\"}]," +
        "\"p0\":[],\"p1\":[],\"p2\":[]}";

    /// <summary>从回复末尾抓最后一个 JSON 对象；asks 的正文里即使有代码块也不影响。</summary>
    internal static ReviewVerdict? ParseVerdict(string text)
    {
        var end = text.LastIndexOf('}');
        while (end >= 0)
        {
            for (var start = text.LastIndexOf('{', end); start >= 0; start = start > 0 ? text.LastIndexOf('{', start - 1) : -1)
            {
                if (start > end) continue;
                JsonObject? node;
                try
                {
                    node = JsonNode.Parse(text[start..(end + 1)]) as JsonObject;
                }
                catch
                {
                    continue;
                }
                if (node is null) continue;
                var verdict = Json.StrOf(node, "verdict");
                if (verdict is not ("PASS" or "FAIL")) continue;
                return new ReviewVerdict(
                    verdict,
                    Json.StrOf(node, "summary"),
                    false,
                    text,
                    ParseRequirements(node["requirementCheck"]),
                    ParseList(node["p0"]),
                    ParseList(node["p1"]),
                    ParseList(node["p2"]));
            }
            end = text.LastIndexOf('}', end - 1);
        }
        return null;
    }

    private static IReadOnlyList<ReviewRequirement> ParseRequirements(JsonNode? node)
    {
        if (node is not JsonArray array) return [];
        var list = new List<ReviewRequirement>();
        foreach (var item in array)
        {
            if (item is not JsonObject obj) continue;
            // reviewer 有时把条目键写成 requirement（编排复核门没有钉死键名）；两个都接受。
            var name = Json.StrOf(obj, "item") ?? Json.StrOf(obj, "requirement");
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new ReviewRequirement(name!, Json.StrOf(obj, "source"),
                obj["met"]?.GetValue<bool>() == true, Json.StrOf(obj, "evidence")));
        }
        return list;
    }

    /// <summary>
    /// 读 p0 / p1 / p2 建议桶。reviewer 可能给纯字符串，也可能给对象
    /// （<c>{file, lines, issue, fix}</c>）；对象归一成一行可读文本，而不是整条丢掉。
    /// </summary>
    private static IReadOnlyList<string> ParseList(JsonNode? node)
    {
        if (node is not JsonArray array) return [];
        var list = new List<string>();
        foreach (var item in array)
        {
            if (Json.Str(item) is { } text)
            {
                if (!string.IsNullOrWhiteSpace(text)) list.Add(text);
                continue;
            }
            if (item is not JsonObject obj) continue;
            var where = string.Join(':', new[] { Json.StrOf(obj, "file"), Json.StrOf(obj, "lines") ?? Json.StrOf(obj, "line") }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            var issue = Json.StrOf(obj, "issue") ?? Json.StrOf(obj, "problem") ?? Json.StrOf(obj, "summary") ?? "";
            var fix = Json.StrOf(obj, "fix") ?? "";
            var body = string.Join('；', new[] { issue, fix.Length > 0 ? "修复：" + fix : "" }
                .Where(s => s.Length > 0));
            var line = string.Join(' ', new[] { where, body }.Where(s => s.Length > 0));
            if (line.Length > 0) list.Add(line);
        }
        return list;
    }

    /// <summary>机械 PASS 门：verdict 字符串不作数，逐条有证据且 P0/P1 为空才认。</summary>
    internal static string? PassRejection(ReviewVerdict verdict)
    {
        if (!string.Equals(verdict.Verdict, "PASS", StringComparison.Ordinal)) return null;
        if (verdict.Requirements.Count == 0) return "PASS 未附 requirementCheck（未逐条对照用户原话）";
        var unmet = verdict.Requirements.Count(r => !r.Met);
        if (unmet > 0) return $"requirementCheck 有 {unmet} 条 met=false";
        var unverified = verdict.Requirements.Count(r => string.IsNullOrWhiteSpace(r.Evidence));
        if (unverified > 0) return $"requirementCheck 有 {unverified} 条 met=true 但缺证据";
        if (verdict.P0.Count > 0) return "P0 非空";
        if (verdict.P1.Count > 0) return "P1 非空";
        return null;
    }
}
