#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Agent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// Super 审批矩阵策略（R1–R4）真实宿主探针（<c>COAX_PROBE_PERMISSION_POLICY=1</c>，场景 <c>permission-policy</c>）：
/// A 正向（3 条带命令检查的 TODO 创建 / 编辑 / 完成，默认授权下 0 卡且审计无入口原因）；
/// B 负向对照（5 个 R3 命令仍弹卡，覆盖批准 / 拒绝 / 超时 / 取消与 handler 未执行）；
/// C 无人值守（autoContinue 建单不再死路；R4 执行点返回可行动错误码 + 会话流提示）；
/// D 执行点（TODO 验证命令批准后真跑、拒绝后不跑且条目停在 Review）。
/// 报告写 <c>90-permission-policy.probe.txt</c>，断言行走 ProbeSummary。
/// </summary>
public partial class MainWindow
{
    private const string PermissionPolicyProbeFile = "90-permission-policy.probe.txt";
    private const string PermissionPolicyProbeTrigger = "COAX_PROBE_PERMISSION_POLICY";

    private static string PermissionPolicyProbeOut =>
        Environment.GetEnvironmentVariable("COAX_PROBE_PERMISSION_POLICY_OUT")
        ?? Program.ShotDirectory
        ?? Path.Combine(Path.GetTempPath(), "coax-permission-policy-" + Guid.NewGuid().ToString("N")[..8]);

    private async Task RunPermissionPolicyProbeAsync(string dir)
    {
        dir = string.IsNullOrWhiteSpace(dir) ? PermissionPolicyProbeOut : dir;
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        void Add(string text) => lines.Add(text);
        void Check(string stage, bool ok, string detail)
        {
            if (ok) passed++; else failed++;
            lines.Add($"[{stage}].assert.check {(ok ? "pass" : "fail")} {detail}");
        }
        void Save() => File.WriteAllText(Path.Combine(dir, PermissionPolicyProbeFile),
            string.Join("\n", lines) +
            $"\n[PP99] RESULT: {(failed == 0 ? "PASS" : "FAIL")} {passed}/{passed + failed}\n");

        var vm = _vm;
        for (var i = 0; i < 200 && (vm is null || string.IsNullOrWhiteSpace(vm.Cwd)); i++)
        {
            await Task.Delay(100);
            vm = _vm;
        }
        if (vm is null)
        {
            Check("PP0/bootstrap", false, "vm=null");
            Save();
            return;
        }

        var original = vm.Cwd;
        var probeWs = Path.Combine(Path.GetTempPath(), "coax-perm-" + Guid.NewGuid().ToString("N")[..8]);
        var audits = new List<string>();
        try
        {
            Directory.CreateDirectory(probeWs);
            await OpenWorkspaceInProcessAsync(probeWs, null);
            var entered = await WaitAsync(() =>
                _vm is { } v && string.Equals(v.Cwd, probeWs, StringComparison.OrdinalIgnoreCase) &&
                v.ProbeWorkspaceAt(probeWs) is not null, 20000);
            if (!entered) throw new InvalidOperationException("临时工作区未就绪：" + probeWs);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.ProbeEnsureSuperRuntime();
                vm.ProbeAuditSink = line => { lock (audits) audits.Add(line); };
            });

