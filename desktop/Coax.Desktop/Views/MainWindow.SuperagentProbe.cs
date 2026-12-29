#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// Super agent 真实宿主探针（<c>COAX_PROBE_SUPERAGENT=1</c>）：按设计文档 §9 的验收项，
/// 在窗口 VM 上跑入口 / 进入 Super / 草稿不串 / 发送与停止 / 回报图标三态 / 自动继续不抢焦点。
/// <list type="number">
/// <item>两处入口（rail + 展开树）都在、Command 已绑定。</item>
/// <item>进入 Super：Chat 表面切到 Super、状态条与输入栏可见、入口未读清零。</item>
/// <item>草稿不串：Super 留草稿 → 点回当前会话 → 输入框是该会话草稿、发送目标仍是它；再进 Super 草稿仍在。</item>
/// <item>发送与停止：替身 IChatClient（注入、不触网）首轮延迟回复 → UserRow + AssistantRow；
/// 第二轮阻塞后执行停止命令 → SystemRow「已取消当前回合」且 Busy=false。</item>
/// <item>回报图标三态：短窗口观察窗驱动 等待 → 已取消 → 已回报，读会话行的 ReportGlyph / ReportTip。</item>
/// <item>自动继续：回报写入后自动跑 Super 一轮，界面仍停在当前工作区会话。</item>
/// </list>
/// 报告写 <c>90-superagent.probe.txt</c>，断言行走 <c>[名].assert.<项> pass/fail</c>，由 ProbeSummary 汇总。
/// 临时工作区建在 %TEMP% GUID 目录，收尾切回原工作区并删除。
/// <para>
/// <c>COAX_PROBE_SUPERAGENT_LIVE=1</c> 时只跑 SA1 / SA2 / SA4L（真实模型一轮）/ SA7：模型目录与客户端回落生产实现，
/// 会消耗 token，仅由人工触发；替身专属的 SA3 / SA4-stop / SA5 / SA6 跳过。
/// </para>
/// </summary>
public partial class MainWindow
{
    private const string SuperagentProbeFile = "90-superagent.probe.txt";
    private const string SuperagentProbeTrigger = "COAX_PROBE_SUPERAGENT";
    private const string SuperagentProbeOut = "COAX_PROBE_SUPERAGENT_OUT";
    private const string SuperagentProbeExit = "COAX_PROBE_SUPERAGENT_EXIT";

    /// <summary>
    /// 自带触发（无 <c>--shot</c> 目录时）：窗口出现、VM 就位后再跑。
    /// 有 <c>--shot</c> 目录时跳过，交给 <c>CaptureEvidenceAsync</c> 的分发，避免两条路径并发。
    /// </summary>
    private static void SuperagentProbeWire()
    {
        if (Environment.GetEnvironmentVariable(SuperagentProbeTrigger) != "1" ||
            Program.ShotDirectory is { Length: > 0 })
            return;
        try
        {
            Dispatcher.UIThread.Post(() => _ = SuperagentProbeBootstrapAsync(), DispatcherPriority.Background);
        }
        catch (Exception)
        {
            // 非 Avalonia 宿主（设计器 / 单测直接 new MainWindow）：探针不接。
        }
    }