            // ── 库存统计：gated 命令占比（改前 / 改后同一口径） ──
            var (total, gated) = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var descriptors = vm.ProbeAgentDescriptors;
                var gatedCount = descriptors.Count(d =>
                    CommandApprovalPolicy.RequiresEntryCard(d) ||
                    vm.ProbeAgentHasPredicate(d.Name) ||
                    CommandApprovalPolicy.MayRequireExecutionApproval(d.Name));
                return (descriptors.Count, gatedCount);
            });
            Add($"# permission-policy probe out={dir} ws={probeWs}");
            Add($"METRIC commands total={total} gated={gated} ratio={(total == 0 ? 0 : (double)gated / total):0.000}");

            static string Checks(string command) =>
                new JsonArray((JsonNode)new JsonObject { ["kind"] = "command", ["command"] = command }).ToJsonString();

            static string? IdOf(CoaxCommandResult result) =>
                result.Data is JsonObject obj && obj["id"] is JsonValue v && v.TryGetValue<string>(out var id) ? id : null;
            static string? PermissionOf(CoaxCommandResult result) => result.Permission;

            async Task<bool> WaitForCard(int before, int timeoutMs = 8000)
            {
                var deadline = Environment.TickCount64 + timeoutMs;
                while (Environment.TickCount64 < deadline)
                {
                    var count = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
                    if (count > before) return true;
                    await Task.Delay(40);
                }
                return false;
            }
            string[] AuditsSnapshot()
            {
                lock (audits) return audits.ToArray();
            }

            // ═════════ A：默认授权下 3 提建单 → 编辑 → 完成，审批卡 = 0，审计无入口原因 ═════════
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSetAgentAutoApprove(true));
            var aCardsBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
            var aIds = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var create = await vm.ProbeAgentDoAsync("todo.create", new JsonObject
                {
                    ["workspace"] = probeWs,
                    ["title"] = $"PP-A-{i}",
                    ["body"] = "审批矩阵正向探针：带命令检查项的文档级写入",
                    ["checksJson"] = Checks("cmd /c exit 0"),
                }, requestApproval: true);
                var id = IdOf(create);
                if (id is not null) aIds.Add(id);
                Check($"PP-A/create-{i}", create.Ok && id is not null,
                    $"ok={create.Ok} id={id ?? "null"} perm={PermissionOf(create) ?? "-"} err={create.Error ?? "-"}");
            }
            if (aIds.Count < 3) throw new InvalidOperationException("A 场景建单失败");
            var edit = await vm.ProbeAgentDoAsync("todo.edit", new JsonObject
            {
                ["workspace"] = probeWs,
                ["id"] = aIds[0],
                ["acceptance"] = "编辑过的验收说明",
                ["checksJson"] = Checks("cmd /c exit 0"),
            }, requestApproval: true);
            Check("PP-A/edit", edit.Ok, $"ok={edit.Ok} err={edit.Error ?? "-"}");
            var complete = await vm.ProbeAgentDoAsync("todo.complete", new JsonObject
            {
                ["workspace"] = probeWs,
                ["id"] = aIds[0],
                ["summary"] = "A 场景完成",
            }, requestApproval: true);
            var aCardsAfter = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
            Check("PP-A/complete", complete.Ok,
                $"ok={complete.Ok} perm={PermissionOf(complete) ?? "-"} err={complete.Error ?? "-"}");
            Check("PP-A/cards-zero", aCardsAfter - aCardsBefore == 0,
                $"cardsDelta={aCardsAfter - aCardsBefore} before={aCardsBefore} after={aCardsAfter}");

            var aAudit = AuditsSnapshot().Where(line => line.Contains("coax.command", StringComparison.Ordinal)).ToArray();
            var forbidden = new[] { "reason=requires_approval", "reason=argument_requires_approval" };
            var auditClean = aAudit.Length >= 5 && !aAudit.Any(line => forbidden.Any(f => line.Contains(f, StringComparison.Ordinal)));
            Check("PP-A/audit", auditClean,
                $"lines={aAudit.Length} forbidden={aAudit.Count(line => forbidden.Any(f => line.Contains(f, StringComparison.Ordinal)))} " +
                $"sample={string.Join(" || ", aAudit.Take(2))}");

            var queuePath = Path.Combine(probeWs, ".vscode", ".wci", "todo", "queue.json");
            var eventsPath = Path.Combine(probeWs, ".vscode", ".wci", "todo", "events.jsonl");
            var queueText = File.Exists(queuePath) ? File.ReadAllText(queuePath) : "";
            var eventsText = File.Exists(eventsPath) ? File.ReadAllText(eventsPath) : "";
            var queueOk = false;
            int queueItems = 0;
            try
            {
                var q = JsonNode.Parse(queueText) as JsonObject;
                queueItems = (q?["items"] as JsonArray)?.Count ?? 0;
                queueOk = queueItems >= 3 && queueText.Contains("PP-A-0") && queueText.Contains("PP-A-2");
            }
            catch (Exception) { /* 解析失败按未落库 */ }
            Check("PP-A/queue", queueOk, $"exists={File.Exists(queuePath)} items={queueItems}");
            var createdEvents = eventsText.Split('\n').Count(l => l.Contains("\"todo.created\"", StringComparison.Ordinal));
            Check("PP-A/events",
                File.Exists(eventsPath) && createdEvents >= 3 && eventsText.Contains(aIds[0], StringComparison.Ordinal),
                $"exists={File.Exists(eventsPath)} created={createdEvents} hasId={eventsText.Contains(aIds[0], StringComparison.Ordinal)}");

            // 询问模式下再验一次：编辑 / 建单（文档级）本身 0 卡。
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSetAgentAutoApprove(false));
            var askCardsBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
            var askCreate = await vm.ProbeAgentDoAsync("todo.create", new JsonObject
            {
                ["workspace"] = probeWs,
                ["title"] = "PP-A-ask",
                ["body"] = "询问模式下文档级写入不弹卡",
                ["checksJson"] = Checks("cmd /c exit 0"),
            }, requestApproval: true);
            var askEdit = await vm.ProbeAgentDoAsync("todo.edit", new JsonObject
            {
                ["workspace"] = probeWs,
                ["id"] = IdOf(askCreate) ?? "",
                ["body"] = "编辑也不弹卡",
            }, requestApproval: true);
            var askCardsAfter = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
            Check("PP-A/ask-mode-writes-zero", askCreate.Ok && askEdit.Ok && askCardsAfter == askCardsBefore,
                $"create={askCreate.Ok} edit={askEdit.Ok} cardsDelta={askCardsAfter - askCardsBefore}");

            // ── 指标采集：询问模式跑 create → edit → complete，统计卡数 / 原因分组 / 首次通过 ──
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.ProbeSetAgentAutoApprove(false);
                lock (audits) audits.Clear();
            });
            var metricCards = 0;
            var metricPass = 0;
            var metricTotal = 0;
            var metricAudits = new List<string>();
            async Task RunMetric(string name, JsonObject args)
            {
                metricTotal++;
                var before = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
                var t = vm.ProbeAgentDoAsync(name, args, requestApproval: true);
                var carded = await WaitForCard(before, 2500);
                if (carded)
                {
                    metricCards++;
                    await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeResolveCommandCard(true));
                }
                var r = await t;
                if (r.Ok && !carded) metricPass++;
                lock (metricAudits) metricAudits.AddRange(AuditsSnapshot().TakeLast(2));
            }
            await RunMetric("todo.create", new JsonObject
            {
                ["workspace"] = probeWs, ["title"] = "PP-M-create", ["body"] = "指标采集 create",
                ["checksJson"] = Checks("cmd /c exit 0"),
            });

            await RunMetric("todo.edit", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = aIds[1], ["acceptance"] = "指标编辑",
                ["checksJson"] = Checks("cmd /c exit 0"),
            });
            await RunMetric("todo.complete", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = aIds[1], ["summary"] = "指标完成",
            });
            var reasons = AuditsSnapshot()
                .Where(l => l.Contains("coax.command", StringComparison.Ordinal))
                .SelectMany(l => l.Split(' '))
                .Where(tok => tok.StartsWith("reason=", StringComparison.Ordinal))
                .GroupBy(tok => tok)
                .Select(g => $"{g.Key}:{g.Count()}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();
            Add($"METRIC scenario=abc ask-mode cards={metricCards} commands={metricTotal} " +
                $"firstPass={(metricTotal == 0 ? 0 : (double)metricPass / metricTotal):0.000} " +
                $"reasons=[{string.Join(",", reasons)}]");

            // ═════════ B：R3 负向对照（5 条命令仍弹卡，四终态语义不变） ═════════
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSetAgentAutoApprove(false));
            lock (audits) audits.Clear();
            async Task<(bool Carded, CoaxCommandResult Result)> RunCarded(string label, string name, JsonObject args,
                string mode)
            {
                var before = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
                using var cts = new CancellationTokenSource();
                var task = vm.ProbeAgentDoAsync(name, args, requestApproval: true, autoContinue: false, ct: cts.Token);
                var carded = await WaitForCard(before, 4000);
                if (carded && mode is "approve" or "deny")
                {
                    var target = mode == "approve";
                    await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeResolveCommandCard(target));
                }
                else if (carded && mode == "cancel")
                {
                    cts.Cancel();
                }
                CoaxCommandResult result;
                try
                {
                    result = await task.WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch (TimeoutException)
                {
                    result = CoaxCommandResult.Failure("PROBE_TIMEOUT");
                }
                Add($"B/{label} carded={carded} mode={mode} result={result.Ok} perm={result.Permission ?? "-"} " +
                    $"err={result.Error ?? "-"}");
                return (carded, result);
            }

            // 准备：一条真实存在用于批准删除的 TODO
            var bTodoCreate = await vm.ProbeAgentDoAsync("todo.create", new JsonObject
            {
                ["workspace"] = probeWs, ["title"] = "PP-B-delete", ["body"] = "批准后删除",
            }, requestApproval: true);
            var bTodoId = IdOf(bTodoCreate) ?? "";

            var oldTimeout = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.ProbeSetApprovalTimeout(TimeSpan.FromMilliseconds(500)));
            var bMailSend = await RunCarded("mail.send", "mail.send", new JsonObject
            {
                ["account"] = "probe", ["to"] = "a@b.c", ["subject"] = "probe", ["text"] = "probe",
            }, "timeout");
            await Dispatcher.UIThread.InvokeAsync(() => { vm.ProbeSetApprovalTimeout(oldTimeout); });
            var bSessionDelete = await RunCarded("session.delete", "session.delete", new JsonObject
            {
                ["workspace"] = probeWs, ["sessionId"] = "probe-none",
            }, "deny");
            var bTodoDelete = await RunCarded("todo.delete", "todo.delete", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = bTodoId,
            }, "approve");
            var bMailAccountDelete = await RunCarded("mail.account.delete", "mail.account.delete", new JsonObject
            {
                ["id"] = "probe-account",
            }, "deny");
            var bChannelDelete = await RunCarded("notification.channels.delete", "notification.channels.delete",
                new JsonObject { ["name"] = "probe-channel" }, "cancel");

            Check("PP-B/mail.send", bMailSend.Carded && bMailSend.Result.Permission == "PERMISSION_TIMEOUT",
                $"carded={bMailSend.Carded} perm={bMailSend.Result.Permission}");
            Check("PP-B/session.delete", bSessionDelete.Carded && bSessionDelete.Result.Permission == "PERMISSION_DENIED",
                $"carded={bSessionDelete.Carded} perm={bSessionDelete.Result.Permission}");
            Check("PP-B/todo.delete",
                bTodoDelete.Carded && bTodoDelete.Result.Ok &&
                await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(bTodoId)) is null,
                $"carded={bTodoDelete.Carded} ok={bTodoDelete.Result.Ok} " +
                $"gone={await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(bTodoId)) is null}");
            Check("PP-B/mail.account.delete",
                bMailAccountDelete.Carded && bMailAccountDelete.Result.Permission == "PERMISSION_DENIED",
                $"carded={bMailAccountDelete.Carded} perm={bMailAccountDelete.Result.Permission}");
            Check("PP-B/notification.channels.delete",
                bChannelDelete.Carded && bChannelDelete.Result.Permission == "PERMISSION_CANCELLED",
                $"carded={bChannelDelete.Carded} perm={bChannelDelete.Result.Permission}");

            var bAudit = AuditsSnapshot().Where(l => l.Contains("coax.command", StringComparison.Ordinal)).ToArray();
            Check("PP-B/denied-audit",
                bAudit.Count(l => l.Contains("denied=true", StringComparison.Ordinal)) >= 4 &&
                bAudit.Any(l => l.Contains("name=session.delete", StringComparison.Ordinal) && l.Contains("denied=true", StringComparison.Ordinal)) &&
                bAudit.Any(l => l.Contains("name=mail.send", StringComparison.Ordinal) && l.Contains("decision=timeout", StringComparison.Ordinal)) &&
                bAudit.Any(l => l.Contains("name=notification.channels.delete", StringComparison.Ordinal) && l.Contains("decision=cancelled", StringComparison.Ordinal)),
                $"denied={bAudit.Count(l => l.Contains("denied=true", StringComparison.Ordinal))}");

            // 拒绝的 todo.delete 不执行 handler：再检查一张拒绝卡不删条目。
            var bTodo2Create = await vm.ProbeAgentDoAsync("todo.create", new JsonObject
            {
                ["workspace"] = probeWs, ["title"] = "PP-B-keep", ["body"] = "拒绝后仍在",
            }, requestApproval: true);
            var bTodo2Id = IdOf(bTodo2Create) ?? "";
            var bTodo2Deny = await RunCarded("todo.delete-deny", "todo.delete", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = bTodo2Id,
            }, "deny");
            var stillThere = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(bTodo2Id));
            Check("PP-B/deny-not-executed",
                bTodo2Deny.Result.Permission == "PERMISSION_DENIED" && stillThere is not null,
                $"perm={bTodo2Deny.Result.Permission} exists={stillThere is not null}");

            // ═════════ C：无人值守（autoContinue） ═════════
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSetAgentAutoApprove(true));
            var cCreate = await vm.ProbeAgentDoAsync("todo.create", new JsonObject
            {
                ["workspace"] = probeWs, ["title"] = "PP-C-auto", ["body"] = "自动轮建单不再死路",
                ["checksJson"] = Checks("cmd /c exit 0"),
            }, requestApproval: true, autoContinue: true);
            var cEdit = await vm.ProbeAgentDoAsync("todo.edit", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = IdOf(cCreate) ?? "", ["acceptance"] = "自动轮编辑",
            }, requestApproval: true, autoContinue: true);
            Check("PP-C/auto-create-edit",
                cCreate.Ok && cEdit.Ok && cCreate.Permission is null && cEdit.Permission is null,
                $"createOk={cCreate.Ok} editOk={cEdit.Ok} perm={cCreate.Permission ?? cEdit.Permission ?? "-"}");

            var cRowsBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentSystemRows.Count);
            var cComplete = await vm.ProbeAgentDoAsync("todo.complete", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = IdOf(cCreate) ?? "", ["summary"] = "自动轮完成",
            }, requestApproval: true, autoContinue: true);
            var cRows = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentSystemRows.Skip(cRowsBefore).ToArray());
            Check("PP-C/auto-execution-gate",
                cComplete.Permission == "PERMISSION_REQUIRED_AUTO" &&
                !string.IsNullOrWhiteSpace(cComplete.Message) &&
                cRows.Any(row => row.Contains("Auto-continue", StringComparison.Ordinal)),
                $"perm={cComplete.Permission ?? "-"} message='{cComplete.Message ?? ""}' rows={cRows.Length}");

            var cWorkflow = await vm.ProbeAgentDoAsync("workflow.run", new JsonObject
            {
                ["workspace"] = probeWs, ["name"] = "probe-none",
            }, requestApproval: true, autoContinue: true);
            var cRows2 = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentSystemRows.Skip(cRowsBefore).ToArray());
            Check("PP-C/workflow-run-auto",
                cWorkflow.Permission == "PERMISSION_REQUIRED_AUTO" &&
                !string.IsNullOrWhiteSpace(cWorkflow.Message) &&
                cRows2.Any(row => row.Contains("workflow.run", StringComparison.Ordinal)),
                $"perm={cWorkflow.Permission ?? "-"} message='{cWorkflow.Message ?? ""}'");

            // ═════════ D：执行点门禁（批准真跑 / 拒绝不跑且停在 Review） ═════════
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeSetAgentAutoApprove(false));
            lock (audits) audits.Clear();
            var dCreate = await vm.ProbeAgentDoAsync("todo.create", new JsonObject
            {
                ["workspace"] = probeWs, ["title"] = "PP-D-approve", ["body"] = "执行点批准后跑命令",
                ["checksJson"] = Checks("cmd /c echo ran> approved_marker.txt"),
            }, requestApproval: true);
            var dId = IdOf(dCreate) ?? "";
            var dBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
            var dTask = vm.ProbeAgentDoAsync("todo.complete", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = dId, ["summary"] = "D 批准",
            }, requestApproval: true);
            var dCarded = await WaitForCard(dBefore, 4000);
            var dDetails = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentCommandCardDetails.ToArray());
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeResolveCommandCard(true));
            var dResult = await dTask.WaitAsync(TimeSpan.FromSeconds(20));
            var dMarker = File.Exists(Path.Combine(probeWs, "approved_marker.txt"));
            var dItem = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(dId));
            var dAudit = AuditsSnapshot();
            Check("PP-D/approve-runs",
                dCarded && dResult.Ok && dItem is { Status: TodoStatus.Done } && dMarker &&
                dAudit.Any(l => l.Contains("reason=execution_gate", StringComparison.Ordinal) &&
                                l.Contains("decision=approved", StringComparison.Ordinal)),
                $"carded={dCarded} ok={dResult.Ok} status={dItem?.Status} marker={dMarker} " +
                $"permission={dResult.Permission ?? "-"} err={dResult.Error ?? "-"}");
            Check("PP-D/card-readable",
                dDetails.Length > 0 &&
                dDetails.Any(card => card.Contains("If approved, this runs immediately", StringComparison.Ordinal)) &&
                !dDetails.Any(card => card.Contains("needs your approval", StringComparison.OrdinalIgnoreCase)),
                $"cards={string.Join(" || ", dDetails.Take(2))}");

            var dDenyCreate = await vm.ProbeAgentDoAsync("todo.create", new JsonObject
            {
                ["workspace"] = probeWs, ["title"] = "PP-D-deny", ["body"] = "执行点拒绝后不跑",
                ["checksJson"] = Checks("cmd /c echo denied> denied_marker.txt"),
            }, requestApproval: true);
            var dDenyId = IdOf(dDenyCreate) ?? "";
            var reviewSet = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var store = vm.ProbeWorkspaceAt(probeWs)?.TodoStore;
                return store is not null && store.RequestReview(dDenyId, [], null, "探针提交完成申请", false, "agent");
            });
            var dDenyBefore = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeAgentPermissionCardCount);
            var dDenyTask = vm.ProbeAgentDoAsync("todo.complete", new JsonObject
            {
                ["workspace"] = probeWs, ["id"] = dDenyId, ["summary"] = "D 拒绝",
            }, requestApproval: true);
            var dDenyCarded = await WaitForCard(dDenyBefore, 4000);
            await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeResolveCommandCard(false));
            var dDenyResult = await dDenyTask.WaitAsync(TimeSpan.FromSeconds(20));
            var dDenyMarker = File.Exists(Path.Combine(probeWs, "denied_marker.txt"));
            var dDenyItem = await Dispatcher.UIThread.InvokeAsync(() => vm.ProbeWorkspaceAt(probeWs)?.TodoStore.Get(dDenyId));
            var dDenyAudit = AuditsSnapshot();
            Check("PP-D/deny-not-run-stays-review",
                reviewSet && dDenyCarded && dDenyResult.Permission == "PERMISSION_DENIED" && !dDenyMarker &&
                dDenyItem is { Status: TodoStatus.Review } &&
                dDenyAudit.Any(l => l.Contains("reason=execution_gate", StringComparison.Ordinal) &&
                                    l.Contains("denied=true", StringComparison.Ordinal)),
                $"reviewSet={reviewSet} carded={dDenyCarded} perm={dDenyResult.Permission ?? "-"} " +
                $"marker={dDenyMarker} status={dDenyItem?.Status} " +
                $"audit={dDenyAudit.LastOrDefault(l => l.Contains("execution_gate", StringComparison.Ordinal)) ?? "-"}");
        }
        catch (Exception ex)
        {
            Add($"[FATAL] {ex.GetType().Name}: {ex.Message}");
            Add(ex.StackTrace ?? "");
            failed++;
        }
        finally
        {
            try
            {
                if (_vm is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _vm.ProbeAgentCancelApprovals();
                        _vm.ProbeAuditSink = null;
                    });
                }
            }
            catch (Exception) { /* 收口失败不影响报告 */ }
            try
            {
                if (_vm is not null && !string.Equals(_vm.Cwd, original, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(original))
                {
                    await OpenWorkspaceInProcessAsync(original, null);
                    await Task.Delay(400);
                }
            }
            catch (Exception ex)
            {
                Add($"[CLEANUP] back-to-origin failed {ex.GetType().Name}: {ex.Message}");
            }
            try { WorkspaceLauncher.Forget(probeWs); } catch (Exception) { /* 注册表不可写 */ }
            try { await _vm!.ProbeReleaseWorkspaceAsync(probeWs); } catch (Exception) { /* 已停止 */ }
            try
            {
                if (Directory.Exists(probeWs)) Directory.Delete(probeWs, true);
            }
            catch (Exception) { /* 目录占用留待临时目录清理 */ }
            try { await Dispatcher.UIThread.InvokeAsync(() => { _vm?.ProbeSetApprovalTimeout(TimeSpan.FromMinutes(10)); }); }
            catch (Exception) { /* 恢复失败不影响退出 */ }
            Save();
        }
    }
}
#endif