    private static async Task SuperagentProbeBootstrapAsync()
    {
        var dir = SuperagentProbeResolveOutDir();
        Directory.CreateDirectory(dir);
        Console.WriteLine("[superagent-probe] out=" + dir);
        try
        {
            for (var i = 0; i < 900; i++)
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                        { MainWindow: MainWindow window } &&
                    window._vm is { } vm && !string.IsNullOrWhiteSpace(vm.Cwd))
                {
                    try
                    {
                        await window.RunSuperagentProbeAsync(dir);
                    }
                    catch (Exception ex)
                    {
                        WriteSuperagentProbeReport(dir,
                            "[FATAL] 探针异常 " + ex.GetType().Name + ": " + ex.Message + "\n" +
                            (ex.StackTrace ?? "") + "\n");
                    }
                    finally
                    {
                        var exit = Program.ShotExit ||
                                   Environment.GetEnvironmentVariable(SuperagentProbeExit) == "1";
                        if (exit) Dispatcher.UIThread.Post(window.Close);
                    }
                    return;
                }
                await Task.Delay(100);
            }
            WriteSuperagentProbeReport(dir, "[FATAL] 90 s 内没有等到 MainWindow 的 VM\n");
        }
        catch (Exception ex)
        {
            WriteSuperagentProbeReport(dir, "[FATAL] bootstrap " + ex.GetType().Name + ": " + ex.Message + "\n");
        }
    }

    private static string SuperagentProbeResolveOutDir()
    {
        var dir = Environment.GetEnvironmentVariable(SuperagentProbeOut);
        if (string.IsNullOrWhiteSpace(dir)) dir = Program.ShotDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Path.GetTempPath(), "coax-superagent-out-" + Guid.NewGuid().ToString("N")[..8]);
        return Path.GetFullPath(dir);
    }

    private static void WriteSuperagentProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, SuperagentProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }

    // ───────────────────────────── 探针主体 ─────────────────────────────

    private async Task RunSuperagentProbeAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        void Add(string text) => lines.Add(text);
        void Check(string id, bool ok, string detail)
        {
            if (ok) passed++;
            else failed++;
            Add($"[{id}].assert.{id[(id.IndexOf('/') + 1)..]} {(ok ? "pass" : "fail")} {detail}");
        }
        void Save() => WriteProbe(dir, SuperagentProbeFile, lines);

        var vm = _vm;
        // --shot 路径的首帧可能先于 Opened 的 VM 构造：等它就位再跑（与其它探针同口径）。
        for (var i = 0; i < 200 && (vm is null || string.IsNullOrWhiteSpace(vm.Cwd)); i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        if (vm is null)
        {
            Add("[FATAL] vm=<null>");
            failed++;
            Add($"[SA9] RESULT: {(failed == 0 ? "PASS" : "FAIL")} pass={passed} fail={failed}");
            Save();
            return;
        }

        var live = SuperagentProbeInjection.Live;
        var original = vm.Cwd;
        var tag = Guid.NewGuid().ToString("N")[..8];
        // Live 档不建临时工作区 / 会话：只跑入口、进入、真实回合与恢复；prompt 明确不建会话。
        var probeWs = live ? "" : Path.Combine(Path.GetTempPath(), "coax-superagent-" + tag);

        Add("# Coax Super agent 真实宿主探针（§9）");
        Add($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId}");
        Add($"mode={(live ? "live（真实模型，消耗 token）" : "stub（替身客户端，不触网）")}");
        Add($"startCwd={original}");
        Add(live ? "probeWorkspace=<none>" : $"probeWorkspace={probeWs}");
        Add($"trigger={SuperagentProbeTrigger}=1 live={live} outDir={dir}");
        Save();

        try
        {
            // ───────── SA1：两处入口 ─────────
            // X-01：入口改由 NavEntries 模板生成，需等首帧布局把模板物化后再按 AutomationId 查找。
            Button? rail = null;
            Button? entry = null;
            for (var attempt = 0; attempt < 30 && (rail is null || entry is null); attempt++)
            {
                rail = FindNamed<Button>("superRailBtn");
                entry = FindNamed<Button>("superEntryBtn");
                if (rail is not null && entry is not null) break;
                await Task.Delay(100);
            }
            if (rail is null && !vm.SidebarCollapsed)
            {
                // rail 只在折叠 / 窄窗时可见，模板要等折叠后首帧布局才物化；查完立即恢复展开态。
                await Dispatcher.UIThread.InvokeAsync(() => vm.SidebarCollapsed = true);
                for (var attempt = 0; attempt < 30 && rail is null; attempt++)
                {
                    await Task.Delay(100);
                    rail = FindNamed<Button>("superRailBtn");
                }
                await Dispatcher.UIThread.InvokeAsync(() => vm.SidebarCollapsed = false);
                await Task.Delay(200);
            }
            Check("SA1/entry",
                rail is not null && entry is not null && rail.Command is not null && entry.Command is not null,
                $"rail={rail is not null} railCmd={rail?.Command is not null} " +
                $"entry={entry is not null} entryCmd={entry?.Command is not null}");

            var localId = "";
            // ───────── 夹具：临时工作区 + 一条会话 + 预置草稿（仅替身档） ─────────
            if (!live)
            {
                Directory.CreateDirectory(probeWs);
                await OpenWorkspaceInProcessAsync(probeWs, null);
                await SuperagentProbeWaitAsync(() =>
                    _vm is { } v && string.Equals(v.Cwd, probeWs, StringComparison.OrdinalIgnoreCase), 15000);
                await vm.ProbeNewSessionAsync();
                await vm.ProbeWaitReadyAsync(90000);
                await SuperagentProbeWaitAsync(() => _vm?.HasSession == true, 30000);
                localId = vm.ProbeActiveLocalId;
                Add($"[SA0] fixture local='{localId}' sessionId='{vm.ProbeSessionIdOf(localId)}'");
                await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "ws-draft");
                await Task.Delay(120);
                var seeded = await Dispatcher.UIThread.InvokeAsync(() => vm.InputText);
                Add($"[SA0] seed-draft='{seeded}'");
            }
            else
            {
                Add($"[SA0] live: skip fixture, workspace='{original}' hasSession={vm.HasSession} " +
                    $"ready={vm.SuperagentReady}");
            }

            // ───────── SA2：进入 Super ─────────
            // 懒启动前置：应用启动到这里还没点过 Super，独立进程必须不存在（默认不启动）。
            var lazyBefore = SuperagentHostProcess.Current;
            Check("SA2/lazy", lazyBefore is null, $"hostPid={lazyBefore?.Pid} exe='{lazyBefore?.ExePath}'");
            await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSuperAgentCommand.Execute(null));
            await SuperagentProbeWaitAsync(() => _vm?.ChatSurface?.IsSuperagent == true, 8000);
            await Task.Delay(250);
            var entered = await Dispatcher.UIThread.InvokeAsync(() => (
                Ok: vm.ChatSurface?.IsSuperagent == true,
                Surface: vm.IsSuperSurface,
                Pill: vm.StatusPill,
                Status: vm.StatusText,
                Unread: vm.SuperagentUnread,
                ComposerVisible: this.FindControl<Border>("ComposerShell")?.IsEffectivelyVisible == true,
                StatusVisible: this.FindControl<Border>("ChatStatusPill")?.IsEffectivelyVisible == true,
                Ready: vm.SuperagentReady));
            Check("SA2/enter",
                entered.Ok && entered.Surface && entered.ComposerVisible && entered.StatusVisible &&
                entered.Pill.Length > 0 && entered.Unread == 0,
                $"super={entered.Ok}/{entered.Surface} composer={entered.ComposerVisible} " +
                $"statusPill={entered.StatusVisible} pill='{entered.Pill}' status='{entered.Status}' " +
                $"unread={entered.Unread} ready={entered.Ready}");

            // ───────── SA2b：能力挂载（真实组合根装配，不触网） ─────────
            var toolNames = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperagentToolNames);
            var commands = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperagentCommands);
            var commandNames = commands.Select(c => c.Name).ToList();
            var sessionCommand = commands.FirstOrDefault(c =>
                string.Equals(c.Name, "session.create", StringComparison.Ordinal));
            var sessionParams = sessionCommand.Params ?? [];
            Check("SA2b/tools",
                toolNames.Contains("create_todo") && toolNames.Contains("create_automation") &&
                toolNames.Contains("list_automations") && toolNames.Contains("create_session") &&
                toolNames.Contains("memory_list") && toolNames.Contains("memory_get") &&
                toolNames.Contains("memory_search"),
                $"tools=[{string.Join(',', toolNames)}]");
            // 通用通道实证：tools/list 与 tools/call 走同一份能力通道分发（Bearer + JSON-RPC），
            // 工具声明由服务端给，桌面没有逐工具登记点。
            var channel = await Dispatcher.UIThread.InvokeAsync(async () => await vm.ProbeSuperagentChannelAsync());
            Check("SA2b/channel", channel.Ok, channel.Detail);
            Check("SA2b/commands",
                commandNames.Contains("todo.create") && commandNames.Contains("automation.list") &&
                commandNames.Contains("automation.create") && sessionParams.Contains("task") &&
                sessionParams.Contains("todoId") &&
                commandNames.Contains("todo.get") && commandNames.Contains("todo.complete") &&
                commandNames.Contains("automation.get"),
                $"commands=[{string.Join(',', commandNames)}] " +
                $"session.create.params=[{string.Join(',', sessionParams)}]");

            // 以下为替身专属断言（SA3 草稿 / SA4 停止 / SA5 图标三态 / SA6 自动继续）。
            // Live 档不跑：它们依赖替身回复与伪造的应用内时刻，真实模式只会浪费 token。
            if (!live)
            {
                // ───────── SA2b（写）：TODO 走真实 state.TodoStore（临时工作区，退出即删） ─────────
                var todoWrite = await Dispatcher.UIThread.InvokeAsync(() =>
                    ((ISuperagentToolHost)vm).SuperagentCreateTodo(
                        probeWs, "探针 TODO", "验证 state.TodoStore 写入与 order 追加", null, null, null));
                var todoStored = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Load().Items
                        .Where(i => i.Origin == TodoOrigin.Agent)
                        .ToList() ?? []);
                Check("SA2b/todo-write",
                    todoWrite.Created is { } writtenTodo && writtenTodo.Status == "pending" && writtenTodo.Order == 1 &&
                    todoStored.Any(i => i.Id == writtenTodo.Id && i.Title == "探针 TODO"),
                    $"created={todoWrite.Created?.Id ?? "-"} status={todoWrite.Created?.Status ?? "-"} " +
                    $"order={todoWrite.Created?.Order} stored={todoStored.Count}");

                // ───────── SA2c：「新会话」按当前表面分流（Super 视图 → Super 会话） ─────────
                var wsSessionsBefore = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1);
                await Dispatcher.UIThread.InvokeAsync(async () =>
                    await vm.NewSessionCommand.ExecuteAsync(null));
                await SuperagentProbeWaitAsync(() => _vm is { } v && v.ChatSurface?.IsSuperagent == true, 8000);
                await Task.Delay(200);
                var newSession = await Dispatcher.UIThread.InvokeAsync(() => (
                    Super: vm.IsSuperSurface && vm.ChatSurface?.IsSuperagent == true,
                    Sessions: vm.ProbeWorkspaceAt(probeWs)?.Sessions.Count ?? -1,
                    Rows: vm.ChatSurface?.Rows.Count ?? -1,
                    Enabled: vm.ComposerInputEnabled));
                Check("SA2c/new-session-context",
                    newSession.Super && newSession.Sessions == wsSessionsBefore &&
                    newSession.Rows == 0 && newSession.Enabled,
                    $"super={newSession.Super} wsSessions={wsSessionsBefore}->{newSession.Sessions} " +
                    $"rows={newSession.Rows} composerEnabled={newSession.Enabled}");

                // ───────── SA2d：automation 能力补齐（真实注册表：门禁 + 纯 prompt 作业 create → get → edit → get → 直连清理） ─────────
                // B0-1 后带命令字段（precheck / script / task）的 automation.create 未审批必须被拒（探针路径不得绕过门禁）；
                // 纯 prompt 作业免审批，校验 get / edit（channels）/ get；automation.delete 现需审批（未审批被拒），
                // 清理走探针既有的 AutomationService 直连删除（非模型可达，不放宽产品门禁）。
                var probeAutomationId = "";
                var probeAutomationCleaned = false;
                try
                {
                    var denied = await Task.Run(() => vm.ProbeSuperagentDoAsync("automation.create",
                        new System.Text.Json.Nodes.JsonObject
                        {
                            ["workspace"] = probeWs,
                            ["name"] = "探针命令类自动化",
                            ["prompt"] = "探针提示词",
                            ["scheduleKind"] = "cron",
                            ["cron"] = "0 9 * * *",
                            ["precheck"] = "git status --porcelain",
                        }));
                    var created = await Task.Run(() => vm.ProbeSuperagentDoAsync("automation.create",
                        new System.Text.Json.Nodes.JsonObject
                        {
                            ["workspace"] = probeWs,
                            ["name"] = "探针自动化",
                            ["prompt"] = "探针提示词",
                            ["scheduleKind"] = "cron",
                            ["cron"] = "0 9 * * *",
                            ["channels"] = new System.Text.Json.Nodes.JsonArray("qa", "ops"),
                        }));
                    probeAutomationId = created.Data is System.Text.Json.Nodes.JsonObject createdData
                        ? createdData["id"]?.GetValue<string>() ?? ""
                        : "";
                    var detail = probeAutomationId.Length == 0
                        ? null
                        : await Task.Run(() => vm.ProbeSuperagentDoAsync("automation.get",
                            new System.Text.Json.Nodes.JsonObject { ["id"] = probeAutomationId }));
                    var edited = probeAutomationId.Length == 0
                        ? null
                        : await Task.Run(() => vm.ProbeSuperagentDoAsync("automation.edit",
                            new System.Text.Json.Nodes.JsonObject
                            {
                                ["id"] = probeAutomationId,
                                ["channels"] = new System.Text.Json.Nodes.JsonArray("ops"),
                            }));
                    var reread = probeAutomationId.Length == 0
                        ? null
                        : await Task.Run(() => vm.ProbeSuperagentDoAsync("automation.get",
                            new System.Text.Json.Nodes.JsonObject { ["id"] = probeAutomationId }));
                    var deleteDenied = probeAutomationId.Length == 0
                        ? null
                        : await Task.Run(() => vm.ProbeSuperagentDoAsync("automation.delete",
                            new System.Text.Json.Nodes.JsonObject
                            {
                                ["id"] = probeAutomationId,
                                ["workspace"] = probeWs,
                            }));
                    var detailData = detail?.Data as System.Text.Json.Nodes.JsonObject;
                    var rereadData = reread?.Data as System.Text.Json.Nodes.JsonObject;
                    var channels = rereadData?["channels"] as System.Text.Json.Nodes.JsonArray;
                    var channelNames = channels?.Select(node => node?.GetValue<string>() ?? "").ToList() ?? [];
                    var directDeleted = probeAutomationId.Length > 0 &&
                        await Dispatcher.UIThread.InvokeAsync(() => AutomationService.DeleteJob(probeAutomationId, probeWs));
                    if (directDeleted) probeAutomationCleaned = true;
                    Check("SA2d/automation-detail",
                        !denied.Ok && denied.Permission == "PERMISSION_REQUIRED" &&
                        created.Ok && detail is { Ok: true } && edited is { Ok: true } && reread is { Ok: true } &&
                        detailData?["prompt"]?.GetValue<string>() == "探针提示词" &&
                        detailData?["precheck"] is null &&
                        channelNames is ["ops"] &&
                        rereadData?["prompt"]?.GetValue<string>() == "探针提示词" &&
                        deleteDenied is { Ok: false, Permission: "PERMISSION_REQUIRED" } &&
                        directDeleted,
                        $"denied={denied.Ok}/{denied.Permission ?? denied.Error ?? "none"} " +
                        $"created={created.Ok}/{probeAutomationId} edit={edited?.Ok} " +
                        $"getPrompt='{detailData?["prompt"]?.GetValue<string>()}' " +
                        $"channels=[{string.Join(',', channelNames)}] " +
                        $"deleteDenied={deleteDenied?.Ok}/{deleteDenied?.Permission ?? deleteDenied?.Error ?? "none"} " +
                        $"directDeleted={directDeleted}");
                }
                finally
                {
                    if (!probeAutomationCleaned && probeAutomationId.Length > 0)
                        await Dispatcher.UIThread.InvokeAsync(() => AutomationService.DeleteJob(probeAutomationId, probeWs));
                }

                // ───────── SA2e：命令审批闭环（需授权 → 会话流卡片 → 批准执行 / 拒绝不执行） ─────────
                // 走生产注册表 + 真实 PermissionCardRow：门禁不再直接返回 PERMISSION_REQUIRED，
                // 而是挂起、在 Super 会话流里出卡，等用户裁决后同一次调用继续或终止。
                async Task<PermissionCardRow?> WaitCommandCardAsync(string command, int timeoutMs)
                {
                    for (var waited = 0; waited < timeoutMs; waited += 100)
                    {
                        var card = await Dispatcher.UIThread.InvokeAsync(() =>
                            vm.ChatSurface?.Rows.OfType<PermissionCardRow>()
                                .FirstOrDefault(r => !r.IsResolved && r.Title == command));
                        if (card is not null) return card;
                        await Task.Delay(100);
                    }
                    return null;
                }

                async Task<CoaxCommandResult?> AwaitCallAsync(Task<CoaxCommandResult> call)
                {
                    try { return await call.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (TimeoutException) { return null; }
                }

                // 批准：todo.create 带命令检查项 → 卡片 → 点 Approve → TODO 真的落盘。
                var approvalCall = Task.Run(() => vm.ProbeSuperagentDoAsync("todo.create",
                    new System.Text.Json.Nodes.JsonObject
                    {
                        ["workspace"] = probeWs,
                        ["title"] = "探针审批 TODO",
                        ["checksJson"] = """[{"kind":"command","command":"exit 0"}]""",
                    }, requestApproval: true));
                var approveCard = await WaitCommandCardAsync("todo.create", 8000);
                var approveOk = false;
                var approveDetail = "card=missing";
                if (approveCard is not null)
                {
                    var summary = approveCard.PathText ?? "";
                    var approveReason = approveCard.Description.Contains("argument_requires_approval");
                    var destructiveBadge = approveCard.IsDestructive;
                    await ShotAsync(dir, "90a-command-approval-pending");
                    await Dispatcher.UIThread.InvokeAsync(() => approveCard.ChooseCommand.Execute(
                        approveCard.Options.First(o => o.OptionId == "approve")));
                    var approved = await AwaitCallAsync(approvalCall);
                    var createdTodos = await Dispatcher.UIThread.InvokeAsync(() =>
                        vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Load().Items
                            .Where(i => i.Title == "探针审批 TODO").ToList() ?? []);
                    approveOk = approved is { Ok: true } && createdTodos.Count == 1 && approveReason &&
                                summary.Contains("checksJson") && !destructiveBadge;
                    approveDetail = $"result={approved?.Ok}/" +
                                    $"{approved?.Permission ?? approved?.Error ?? (approved?.Ok == true ? "ok" : "none")} " +
                                    $"stored={createdTodos.Count} reason={approveReason} destructive={destructiveBadge} " +
                                    $"args='{summary}'";
                    foreach (var item in createdTodos)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                            vm.ProbeWorkspaceAt(probeWs)?.TodoStore.DeleteTodo(item.Id, out _));
                    }
                }
                else
                {
                    // 卡没出现时不能把探针陷在 10 分钟的审批等待里：直接让待决调用随探针进程收工。
                    await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperagentCancelApprovals());
                }
                Check("SA2e/approve", approveOk, approveDetail);

                // 审计：批准后那次执行必须留下 approved=True 与耗时（运行日志通道可读）。
                var auditLine = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.Inspector.Diagnostics.FirstOrDefault(r =>
                        r.Text.Contains("name=todo.create", StringComparison.Ordinal) &&
                        r.Text.Contains("decision=approved", StringComparison.Ordinal))?.Text ?? "");
                Check("SA2e/audit",
                    auditLine.Contains("approved=True", StringComparison.Ordinal) &&
                    auditLine.Contains("ms=", StringComparison.Ordinal),
                    $"line='{auditLine}'");

                // 拒绝：todo.delete 是 destructive，卡片单独标出；点 Reject 后命令不执行并返回 PERMISSION_DENIED。
                var rejectCall = Task.Run(() => vm.ProbeSuperagentDoAsync("todo.delete",
                    new System.Text.Json.Nodes.JsonObject { ["workspace"] = probeWs, ["id"] = "probe-missing-id" },
                    requestApproval: true));
                var rejectCard = await WaitCommandCardAsync("todo.delete", 8000);
                var rejectOk = false;
                var rejectDetail = "card=missing";
                if (rejectCard is not null)
                {
                    var badge = rejectCard.IsDestructive;
                    await ShotAsync(dir, "90b-command-approval-destructive");
                    await Dispatcher.UIThread.InvokeAsync(() => rejectCard.ChooseCommand.Execute(
                        rejectCard.Options.First(o => o.OptionId == "reject")));
                    var rejected = await AwaitCallAsync(rejectCall);
                    rejectOk = rejected is { Ok: false, Permission: "PERMISSION_DENIED" } && badge &&
                               rejectCard.IsResolved;
                    rejectDetail = $"result={rejected?.Ok}/" +
                                   $"{rejected?.Permission ?? rejected?.Error ?? (rejected?.Ok == true ? "ok" : "none")} " +
                                   $"destructive={badge} resolved={rejectCard.IsResolved}";
                }
                else
                {
                    await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperagentCancelApprovals());
                }
                Check("SA2e/reject", rejectOk, rejectDetail);

                var denyLine = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.Inspector.Diagnostics.FirstOrDefault(r =>
                        r.Text.Contains("name=todo.delete", StringComparison.Ordinal) &&
                        r.Text.Contains("decision=denied", StringComparison.Ordinal))?.Text ?? "");
                Check("SA2e/audit-deny", denyLine.Contains("denied=true", StringComparison.Ordinal),
                    $"line='{denyLine}'");

            // ───────── SA3：草稿不串 ─────────
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "super-draft");
            await Task.Delay(120);
            Check("SA3/draft-super",
                await Dispatcher.UIThread.InvokeAsync(() => vm.ChatSurface?.DraftText == "super-draft"),
                $"draft='{await Dispatcher.UIThread.InvokeAsync(() => vm.ChatSurface?.DraftText ?? "")}'");

            // 点回「当前活动工作区会话」：真实 ActivateSessionTab 路径（页签命令）。
            var tab = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.SessionTabs.FirstOrDefault(t => string.Equals(t.LocalId, localId, StringComparison.Ordinal)));
            await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSessionTabCommand.Execute(tab));
            await SuperagentProbeWaitAsync(() => _vm?.IsSuperSurface == false, 8000);
            await Task.Delay(250);
            var back = await Dispatcher.UIThread.InvokeAsync(() => (
                Text: vm.InputText,
                Local: vm.ChatSurface?.LocalId ?? "",
                Super: vm.ChatSurface?.IsSuperagent ?? false,
                CanSend: vm.CanSend,
                ComposerEnabled: vm.ComposerInputEnabled));
            Check("SA3/draft-return",
                back.Text == "ws-draft" && !back.Super &&
                string.Equals(back.Local, localId, StringComparison.Ordinal),
                $"input='{back.Text}' expect='ws-draft' target='{back.Local}' expect='{localId}' " +
                $"super={back.Super} canSend={back.CanSend} composerEnabled={back.ComposerEnabled}");

            // 再进 Super：自己的草稿仍在（不会被工作区会话的草稿顶掉）。
            await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSuperAgentCommand.Execute(null));
            await SuperagentProbeWaitAsync(() => _vm?.ChatSurface?.IsSuperagent == true, 8000);
            await Task.Delay(180);
            Check("SA3/draft-restore",
                await Dispatcher.UIThread.InvokeAsync(() => vm.InputText == "super-draft"),
                $"input='{await Dispatcher.UIThread.InvokeAsync(() => vm.InputText)}' expect='super-draft'");

            // ───────── SA4：发送与停止（替身 IChatClient，不触网） ─────────
            var superRuntime = vm.ChatSurface;
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "probe-super-send");
            await Dispatcher.UIThread.InvokeAsync(() => vm.SendCommand.Execute(null));
            // 先观察「忙碌中已经出现思考行」，再等回合收尾：反过来等正文会把忙碌窗口等掉。
            var thoughtStreamed = await SuperagentProbeWaitAsync(() =>
                _vm?.ChatSurface is { Busy: true } surface &&
                surface.Rows.OfType<ThoughtRow>().Any(t => t.Text.Contains(
                    SuperagentProbeChatClient.ProbeThought, StringComparison.Ordinal)),
                10000);
            var replied = await SuperagentProbeWaitAsync(() =>
                _vm?.ChatSurface?.Rows.OfType<AssistantRow>()
                    .Any(a => a.Text.Contains(SuperagentProbeChatClient.ProbeReply, StringComparison.Ordinal)) == true,
                20000);
            var sendRows = await Dispatcher.UIThread.InvokeAsync(() => (
                User: superRuntime?.Rows.OfType<UserRow>()
                    .Any(u => u.Text == "probe-super-send") == true,
                Assistant: superRuntime?.Rows.OfType<AssistantRow>()
                    .Any(a => a.Text.Contains(SuperagentProbeChatClient.ProbeReply, StringComparison.Ordinal)) == true,
                Thought: superRuntime?.Rows.OfType<ThoughtRow>().Any(t => t.Text.Contains(
                    SuperagentProbeChatClient.ProbeThought, StringComparison.Ordinal)) == true,
                Busy: superRuntime?.Busy == true));
            Check("SA4/send", replied && sendRows.User && sendRows.Assistant && !sendRows.Busy,
                $"userRow={sendRows.User} assistantRow={sendRows.Assistant} replied={replied} busy={sendRows.Busy}");
            Check("SA4/thought-stream", thoughtStreamed && sendRows.Thought,
                $"thoughtWhileBusy={thoughtStreamed} thoughtRow={sendRows.Thought}");

            // 第二轮：替身阻塞，停止键取消在途回合。
            SuperagentProbeInjection.Client.Block = true;
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "probe-super-block");
            await Dispatcher.UIThread.InvokeAsync(() => vm.SendCommand.Execute(null));
            var busy = await SuperagentProbeWaitAsync(() => _vm?.ChatSurface?.Busy == true, 10000);
            await Dispatcher.UIThread.InvokeAsync(() => vm.CancelCommand.Execute(null));
            var stopped = await SuperagentProbeWaitAsync(() =>
                _vm?.ChatSurface is { Busy: false } surface &&
                surface.Rows.OfType<SystemRow>().Any(s => s.Text.Contains("已取消当前回合", StringComparison.Ordinal)),
                20000);
            var afterStop = await Dispatcher.UIThread.InvokeAsync(() => (
                Busy: superRuntime?.Busy == true,
                CancelRow: superRuntime?.Rows.OfType<SystemRow>()
                    .Any(s => s.Text.Contains("已取消当前回合", StringComparison.Ordinal)) == true));
            Check("SA4/stop", busy && stopped && !afterStop.Busy && afterStop.CancelRow,
                $"busyBeforeStop={busy} cancelRow={afterStop.CancelRow} busyAfter={afterStop.Busy}");
            SuperagentProbeInjection.Client.Block = false;

            // ───────── SA4b：图片附件直接进模型 + 输入框 @图片路径只读预览 ─────────
            var imagePath = Path.Combine(dir, "90-super-image.png");
            await File.WriteAllBytesAsync(imagePath, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="));
            var imageToken = "@" + imagePath.Replace('\\', '/');
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "preview " + imageToken);
            await Task.Delay(200);
            var preview = await Dispatcher.UIThread.InvokeAsync(() => (
                Count: vm.PathPreviews.Count, Pending: vm.PendingImages.Count, Text: vm.InputText));
            var previewStrip = await Dispatcher.UIThread.InvokeAsync(() =>
                FindNamed<ItemsControl>("ComposerPathPreviews") is { } strip &&
                strip.IsEffectivelyVisible && strip.ItemCount > 0);
            Check("SA4b/path-preview",
                preview.Count == 1 && preview.Pending == 0 && preview.Text.Contains(imageToken) && previewStrip,
                $"previews={preview.Count} pending={preview.Pending} stripVisible={previewStrip} text='{preview.Text}'");
            await ShotAsync(dir, "90-super-path-preview");

            await Dispatcher.UIThread.InvokeAsync(async () => await vm.AddImageAttachmentAsync(imagePath));
            var attached = await Dispatcher.UIThread.InvokeAsync(() => (
                Pending: vm.PendingImages.Count, Previews: vm.PathPreviews.Count));
            var stripAfterAttach = await Dispatcher.UIThread.InvokeAsync(() =>
                FindNamed<ItemsControl>("ComposerPathPreviews")?.IsEffectivelyVisible ?? false);
            var assistantsBefore = await Dispatcher.UIThread.InvokeAsync(() =>
                superRuntime?.Rows.OfType<AssistantRow>().Count() ?? -1);
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "probe-super-image");
            await Dispatcher.UIThread.InvokeAsync(() => vm.SendCommand.Execute(null));
            var imageReplied = await SuperagentProbeWaitAsync(() =>
                _vm?.ChatSurface is { Busy: false } s &&
                s.Rows.OfType<AssistantRow>().Count() > assistantsBefore, 30000);
            var imageTurn = await Dispatcher.UIThread.InvokeAsync(() => (
                Pending: vm.PendingImages.Count,
                UserImages: superRuntime?.Rows.OfType<UserRow>()
                    .LastOrDefault(u => u.Text == "probe-super-image")?.Images.Count ?? -1,
                ClientImages: SuperagentProbeInjection.Client.LastUserImageCount));
            Check("SA4b/image",
                attached.Pending == 1 && attached.Previews == 0 && !stripAfterAttach && imageReplied &&
                imageTurn.Pending == 0 && imageTurn.UserImages == 1 && imageTurn.ClientImages == 1,
                $"attached={attached.Pending} previewsAfterAttach={attached.Previews} " +
                $"stripAfterAttach={stripAfterAttach} replied={imageReplied} " +
                $"pendingAfterSend={imageTurn.Pending} userImages={imageTurn.UserImages} " +
                $"clientImages={imageTurn.ClientImages}");
            await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "");

            // ───────── SA5：回报图标三态（短窗口观察窗） ─────────
            // 回到工作区会话表面：会话行图标只在工作区页签上显示。
            await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSessionTabCommand.Execute(tab));
            await SuperagentProbeWaitAsync(() => _vm?.IsSuperSurface == false, 8000);
            await Task.Delay(150);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.ProbeDispatchTtl(3);
                vm.ProbeTrackDispatchedSession(localId);
                vm.ProbeNoteDispatchedTurnEnded(localId, DispatchedTurnStatus.Completed, "探针回合已完成");
            });
            var waiting = await SuperagentProbeWaitAsync(() => SuperagentProbeGlyph(vm, localId) == "⏳", 8000);
            var waitingTip = await Dispatcher.UIThread.InvokeAsync(() => SuperagentProbeTip(vm, localId));
            Check("SA5/waiting", waiting && waitingTip.Contains("Awaiting report", StringComparison.Ordinal),
                $"glyph='{await Dispatcher.UIThread.InvokeAsync(() => SuperagentProbeGlyph(vm, localId))}' tip='{waitingTip}'");

            // 应用内输入落在观察窗内 → 已取消。
            await Dispatcher.UIThread.InvokeAsync(() =>
                MainWindowViewModel.SuperagentTouchInput(DateTimeOffset.UtcNow));
            var cancelled = await SuperagentProbeWaitAsync(() => SuperagentProbeGlyph(vm, localId) == "⊘", 8000);
            var cancelledTip = await Dispatcher.UIThread.InvokeAsync(() => SuperagentProbeTip(vm, localId));
            Check("SA5/cancelled", cancelled && cancelledTip.Contains("Report cancelled", StringComparison.Ordinal),
                $"glyph='{await Dispatcher.UIThread.InvokeAsync(() => SuperagentProbeGlyph(vm, localId))}' " +
                $"tip='{cancelledTip}'");

            // 再结束一轮：观察窗内无操作 → 已回报（同时触发回报写入与自动继续）。
            var unreadBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.SuperagentUnread);
            await Dispatcher.UIThread.InvokeAsync(() =>
                vm.ProbeNoteDispatchedTurnEnded(localId, DispatchedTurnStatus.Completed, "第二段已完成"));
            var reported = await SuperagentProbeWaitAsync(() => SuperagentProbeGlyph(vm, localId) == "✓", 15000);
            var reportedTip = await Dispatcher.UIThread.InvokeAsync(() => SuperagentProbeTip(vm, localId));
            Check("SA5/reported", reported && reportedTip.Contains("Reported", StringComparison.Ordinal),
                $"glyph='{await Dispatcher.UIThread.InvokeAsync(() => SuperagentProbeGlyph(vm, localId))}' " +
                $"tip='{reportedTip}'");

            // ───────── SA6：自动继续不抢焦点 ─────────
            var auto = await SuperagentProbeWaitAsync(() =>
                _vm is { } v && v.SuperagentUnread > unreadBefore, 20000);
            await Task.Delay(400);
            var focus = await Dispatcher.UIThread.InvokeAsync(() => (
                Super: vm.IsSuperSurface,
                Local: vm.ChatSurface?.LocalId ?? "",
                Unread: vm.SuperagentUnread));
            Check("SA6/auto-continue",
                auto && !focus.Super && string.Equals(focus.Local, localId, StringComparison.Ordinal),
                $"unread {unreadBefore}->{focus.Unread} surface={focus.Super} target='{focus.Local}' " +
                $"expect='{localId}'");

            // ───────── SA10：手动压缩（替身摘要）─────────
            // 压缩门槛是 3 个已完成回合：必要时补一轮 seed，再走 context.compact 同一入口。
            await SuperagentProbeWaitAsync(() => _vm?.ChatSurface?.Busy != true, 15000);
            // P1-1：SA6 后已有未读，进入 Super 表面时入口角标必须随未读清零一并熄灭。
            var unreadNavBefore = await Dispatcher.UIThread.InvokeAsync(() => (
                Unread: vm.SuperagentUnread,
                Badge: vm.NavEntries.FirstOrDefault(e => e.Id == "super")?.BadgeVisible ?? false));
            await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSuperAgentCommand.Execute(null));
            await SuperagentProbeWaitAsync(() => _vm?.IsSuperSurface == true, 8000);
            await Task.Delay(150);
            var unreadNavAfter = await Dispatcher.UIThread.InvokeAsync(() => (
                Unread: vm.SuperagentUnread,
                Badge: vm.NavEntries.FirstOrDefault(e => e.Id == "super")?.BadgeVisible ?? false));
            Check("SA10/unread-badge-clears",
                unreadNavBefore.Unread > 0 && unreadNavBefore.Badge &&
                unreadNavAfter.Unread == 0 && !unreadNavAfter.Badge,
                $"unread {unreadNavBefore.Unread}->{unreadNavAfter.Unread} " +
                $"badge {unreadNavBefore.Badge}->{unreadNavAfter.Badge}");
            var turnsBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperagentTurnCount);
            if (turnsBefore < 3)
            {
                await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = "probe-compact-seed");
                await Dispatcher.UIThread.InvokeAsync(() => vm.SendCommand.Execute(null));
                await SuperagentProbeWaitAsync(() =>
                    _vm?.ChatSurface is { Busy: false } surface &&
                    surface.Rows.OfType<UserRow>().Any(u => u.Text == "probe-compact-seed"), 20000);
            }
            var turns = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperagentTurnCount);
            // 走输入栏真实的斜杠链路：面板选中 /compact → 会话执行与 context.compact 同一条 CompactAsync(manual: true)。
            // 自动继续链可能刚起一轮：先等回合槽连续空闲；被 SESSION_BUSY 拒绝时按用户口径重试。
            var slashCompact = (Hits: 0, First: "", Commit: false, TextAfter: "", Super: false);
            var compactNotice = false;
            for (var attempt = 0; attempt < 2 && !compactNotice; attempt++)
            {
                await SuperagentProbeWaitAsync(() => _vm?.ChatSurface is { Busy: false }, 15000);
                await Task.Delay(250);
                slashCompact = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // 上次被 SESSION_BUSY 拒绝时输入框保留原文：先清空才会重新展开面板。
                    vm.InputText = "";
                    vm.InputText = "/compact";
                    var hits = vm.SlashHits.Count;
                    var first = vm.SlashHits.FirstOrDefault()?.DisplayName ?? "";
                    var super = vm.ChatSurface?.IsSuperagent == true;
                    var commit = vm.CommitSlashSelection();
                    return (Hits: hits, First: first, Commit: commit, TextAfter: vm.InputText, Super: super);
                });
                if (!slashCompact.Commit) continue;
                await SuperagentProbeWaitAsync(() =>
                {
                    var rows = _vm?.ProbeSuperagentRuntime?.Rows;
                    return rows is not null && rows.OfType<SystemRow>().Any(row =>
                        row.Text.StartsWith("Context compacted", StringComparison.Ordinal)
                        || row.Text.StartsWith("/compact did not run", StringComparison.Ordinal));
                }, 8000);
                compactNotice = await Dispatcher.UIThread.InvokeAsync(() =>
                    _vm?.ProbeSuperagentRuntime?.Rows.OfType<SystemRow>()
                        .Any(row => row.Text.StartsWith("Context compacted", StringComparison.Ordinal)) == true);
            }
            var card = await SuperagentProbeWaitAsync(() =>
                _vm?.ProbeSuperagentRuntime?.Rows.OfType<CompactionRow>().Any(row => !row.Pending) == true, 15000);
            // 落盘在后台线程：压缩卡先可见，摘要稍后写入；给 5 s 等文件真的落地。
            var stored = await SuperagentProbeWaitAsync(() => _vm?.ProbeSuperagentStoredCompactions > 0, 5000);
            Check("SA10/compaction",
                turns >= 3 && slashCompact.Hits >= 1 && slashCompact.First == "/compact"
                && slashCompact.Commit && slashCompact.Super && card && stored && compactNotice,
                $"turns={turns} hits={slashCompact.Hits} first='{slashCompact.First}' " +
                $"commit={slashCompact.Commit} textAfter='{slashCompact.TextAfter}' super={slashCompact.Super} " +
                $"card={card} stored={stored} notice={compactNotice}");

            // ───────── SA11：Super 输入栏自带斜杠命令（ACP 同一套面板，命令由本会发布并执行）─────────
            // 判据：面板列全 5 条命令、`/c` 模糊匹配到 /compact；/help 走真实的选中执行链路，
            // 结果落会话流且命令原文不成为用户消息；/stop 无在途回合时给出可读原因。
            var slashCommands = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = "/";
                return vm.SlashHits.Select(hit => hit.DisplayName).ToList();
            });
            Check("SA11/command-set",
                slashCommands.SequenceEqual(["/compact", "/new", "/history", "/stop", "/help"]),
                string.Join(",", slashCommands));
            var filteredSlash = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = "/c";
                return vm.SlashHits.Select(hit => hit.DisplayName).ToList();
            });
            Check("SA11/filter", filteredSlash.FirstOrDefault() == "/compact",
                string.Join(",", filteredSlash));

            var rowsBeforeHelp = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.ProbeSuperagentRuntime?.Rows.Count ?? 0);
            var helpCommit = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = "/help";
                return vm.CommitSlashSelection();
            });
            var helpRow = await SuperagentProbeWaitAsync(() =>
                _vm?.ProbeSuperagentRuntime?.Rows.OfType<SystemRow>()
                    .Any(row => row.Text.Contains("Super agent commands", StringComparison.Ordinal)) == true, 5000);
            await Task.Delay(150);
            var helpInput = await Dispatcher.UIThread.InvokeAsync(() => vm.InputText);
            var helpEcho = await Dispatcher.UIThread.InvokeAsync(() =>
                _vm?.ProbeSuperagentRuntime?.Rows.OfType<UserRow>()
                    .Any(row => row.Text.Contains("/help", StringComparison.Ordinal)) == true);
            Check("SA11/help", helpCommit && helpRow && helpInput.Length == 0 && !helpEcho,
                $"commit={helpCommit} row={helpRow} input='{helpInput}' echoed={helpEcho} " +
                $"rows={rowsBeforeHelp}->{_vm?.ProbeSuperagentRuntime?.Rows.Count}");

            var stopCommit = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.InputText = "/stop";
                return vm.CommitSlashSelection();
            });
            var stopRow = await SuperagentProbeWaitAsync(() =>
                _vm?.ProbeSuperagentRuntime?.Rows.OfType<SystemRow>()
                    .Any(row => row.Text.Contains("/stop did not run", StringComparison.Ordinal)) == true, 5000);
            Check("SA11/stop-idle", stopCommit && stopRow,
                $"commit={stopCommit} row={stopRow}");

            await Dispatcher.UIThread.InvokeAsync(() => vm.ActivateSessionTabCommand.Execute(tab));
            await SuperagentProbeWaitAsync(() => _vm?.IsSuperSurface == false, 8000);

            // 恢复默认观察窗时长（本进程内）。
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeDispatchTtl(0));

            // ───────── SA8：独立进程免重启重载（真实子进程，不调模型） ─────────
            // 判据：重载返回新的 pid；第二次重载 pid 再变；会话历史不因重载丢失（user/assistant 行数不变），
            // 且会话流出现「runtime reloaded」系统行。子进程缺失时只断言明确报错（不静默降级）。
            var historyBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperHistoryCounts());
            var reload1 = await Dispatcher.UIThread.InvokeAsync(() => vm.ReloadSuperagentAsync());
            var reload2 = await Dispatcher.UIThread.InvokeAsync(() => vm.ReloadSuperagentAsync());
            var pid1 = (int?)reload1.Data?["pid"];
            var pid2 = (int?)reload2.Data?["pid"];
            var build = (string?)reload2.Data?["build"];
            var caps = (reload2.Data?["capabilities"] as System.Text.Json.Nodes.JsonArray)?
                .Select(c => c?.GetValue<string>() ?? "").Where(c => c.Length > 0).ToList() ?? [];
            var historyAfter = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperHistoryCounts());
            var reloadRow = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSuperHasSystemRow("runtime reloaded"));
            Check("SA8/reload",
                reload1.Data is not null && reload2.Data is not null && pid1 > 0 && pid2 > 0 && pid1 != pid2 &&
                (build?.Length ?? 0) >= 8 && caps.Contains("chat.stream") &&
                historyAfter.User == historyBefore.User &&
                historyAfter.Assistant == historyBefore.Assistant && reloadRow,
                $"ok={reload1.Data is not null}/{reload2.Data is not null} pid={pid1}->{pid2} build={build} caps=[{string.Join(',', caps)}] " +
                $"user={historyBefore.User}->{historyAfter.User} assistant={historyBefore.Assistant}->{historyAfter.Assistant} " +
                $"row={reloadRow} err='{reload1.Error ?? reload2.Error}' msg='{reload1.Message ?? reload2.Message}'");

            // 收尾：先关掉临时工作区的会话。mock agent 以工作区为 cwd，进程不退会占住目录句柄，
            // 后面删临时目录就会 IOException；这与验收无关，但要保证探针自己清干净。
            await Dispatcher.UIThread.InvokeAsync(() => vm.CloseSessionTabCommand.Execute(tab));
            var closed = await SuperagentProbeWaitAsync(() =>
                _vm is { } v && v.ProbeRowCount(localId) < 0, 15000);
            Add($"[CLEANUP] close-session closed={closed}");
            }
            else
            {
                // ───────── SA4L：真实模型回合（消耗 token，只在人工触发时跑） ─────────
                // 固定 prompt：要求先调 list_workspaces，再一句话回答数量；明确不建会话。
                const string livePrompt = "只调用 list_workspaces 工具，然后用一句话说明工作区数量。不要创建会话。";
                var liveRuntime = vm.ChatSurface;
                var liveClock = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() => vm.InputText = livePrompt);
                await Dispatcher.UIThread.InvokeAsync(() => vm.SendCommand.Execute(null));
                var deadline = Environment.TickCount64 + 120_000;
                var sawUser = false;
                var sawTool = false;
                var sawAssistant = false;
                var liveBusy = true;
                while (Environment.TickCount64 < deadline)
                {
                    var snap = await Dispatcher.UIThread.InvokeAsync(() => (
                        User: liveRuntime?.Rows.OfType<UserRow>()
                            .Any(u => u.Text == livePrompt) == true,
                        Tool: liveRuntime?.Rows.OfType<ToolRow>()
                            .Any(t => t.Name.Contains("list_workspaces", StringComparison.OrdinalIgnoreCase)) == true,
                        Assistant: liveRuntime?.Rows.OfType<AssistantRow>()
                            .Any(a => a.Text.Trim().Length > 0) == true,
                        Busy: liveRuntime?.Busy == true));
                    sawUser = snap.User;
                    sawTool = snap.Tool;
                    sawAssistant = snap.Assistant;
                    liveBusy = snap.Busy;
                    if (sawUser && sawTool && sawAssistant && !snap.Busy) break;
                    // 回合已收尾、助手已回复但没调工具：不必空等到 120 s，直接按失败判据收口。
                    if (sawUser && sawAssistant && !snap.Busy) break;
                    await Task.Delay(500);
                }
                // 未调工具时如实 fail，并在 detail 里给出最后可见行，便于判断模型行为。
                var visible = await Dispatcher.UIThread.InvokeAsync(() =>
                    string.Join(",", liveRuntime?.Rows.TakeLast(12).Select(row => row switch
                    {
                        UserRow => "user",
                        AssistantRow a => $"assistant(len={a.Text.Length})",
                        ToolRow t => "tool:" + t.Name + "(" + t.Status + ")",
                        ThoughtRow => "thought",
                        SystemRow s => "system:" + (s.Text.Length > 60 ? s.Text[..60] : s.Text),
                        ErrorRow e => "error:" + (e.Text.Length > 60 ? e.Text[..60] : e.Text),
                        _ => row.GetType().Name,
                    }) ?? []));
                Check("SA4L/live", sawUser && sawAssistant && sawTool,
                    $"userRow={sawUser} assistantRow={sawAssistant} toolRow(list_workspaces)={sawTool} " +
                    $"busy={liveBusy} elapsed={liveClock.Elapsed.TotalSeconds:0.0}s " +
                    $"prompt='{livePrompt}' rows=[{visible}]");
                Add($"[SA4L] finished elapsed={liveClock.Elapsed.TotalSeconds:0.0}s " +
                    $"surface='{liveRuntime?.LocalId}' model='{liveRuntime?.ModelName}'");
            }
        }
        catch (Exception ex)
        {
            Add($"[FATAL] {ex.GetType().Name}: {ex.Message}");
            Add(ex.StackTrace ?? "");
            failed++;
        }
        finally
        {
            if (live)
            {
                // Live 档：离开 Super 表面、投影回当前工作区（不建会话），再清临时存储根。
                try { await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeLeaveSuperSurface()); }
                catch (Exception ex)
                {
                    Add($"[CLEANUP] leave-super failed {ex.GetType().Name}: {ex.Message}");
                }
                await Task.Delay(300);
                try { SuperagentProbeInjection.Reset(); } catch (Exception) { /* 无替身客户端 */ }
                // 回合落盘在后台线程：等一拍再删临时存储根，避免句柄竞态。
                await Task.Delay(800);
                var liveStoreCleanup = SuperagentProbeInjection.Cleanup();
                var back = await Dispatcher.UIThread.InvokeAsync(() => !vm.IsSuperSurface);
                Add($"[CLEANUP] mode=live leaveSuper={back} store={liveStoreCleanup}");
                Check("SA7/restore", back && (liveStoreCleanup is "deleted" or "absent"),
                    $"superSurface={!back} store='{liveStoreCleanup}' cwd='{vm.Cwd}'");
            }
            else
            {
                // 回原工作区并删临时目录；探针注入与短窗口都在退出前复位。
                try
                {
                    if (_vm is not null && !string.Equals(_vm.Cwd, original, StringComparison.OrdinalIgnoreCase) &&
                        Directory.Exists(original))
                    {
                        await OpenWorkspaceInProcessAsync(original, null);
                        await Task.Delay(600);
                    }
                }
                catch (Exception ex)
                {
                    Add($"[CLEANUP] back-to-origin failed {ex.GetType().Name}: {ex.Message}");
                }

                try { WorkspaceLauncher.Forget(probeWs); } catch (Exception) { /* 注册表不可写 */ }
                try { _vm?.RefreshWorkspacesCommand.Execute(null); } catch (Exception) { /* 退出前的刷新 */ }

                // 自动驾驶心跳会短暂握住 .wci/todo/autopilot.lease.lock：先停调度器再删目录。
                try { await vm.ProbeReleaseWorkspaceAsync(probeWs); } catch (Exception) { /* 已停止 */ }
                var storeCleanup = SuperagentProbeInjection.Cleanup();
                var deleted = SuperagentProbeTryDelete(probeWs);
                Add($"[CLEANUP] workspace={probeWs} delete={deleted} store={storeCleanup}");
                Check("SA7/restore",
                    !string.Equals(_vm?.Cwd, probeWs, StringComparison.OrdinalIgnoreCase) &&
                    (deleted is "deleted" or "absent"),
                    $"cwd='{_vm?.Cwd}' probeWsDir='{deleted}' store='{storeCleanup}'");
            }

            Add($"[SA9] RESULT: {(failed == 0 ? "PASS" : "FAIL")} pass={passed} fail={failed}");
            Save();
        }
    }

    // ───────────────────────────── 夹具与小工具 ─────────────────────────────

    private static async Task<bool> SuperagentProbeWaitAsync(Func<bool?> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            if (await Dispatcher.UIThread.InvokeAsync(condition) is true) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private static string SuperagentProbeGlyph(MainWindowViewModel vm, string localId) =>
        vm.SessionTabs.FirstOrDefault(t => string.Equals(t.LocalId, localId, StringComparison.Ordinal))
            ?.ReportGlyph ?? "";

    private static string SuperagentProbeTip(MainWindowViewModel vm, string localId) =>
        vm.SessionTabs.FirstOrDefault(t => string.Equals(t.LocalId, localId, StringComparison.Ordinal))
            ?.ReportTip ?? "";

    /// <summary>只删本探针在 %TEMP% 下建的夹具目录；句柄还开着时留给退出后的外部清理。</summary>
    private static string SuperagentProbeTryDelete(string path)
    {
        var full = Path.GetFullPath(path);
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            !full.Contains("coax-superagent-", StringComparison.Ordinal))
            return "refused";
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                if (!Directory.Exists(full)) return "absent";
                foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(full, recursive: true);
                return "deleted";
            }
            catch (Exception ex)
            {
                if (attempt == 7) return "failed:" + ex.GetType().Name + ":" + ex.Message;
                Thread.Sleep(300);
            }
        }
        return "failed";
    }
}
#endif
