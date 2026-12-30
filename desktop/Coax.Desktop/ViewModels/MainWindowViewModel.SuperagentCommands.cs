using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Todo;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// B1/B2 命令面的窗口实现：每条命令只做目标解析与既有 ViewModel / Service 接线，
/// 业务写入仍复用会话、Automation、WorkflowRunner、TodoStore 与变更台账。
/// </summary>
public partial class MainWindowViewModel : ISuperagentCommandHost
{
    IUiDispatcher ISuperagentCommandHost.Ui => _ui;

    /// <summary>清空会话流选区：选区协调器挂在窗口上，VM 只发请求。</summary>
    public event Action? TranscriptSelectionClearRequested;

    public Task<SuperagentOutcome> CompactContextAsync(CancellationToken ct)
    {
        EnsureSuperRuntime();
        return _superSession is { } session
            ? session.CompactContextAsync(ct)
            : Task.FromResult(SuperagentOutcome.Fail("SUPERAGENT_DISABLED", "Super agent 未启用"));
    }

    /// <summary>
    /// 输入栏选中的 Super 命令：目录与执行都在 <see cref="SuperagentSession"/> 一侧，这里只做两件事——
    /// 把失败原因显示到输入栏、命令独占整段输入时清空输入框（用户后写的正文保留）。
    /// </summary>
    private async Task ExecuteSuperCommandAsync(string name)
    {
        if (_superSession is not { } session) return;
        var commandOnly = SuperagentCommands.IsCommandOnly(InputText, name);
        var outcome = await session.ExecuteCommandAsync(name).ConfigureAwait(true);
        if (outcome.Error is { } error)
        {
            // 会话已把原因写进会话流，这里再给一次输入栏可读提示。
            ShowToast($"/{name}: {outcome.Message ?? error}");
            return;
        }
        if (commandOnly) InputText = "";
    }

    // ───────────────────────────── 会话 ─────────────────────────────

    async Task<SuperagentOutcome> ISuperagentCommandHost.SessionActivateAsync(
        string workspace, string sessionId, bool replay)
    {
        var path = ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
        if (path is null) return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!await EnterWorkspaceAsync(path).ConfigureAwait(true))
            return SuperagentOutcome.Fail("WORKSPACE_NOT_ENTERED", "工作区不可进入：" + workspace);

        if (FindRuntime(sessionId) is { } runtime)
        {
            ShowMainPanel(MainPanel.Conversation);
            ActivateSession(runtime);
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["sessionId"] = runtime.SessionId.Length > 0 ? runtime.SessionId : runtime.LocalId,
                ["localId"] = runtime.LocalId,
                ["active"] = true,
            });
        }
        return await RestoreSessionAsync(path, sessionId, replay).ConfigureAwait(true);
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.SessionCloseAsync(string? workspace, string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            var path = ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
            if (path is null) return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
            if (!await EnterWorkspaceAsync(path).ConfigureAwait(true))
                return SuperagentOutcome.Fail("WORKSPACE_NOT_ENTERED", "工作区不可进入：" + workspace);
        }
        if (FindRuntime(sessionId) is not { } runtime)
            return SuperagentOutcome.Fail("SESSION_NOT_FOUND", "没有匹配该 id 的已打开会话");
        var localId = runtime.LocalId;
        await CloseSessionTabAsync(new SessionTabRow(localId, runtime.TrajectoryTitle)).ConfigureAwait(true);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["sessionId"] = sessionId,
            ["localId"] = localId,
            ["closed"] = FindRuntime(sessionId) is null,
        });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.SessionRenameAsync(
        string workspace, string sessionId, string title)
    {
        var path = ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
        if (path is null) return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var clean = title.Trim();
        if (clean.Length == 0) return SuperagentOutcome.Fail("TITLE_REQUIRED", "标题不能为空");
        if (!GrokSessionDisk.RenameSession(sessionId, clean, path))
            return SuperagentOutcome.Fail("SESSION_NOT_FOUND", "未找到该会话");
        AddLog($"已重命名会话 {sessionId} → {clean}", "session");
        AddAction($"Renamed session: {clean}", "session", "Session title updated");
        await RefreshSessionsAsync().ConfigureAwait(true);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["sessionId"] = sessionId,
            ["title"] = clean,
        });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.SessionSetPinnedAsync(
        string? workspace, string sessionId, bool? pinned)
    {
        var path = string.IsNullOrWhiteSpace(workspace)
            ? _state.Cwd
            : ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
        if (path is null) return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (!await EnterWorkspaceAsync(path).ConfigureAwait(true))
            return SuperagentOutcome.Fail("WORKSPACE_NOT_ENTERED", "工作区不可进入：" + workspace);
        var desired = pinned ?? !_pinnedSessions.Contains(sessionId);
        if (desired) _pinnedSessions.Add(sessionId);
        else _pinnedSessions.Remove(sessionId);
        SavePins();
        ApplySessionFilter();
        AddAction(desired ? $"Pinned session {sessionId}" : $"Unpinned session {sessionId}", "session", "");
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["sessionId"] = sessionId,
            ["pinned"] = desired,
        });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.SessionDeleteAsync(string workspace, string sessionId)
    {
        var path = ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
        if (path is null) return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        // 运行中的会话仍被 agent 进程写盘：先关页签再删除，避免删掉正在写的目录。
        if (FindRuntime(sessionId) is { } live)
            return SuperagentOutcome.Fail("SESSION_OPEN",
                $"会话仍在页签中运行（{live.LocalId}）：先关闭会话再删除");
        // 另一活窗口持有属主 / 正在接管：拒绝替它关闭会话（设计 2026-12-18 §5.3）。
        var store = _state.LeaderClaims;
        var claim = store?.Read(sessionId, path);
        if (store is not null && (store.IsOwnedByOther(claim) || store.HasForeignLiveTakeover(claim)))
            return SuperagentOutcome.Fail("SESSION_OWNED_ELSEWHERE",
                "会话正被另一个窗口使用：" + sessionId);
        // 无主常驻会话：先让 leader 关闭，再删磁盘目录（无 claim / 他窗口属主不关）。
        await CloseLeaderSessionRemotelyAsync(sessionId, path, "delete").ConfigureAwait(true);
        if (!GrokSessionDisk.DeleteSession(sessionId, path))
            return SuperagentOutcome.Fail("SESSION_NOT_FOUND", "未找到该会话（或目录被占用无法删除）");
        AddLog($"已删除会话 {sessionId}", "session");
        AddAction($"Deleted session {sessionId}", "session", "Session removed from disk");
        await RefreshSessionsAsync().ConfigureAwait(true);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["sessionId"] = sessionId,
            ["deleted"] = true,
        });
    }

    Task<SuperagentOutcome> ISuperagentCommandHost.SessionRestoreAsync(
        string workspace, string sessionId, bool replay)
    {
        var path = ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
        if (path is null)
            return Task.FromResult(SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace));
        return RestoreSessionAsync(path, sessionId, replay);
    }

    private async Task<SuperagentOutcome> RestoreSessionAsync(string workspacePath, string sessionId, bool replay)
    {
        if (!await EnterWorkspaceAsync(workspacePath).ConfigureAwait(true))
            return SuperagentOutcome.Fail("WORKSPACE_NOT_ENTERED", "工作区不可进入");
        if (FindRuntime(sessionId) is { } existing)
        {
            ShowMainPanel(MainPanel.Conversation);
            ActivateSession(existing);
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["sessionId"] = sessionId,
                ["localId"] = existing.LocalId,
                ["restored"] = true,
            });
        }
        var disk = SessionDiscovery.ListSessions(workspacePath, null).Sessions
            .FirstOrDefault(session => string.Equals(session.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
        if (disk is null) return SuperagentOutcome.Fail("SESSION_NOT_FOUND", "磁盘上没有该会话");
        var item = new SessionListItem(disk.SessionId,
            string.IsNullOrWhiteSpace(disk.Title) ? disk.SessionId : disk.Title, disk.UpdatedAt ?? "", null, null);
        if (replay) await LoadSessionAsync(item).ConfigureAwait(true);
        else await ResumeSessionAsync(item).ConfigureAwait(true);
        var runtime = FindRuntime(sessionId);
        if (runtime is null)
            return SuperagentOutcome.Fail("SESSION_LOAD_FAILED", "当前工作区没有运行中的 agent，无法载入会话");
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["sessionId"] = sessionId,
            ["localId"] = runtime.LocalId,
            ["replay"] = replay,
        });
    }

    private async Task<bool> EnterWorkspaceAsync(string workspacePath)
    {
        if (string.Equals(WorkspaceLauncher.Normalize(_state.Cwd), workspacePath, StringComparison.OrdinalIgnoreCase))
            return true;
        return await ((ISuperagentToolHost)this).SuperagentEnterWorkspaceAsync(workspacePath).ConfigureAwait(true) is not null;
    }

    // ───────────────────────────── Automation ─────────────────────────────

    SuperagentOutcome ISuperagentCommandHost.AutomationGet(string id, string? workspace)
    {
        if (SuperagentAutomationCapability.Find(AutomationService.AllJobs, id, workspace) is not { } job)
            return SuperagentOutcome.Fail("AUTOMATION_NOT_FOUND", "没有匹配该 id 的自动化作业");
        return SuperagentOutcome.Ok(SuperagentAutomationCapability.Detail(job));
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.AutomationLogsAsync(string id, string? workspace,
        int limit)
    {
        if (SuperagentAutomationCapability.Find(AutomationService.AllJobs, id, workspace) is not { } job)
            return SuperagentOutcome.Fail("AUTOMATION_NOT_FOUND", "没有匹配该 id 的自动化作业");
        // @all 的主作业在触发工作区落日志：扫描全部已登记工作区；具体工作区只看自己。
        IReadOnlyList<string> roots;
        if (string.IsNullOrWhiteSpace(job.Workspace) || AutomationService.IsCrossWorkspaceTarget(job.Workspace))
        {
            roots = await _ui.InvokeAsync(() =>
                (IReadOnlyList<string>)((ISuperagentToolHost)this).SuperagentListWorkspaces()
                    .Select(row => row.Path).ToList()).ConfigureAwait(true);
        }
        else
        {
            roots = [job.Workspace];
        }
        return SuperagentOutcome.Ok(
            SuperagentAutomationLogs.Rows(job, AutomationService.RecentSkips, roots, limit));
    }

    SuperagentOutcome ISuperagentCommandHost.ConfigRead(string target) => SuperagentConfigRead.Read(target);

    Task<SuperagentOutcome> ISuperagentCommandHost.AutomationEditAsync(SuperagentAutomationEdit edit)
    {
        if (SuperagentAutomationCapability.Find(AutomationService.AllJobs, edit.Id, edit.Workspace) is not { } job)
            return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_NOT_FOUND", "没有匹配该 id 的自动化作业"));

        var targetPath = job.Workspace;
        if (!string.IsNullOrWhiteSpace(edit.Target))
        {
            if (job.Action is not null)
                return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_BAD_ARGS", "启停作业不能改目标工作区"));
            targetPath = ResolveAutomationTarget(edit.Target!);
            if (targetPath is null)
                return Task.FromResult(SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND",
                    "目标工作区不存在：" + edit.Target));
        }

        var (next, errorCode, message) = SuperagentAutomationCapability.Merge(job, edit, targetPath);
        if (next is null)
            return Task.FromResult(SuperagentOutcome.Fail(errorCode ?? "AUTOMATION_BAD_ARGS",
                message ?? "自动化作业字段无效"));
        try
        {
            var updated = AutomationService.UpsertJob(next.Id, next.Name, next.Cron, next.Prompt, targetPath,
                next.Enabled, next.Precheck, next.ReuseSession, next.MissedRunGraceMinutes, next.Trigger,
                next.Task, next.Script, next.Input, next.Channels, next.RunAgent, next.AgentPrompt,
                next.AgentTimeoutMs, next.Action);
            var moved = !string.Equals(SuperagentAutomationCapability.NormalizeKey(job.Workspace),
                SuperagentAutomationCapability.NormalizeKey(targetPath), StringComparison.OrdinalIgnoreCase);
            if (moved && !AutomationService.DeleteJob(job.Id, job.Workspace))
            {
                // 新目标已落盘但旧副本删不掉：回滚新副本，避免同一 id 出现两条作业。
                AutomationService.DeleteJob(updated.Id, targetPath);
                return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_WRITE_FAILED",
                    "目标已写入，但旧工作区的副本删除失败，已回滚"));
            }
            if (moved)
                AddLog($"Super agent 改写作业目标：{job.Id} {job.Workspace} → {targetPath}（审计）", "superagent");
            return Task.FromResult(SuperagentOutcome.Ok(SuperagentAutomationCapability.Detail(updated)));
        }
        catch (Exception ex)
        {
            AddLog("Super agent 编辑自动化失败：" + ex.Message, "superagent");
            return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_WRITE_FAILED", ex.Message));
        }
    }

    /// <summary>target 参数解析：sentinel 原样透传（@control 交给 Merge 拒绝），其余按已登记工作区解析。</summary>
    private string? ResolveAutomationTarget(string target)
    {
        if (AutomationService.IsSuperTarget(target)) return AutomationService.SuperTarget;
        if (AutomationService.IsAllWorkspacesTarget(target)) return AutomationService.AllWorkspacesTarget;
        if (AutomationService.IsControlTarget(target)) return AutomationService.ControlTarget;
        return ((ISuperagentToolHost)this).SuperagentResolveWorkspace(target);
    }

    Task<SuperagentOutcome> ISuperagentCommandHost.AutomationDeleteAsync(string id, string? workspace)
    {
        if (SuperagentAutomationCapability.Find(AutomationService.AllJobs, id, workspace) is not { } job)
            return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_NOT_FOUND", "没有匹配该 id 的自动化作业"));
        if (!AutomationService.DeleteJob(job.Id, job.Workspace))
            return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_DELETE_FAILED", "删除失败"));
        return Task.FromResult(SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = job.Id,
            ["workspace"] = job.Workspace,
            ["deleted"] = true,
        }));
    }

    Task<SuperagentOutcome> ISuperagentCommandHost.AutomationSetEnabledAsync(
        string id, string? workspace, bool enabled)
    {
        if (SuperagentAutomationCapability.Find(AutomationService.AllJobs, id, workspace) is not { } job)
            return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_NOT_FOUND", "没有匹配该 id 的自动化作业"));
        AutomationService.SetJobEnabled(job.Id, job.Workspace, enabled);
        return Task.FromResult(SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = job.Id,
            ["workspace"] = job.Workspace,
            ["enabled"] = enabled,
        }));
    }

    Task<SuperagentOutcome> ISuperagentCommandHost.AutomationRunAsync(string id, string? workspace)
    {
        if (SuperagentAutomationCapability.Find(AutomationService.AllJobs, id, workspace) is not { } job)
            return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_NOT_FOUND", "没有匹配该 id 的自动化作业"));
        // 作业目标工作区还没驻留时先补状态：FireNow 按实例分配 Owner，缺实例会当成「未驻留」失败。
        if (!string.IsNullOrWhiteSpace(job.Workspace) && !AutomationService.IsCrossWorkspaceTarget(job.Workspace))
            WorkspaceStateFor(job.Workspace, create: true);
        var fired = AutomationService.FireNow(job.Id, job.Workspace);
        return Task.FromResult(fired
            ? SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = job.Id,
                ["workspace"] = job.Workspace,
                ["fired"] = true,
            })
            : SuperagentOutcome.Fail("AUTOMATION_TRIGGER_FAILED", "目标工作区未驻留，触发失败"));
    }

    Task<SuperagentOutcome> ISuperagentCommandHost.AutomationValidateAsync(string? id, string? workspace,
        string? name, string? prompt, string? cron, string? scheduleKind)
    {
        CronJob? job = null;
        if (!string.IsNullOrWhiteSpace(id))
        {
            job = SuperagentAutomationCapability.Find(AutomationService.AllJobs, id, workspace);
            if (job is null) return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_NOT_FOUND", "没有匹配该 id 的自动化作业"));
        }
        var trigger = string.IsNullOrWhiteSpace(scheduleKind) ? job?.Trigger ?? "cron" : scheduleKind.Trim().ToLowerInvariant();
        var issues = new List<string>();
        if (trigger is not ("cron" or "turn")) issues.Add("scheduleKind 只能是 cron 或 turn");
        var jobName = string.IsNullOrWhiteSpace(name) ? job?.Name ?? "" : name.Trim();
        if (jobName.Length == 0) issues.Add("name 不能为空");
        var jobPrompt = prompt ?? job?.Prompt ?? "";
        if (jobPrompt.Trim().Length == 0 && string.IsNullOrWhiteSpace(job?.Task) && string.IsNullOrWhiteSpace(job?.Script))
            issues.Add("prompt 不能为空（脚本作业可只填 script）");
        if (trigger == "cron")
        {
            var expression = string.IsNullOrWhiteSpace(cron) ? job?.Cron ?? "" : cron.Trim();
            if (expression.Length == 0) issues.Add("cron 作业必须提供 cron");
            else if (!CronExpression.TryParse(expression, out _, out var error)) issues.Add(error ?? "cron 表达式无效");
        }
        if (issues.Count > 0)
            return Task.FromResult(SuperagentOutcome.Fail("AUTOMATION_INVALID", string.Join("；", issues)));
        return Task.FromResult(SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["valid"] = true,
            ["trigger"] = trigger,
        }));
    }

    // ───────────────────────────── 工作流 ─────────────────────────────

    SuperagentOutcome ISuperagentCommandHost.WorkflowList(string? workspace, string? storage, string? filter)
    {
        if (!TryResolveWorkflowTarget(workspace, out var state, out var runner, out var error)) return error!;
        var entries = runner.Catalog();
        var needle = filter?.Trim() ?? "";
        var rows = new System.Text.Json.Nodes.JsonArray();
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(storage) &&
                !string.Equals(entry.Storage, storage.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (needle.Length > 0 &&
                !entry.Stem.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                !(entry.ScriptFile?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false))
                continue;
            rows.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = entry.Stem,
                ["path"] = entry.ScriptFile,
                ["storage"] = entry.Storage,
            });
        }
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["workflows"] = rows,
            ["workspace"] = state.Cwd,
        });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.WorkflowRunAsync(
        string? workspace, string name, string? input)
    {
        if (!TryResolveWorkflowTarget(workspace, out var state, out var runner, out var error)) return error!;
        if (ResolveWorkflowId(runner, name) is not { } id)
            return SuperagentOutcome.Fail("WORKFLOW_NOT_FOUND", "没有匹配该名称的脚本：" + name);
        EnsureServicesStarted(state);
        var result = await runner.RunAsync(id, string.IsNullOrWhiteSpace(input) ? null : input, false)
            .ConfigureAwait(true);
        if (result["error"] is not null)
            return SuperagentOutcome.Fail("WORKFLOW_RUN_FAILED", Json.StrOf(result, "message") ?? "运行失败");
        return SuperagentOutcome.Ok(result);
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.WorkflowWaitAsync(
        string? workspace, string name, int timeoutMs)
    {
        if (!TryResolveWorkflowTarget(workspace, out _, out var runner, out var error)) return error!;
        if (ResolveWorkflowId(runner, name) is not { } id)
            return SuperagentOutcome.Fail("WORKFLOW_NOT_FOUND", "没有匹配该名称的脚本：" + name);
        var result = await runner.WaitAsync(id, Math.Clamp(timeoutMs, 1_000, 600_000)).ConfigureAwait(true);
        return result["error"] is not null
            ? SuperagentOutcome.Fail("WORKFLOW_WAIT_FAILED", Json.StrOf(result, "message") ?? "等待失败")
            : SuperagentOutcome.Ok(result);
    }

    SuperagentOutcome ISuperagentCommandHost.WorkflowStop(string? workspace, string name)
    {
        if (!TryResolveWorkflowTarget(workspace, out _, out var runner, out var error)) return error!;
        if (ResolveWorkflowId(runner, name) is not { } id)
            return SuperagentOutcome.Fail("WORKFLOW_NOT_FOUND", "没有匹配该名称的脚本：" + name);
        runner.Stop(id);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = name,
            ["stopped"] = true,
        });
    }

    SuperagentOutcome ISuperagentCommandHost.WorkflowCreate(string? workspace, string name, string? storage)
    {
        if (!TryResolveWorkflowTarget(workspace, out var state, out var runner, out var error)) return error!;
        var clean = name.Trim();
        if (clean.Length == 0) return SuperagentOutcome.Fail("WORKFLOW_BAD_ARGS", "脚本名不能为空");
        try
        {
            var result = runner.CreateIn(clean, string.IsNullOrWhiteSpace(storage) ? "auto" : storage.Trim());
            if (ReferenceEquals(state, _state)) RefreshWorkflows();
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = clean,
                ["storage"] = result.Storage,
                ["workflowId"] = result.WorkflowId,
            });
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("WORKFLOW_CREATE_FAILED", ex.Message);
        }
    }

    SuperagentOutcome ISuperagentCommandHost.WorkflowImport(string? workspace, string path)
    {
        if (!TryResolveWorkflowTarget(workspace, out var state, out var runner, out var error)) return error!;
        if (string.IsNullOrWhiteSpace(path)) return SuperagentOutcome.Fail("WORKFLOW_BAD_ARGS", "path 不能为空");
        if (!System.IO.File.Exists(path)) return SuperagentOutcome.Fail("WORKFLOW_FILE_NOT_FOUND", "文件不存在：" + path);
        // 免费域没有审批卡：只允许导入已注册工作区内的脚本，避免模型把任意磁盘文件引入库并运行。
        if (!IsInsideRegisteredWorkspace(path))
            return SuperagentOutcome.Fail("WORKFLOW_PATH_NOT_ALLOWED",
                "只允许导入已注册工作区内的脚本：" + path);
        try
        {
            var result = runner.Import(path);
            if (ReferenceEquals(state, _state)) RefreshWorkflows();
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = result.MetaName,
                ["path"] = path,
                ["workflowId"] = result.WorkflowId,
            });
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("WORKFLOW_IMPORT_FAILED", ex.Message);
        }
    }

    /// <summary>导入边界：已注册工作区（当前 / 会话列表 / 驻留）之下的文件才允许。</summary>
    private bool IsInsideRegisteredWorkspace(string path)
    {
        string full;
        try
        {
            full = System.IO.Path.GetFullPath(path);
            // 符号链接按最终目标判定，避免工作区内的链接把外部脚本带进来。
            if (System.IO.File.GetAttributes(full).HasFlag(System.IO.FileAttributes.ReparsePoint) &&
                System.IO.File.ResolveLinkTarget(full, true)?.FullName is { } target)
                full = target;
            full = full.TrimEnd('\\', '/');
        }
        catch (Exception) { return false; }

        static bool Under(string candidate, string root)
        {
            var normalized = (WorkspaceLauncher.Normalize(root) ?? "").TrimEnd('\\', '/');
            if (normalized.Length == 0) return false;
            return string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(normalized + System.IO.Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(normalized + System.IO.Path.AltDirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }

        if (Under(full, _state.Cwd)) return true;
        foreach (var row in Workspaces)
            if (!string.IsNullOrWhiteSpace(row.Path) && Under(full, row.Path)) return true;
        if (Host is { } host)
            foreach (var root in host.Residents.Keys)
                if (Under(full, root)) return true;
        return false;
    }

    SuperagentOutcome ISuperagentCommandHost.WorkflowExport(string? workspace, string name)
    {
        if (!TryResolveWorkflowTarget(workspace, out _, out var runner, out var error)) return error!;
        if (ResolveWorkflowId(runner, name) is not { } id)
            return SuperagentOutcome.Fail("WORKFLOW_NOT_FOUND", "没有匹配该名称的脚本：" + name);
        try
        {
            var path = runner.Export(id);
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = name,
                ["path"] = path,
            });
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("WORKFLOW_EXPORT_FAILED", ex.Message);
        }
    }

    SuperagentOutcome ISuperagentCommandHost.WorkflowRename(
        string? workspace, string name, string newName)
    {
        if (!TryResolveWorkflowTarget(workspace, out var state, out var runner, out var error)) return error!;
        if (ResolveWorkflowId(runner, name) is not { } id)
            return SuperagentOutcome.Fail("WORKFLOW_NOT_FOUND", "没有匹配该名称的脚本：" + name);
        var clean = newName.Trim();
        if (clean.Length == 0) return SuperagentOutcome.Fail("WORKFLOW_BAD_ARGS", "新脚本名不能为空");
        try
        {
            runner.Rename(id, name, clean);
            if (ReferenceEquals(state, _state)) RefreshWorkflows();
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["from"] = name,
                ["to"] = clean,
            });
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("WORKFLOW_RENAME_FAILED", ex.Message);
        }
    }

    SuperagentOutcome ISuperagentCommandHost.WorkflowDelete(string? workspace, string name)
    {
        if (!TryResolveWorkflowTarget(workspace, out var state, out var runner, out var error)) return error!;
        if (ResolveWorkflowId(runner, name) is not { } id)
            return SuperagentOutcome.Fail("WORKFLOW_NOT_FOUND", "没有匹配该名称的脚本：" + name);
        try
        {
            runner.Delete(id);
            if (ReferenceEquals(state, _state)) RefreshWorkflows();
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = name,
                ["deleted"] = true,
            });
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("WORKFLOW_DELETE_FAILED", ex.Message);
        }
    }

    SuperagentOutcome ISuperagentCommandHost.WorkflowValidate(string? workspace, string name, bool deep)
    {
        if (!TryResolveWorkflowTarget(workspace, out _, out var runner, out var error)) return error!;
        if (ResolveWorkflowId(runner, name) is not { } id)
            return SuperagentOutcome.Fail("WORKFLOW_NOT_FOUND", "没有匹配该名称的脚本：" + name);
        try
        {
            var diagnostics = runner.Validate(id, deep);
            return diagnostics.Ok
                ? SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = diagnostics.Name ?? name,
                    ["description"] = diagnostics.Description,
                    ["valid"] = true,
                })
                : SuperagentOutcome.Fail("WORKFLOW_INVALID", diagnostics.Error ?? "脚本校验失败");
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("WORKFLOW_VALIDATE_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// 工作流命令的目标：显式工作区按路径取（必要时建驻留状态与后台运行时），省略时用当前工作区；
    /// 全程不切当前视图。运行时不可用时返回 false 并给出错误。
    /// </summary>
    private bool TryResolveWorkflowTarget(string? workspace,
        out WorkspaceState state, out WorkflowRunner runner, out SuperagentOutcome? error)
    {
        state = _state;
        error = null;
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            var path = ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
            if (path is null)
            {
                error = SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
                runner = null!;
                return false;
            }
            if (WorkspaceStateFor(path, create: true) is not { } target)
            {
                error = SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不可进入：" + workspace);
                runner = null!;
                return false;
            }
            state = target;
        }
        if (EnsureWorkspaceRuntime(state) is not { } runtime)
        {
            error = SuperagentOutcome.Fail("WORKSPACE_RUNTIME_UNAVAILABLE",
                "工作区运行时不可用：" + WorkspaceLauncher.DisplayName(state.Cwd));
            runner = null!;
            return false;
        }
        runner = runtime.Workflows;
        return true;
    }

    private static string? ResolveWorkflowId(WorkflowRunner runner, string name)
    {
        var clean = name.Trim();
        if (clean.Length == 0) return null;
        var entry = runner.Catalog().FirstOrDefault(candidate =>
            string.Equals(candidate.Stem, clean, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.ScriptFile, clean, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;
        try { return runner.Select(entry.Stem).WorkflowId; }
        catch (Exception) { return null; }
    }

    // ───────────────────────────── TODO ─────────────────────────────

    SuperagentOutcome ISuperagentCommandHost.TodoGet(string workspace, string id)
    {
        if (ResolveTodoStore(workspace) is not { } store)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        return SuperagentTodoDetail.Get(store, id, TodoPolicy.Read().MaxBodyBytes);
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.TodoCompleteAsync(string workspace, string id,
        string? summary, CancellationToken ct)
    {
        if (((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace) is not { } path)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var outcome = await SuperagentTodoDetail.CompleteAsync(TodoStoreForWorkspace(path), path, id, summary,
            TodoPolicy.Read, line => AddLog(line, "todo"), ct).ConfigureAwait(true);
        if (outcome.Error is null)
        {
            // Super 的完成动作是唯一落 Done 的确认路径：日志写明验证来源与依据。
            AddLog($"Super agent 验证通过并完成 TODO {id}（工作区 {path}）", "superagent");
            AddAction($"Completed TODO {id}", "todo", "Super agent verification passed");
        }
        // 队列由命令面直接写盘，调度器与 TODO 页需要一次外部变更通知。
        TodoAutopilotForWorkspace(path)?.NotifyExternalChange();
        _state.TodoPage?.MarkDirty();
        return outcome;
    }

    SuperagentOutcome ISuperagentCommandHost.TodoEdit(string workspace, string id, string? title,
        string? body, string? acceptance, string? checksJson, int? order)
    {
        if (ResolveTodoStore(workspace) is not { } store)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (store.Get(id) is not { } item)
            return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? item.Title : title.Trim();
        var cleanBody = body ?? item.Body;
        if (cleanTitle.Length == 0 && cleanBody.Trim().Length == 0)
            return SuperagentOutcome.Fail("TODO_BAD_ARGS", "标题与正文至少一项非空");
        IReadOnlyList<TodoCheck>? checks = null;
        if (!string.IsNullOrWhiteSpace(checksJson))
        {
            if (!SuperagentChecks.TryParse(checksJson, out var parsed, out var error))
                return SuperagentOutcome.Fail("TODO_BAD_ARGS", error ?? "checksJson 无效");
            checks = parsed;
        }
        if (!store.UpdateTodo(id, changed =>
            {
                changed.Title = cleanTitle;
                changed.Body = cleanBody;
                if (acceptance is not null)
                    changed.Acceptance = string.IsNullOrWhiteSpace(acceptance) ? null : acceptance.Trim();
                if (checks is not null) changed.Checks = [.. checks.Select(check => check.Clone())];
                if (order is { } position) changed.Order = Math.Max(0, position);
            }, out var updateError))
            return SuperagentOutcome.Fail("TODO_WRITE_FAILED", updateError ?? "写入失败");
        return SuperagentOutcome.Ok(TodoJson(store.Get(id)!));
    }

    SuperagentOutcome ISuperagentCommandHost.TodoDelete(string workspace, string id)
    {
        if (ResolveTodoStore(workspace) is not { } store)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (store.Get(id) is null) return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);
        if (!store.DeleteTodo(id, out var error))
            return SuperagentOutcome.Fail("TODO_WRITE_FAILED", error ?? "删除失败");
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject { ["id"] = id, ["deleted"] = true });
    }

    SuperagentOutcome ISuperagentCommandHost.TodoPause(string workspace, string id, string? reason)
    {
        if (ResolveTodoStore(workspace) is not { } store)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (store.Get(id) is null) return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);
        if (!store.Pause(id, string.IsNullOrWhiteSpace(reason) ? "Paused by the Super agent" : reason.Trim()))
            return SuperagentOutcome.Fail("TODO_WRITE_FAILED", "暂停失败");
        return SuperagentOutcome.Ok(TodoJson(store.Get(id)!));
    }

    SuperagentOutcome ISuperagentCommandHost.TodoResume(string workspace, string id)
    {
        if (ResolveTodoStore(workspace) is not { } store)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (store.Get(id) is null) return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);
        if (!store.Requeue(id, out var error))
            return SuperagentOutcome.Fail("TODO_WRITE_FAILED", error ?? "恢复失败");
        return SuperagentOutcome.Ok(TodoJson(store.Get(id)!));
    }

    SuperagentOutcome ISuperagentCommandHost.TodoCancel(string workspace, string id)
    {
        if (ResolveTodoStore(workspace) is not { } store)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        if (store.Get(id) is null) return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不存在：" + id);
        if (!store.Cancel(id))
            return SuperagentOutcome.Fail("TODO_WRITE_FAILED", "取消失败");
        return SuperagentOutcome.Ok(TodoJson(store.Get(id)!));
    }

    SuperagentOutcome ISuperagentCommandHost.TodoMove(string workspace, string id, string direction, int steps)
    {
        if (ResolveTodoStore(workspace) is not { } store)
            return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        var delta = string.Equals(direction, "up", StringComparison.OrdinalIgnoreCase) ? -1
            : string.Equals(direction, "down", StringComparison.OrdinalIgnoreCase) ? 1
            : 0;
        if (delta == 0) return SuperagentOutcome.Fail("TODO_BAD_ARGS", "direction 只能是 up / down");
        var items = store.Load().Items
            .Where(item => item.Status is TodoStatus.Pending or TodoStatus.Paused)
            .OrderBy(item => item.Order).ThenBy(item => item.CreatedAt).ToList();
        var index = items.FindIndex(item => item.Id == id);
        if (index < 0) return SuperagentOutcome.Fail("TODO_UNKNOWN_ID", "TODO 不在可排序队列中：" + id);
        var target = Math.Clamp(index + delta * Math.Max(1, steps), 0, items.Count - 1);
        if (target == index) return SuperagentOutcome.Ok(TodoJson(items[index]));
        for (var i = 0; i < items.Count; i++) items[i].Order = i;
        (items[index].Order, items[target].Order) = (items[target].Order, items[index].Order);
        var moved = items[index];
        var neighbour = items[target];
        string? error = null;
        if (!store.UpdateTodo(moved.Id, item => item.Order = moved.Order, out error) ||
            !store.UpdateTodo(neighbour.Id, item => item.Order = neighbour.Order, out error))
            return SuperagentOutcome.Fail("TODO_WRITE_FAILED", error ?? "顺序写入失败");
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = id,
            ["order"] = moved.Order,
            ["moved"] = true,
        });
    }

    SuperagentOutcome ISuperagentCommandHost.TodoOpen(string? workspace)
    {
        // TODO 页是窗口级聚合视图：显式工作区只用于校验与回执，页面列出所有工作区的条目，不切工作区。
        var path = _state.Cwd;
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            if (((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace) is not { } resolved)
                return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
            path = resolved;
        }
        ShowMainPanel(MainPanel.Todo);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["workspace"] = path,
            ["opened"] = true,
        });
    }

    private TodoStore? ResolveTodoStore(string workspace)
    {
        if (((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace) is not { } path) return null;
        return TodoStoreForWorkspace(path);
    }

    private static System.Text.Json.Nodes.JsonObject TodoJson(TodoItem item) => new()
    {
        ["id"] = item.Id,
        ["title"] = item.EffectiveTitle,
        ["status"] = item.Status.ToString().ToLowerInvariant(),
        ["order"] = item.Order,
        ["updatedAt"] = item.UpdatedAt.ToString("O"),
    };

    // ───────────────────────────── 聊天 ─────────────────────────────

    SuperagentOutcome ISuperagentCommandHost.ChatEdit(string? text, string? target)
    {
        if (LastTranscriptRow(target, user: true) is not UserRow row)
            return SuperagentOutcome.Fail("CHAT_NO_MESSAGE", "当前会话没有用户消息");
        if (!string.IsNullOrWhiteSpace(text))
        {
            InputText = text;
            ComposerFocusRequested?.Invoke();
            ShowToast("Loaded into the input; edit and send");
        }
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["text"] = row.Text,
            ["applied"] = !string.IsNullOrWhiteSpace(text),
        });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.ChatReplayAsync()
    {
        if (LastTranscriptRow("user", user: true) is not UserRow row || string.IsNullOrWhiteSpace(row.Text))
            return SuperagentOutcome.Fail("CHAT_NO_MESSAGE", "当前会话没有可重放的用户消息");
        var sent = await SendTextAsync(row.Text).ConfigureAwait(true);
        return sent
            ? SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["text"] = row.Text,
                ["sent"] = true,
            })
            : SuperagentOutcome.Fail("CHAT_SEND_FAILED", "消息没有发出：会话忙碌 / 模型未配置 / 目标不可发送");
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.ChatCopyAsync(string? target)
    {
        var assistant = !string.Equals(target, "user", StringComparison.OrdinalIgnoreCase);
        string? text;
        if (string.Equals(target, "tool", StringComparison.OrdinalIgnoreCase))
        {
            var tool = _activeSession?.Rows.OfType<ToolRow>().LastOrDefault();
            text = tool is null ? null : await tool.ReadFullOutputAsync().ConfigureAwait(true);
        }
        else
        {
            text = assistant
                ? LastTranscriptRow("assistant", user: false) is AssistantRow assistantRow ? assistantRow.Text : null
                : LastTranscriptRow("user", user: true) is UserRow userRow ? userRow.Text : null;
        }
        if (string.IsNullOrWhiteSpace(text))
            return SuperagentOutcome.Fail("CHAT_NO_MESSAGE", "当前会话没有可复制的消息");
        // 与菜单复制同一条重试链路：剪贴板被占用时返回失败，不向模型报假成功。
        var copied = await UiDefaults.CopyPaste.TrySetTextAsync(text).ConfigureAwait(true);
        ShowToast(copied ? "Copied to clipboard" : "Copy failed: the clipboard is busy, try again later");
        return copied
            ? SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["text"] = text,
                ["copied"] = true,
            })
            : SuperagentOutcome.Fail("COPY_FAILED", "剪贴板写入失败（可能被其它进程占用）");
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.ChatKeepAsync()
    {
        if (_changes.Entries.Count == 0)
            return SuperagentOutcome.Fail("CHAT_NO_CHANGE", "当前会话没有未决变更");
        await KeepAllAsync().ConfigureAwait(true);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject { ["kept"] = true });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.ChatUndoAsync()
    {
        if (_changes.Entries.Count == 0)
            return SuperagentOutcome.Fail("CHAT_NO_CHANGE", "当前会话没有未决变更");
        await UndoAllAsync().ConfigureAwait(true);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject { ["undone"] = true });
    }

    SuperagentOutcome ISuperagentCommandHost.ChatDiff(string? file)
    {
        var entry = string.IsNullOrWhiteSpace(file)
            ? _changes.Entries.FirstOrDefault()
            : _changes.Entries.FirstOrDefault(candidate =>
                string.Equals(candidate.Path, file, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return SuperagentOutcome.Fail("CHAT_NO_CHANGE", "当前会话没有未决变更");
        ShowDiff(entry);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["path"] = entry.Path,
            ["opened"] = true,
        });
    }

    SuperagentOutcome ISuperagentCommandHost.ChatAcceptHunk(string? file, int? index)
    {
        if (FindChangeEntry(file) is not { } entry)
            return SuperagentOutcome.Fail("CHAT_NO_CHANGE", "当前会话没有未决变更");
        if (index is { } position)
        {
            var hunks = entry.Hunks;
            if (position < 0 || position >= hunks.Count)
                return SuperagentOutcome.Fail("CHAT_BAD_HUNK", $"hunk 序号越界（0..{hunks.Count - 1}）");
            hunks[position].IsAccepted = true;
            return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["file"] = entry.Path,
                ["index"] = position,
                ["accepted"] = 1,
            });
        }
        foreach (var hunk in entry.Hunks) hunk.IsAccepted = true;
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["file"] = entry.Path,
            ["accepted"] = entry.Hunks.Count,
        });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.ChatRejectHunkAsync(string? file, int? index)
    {
        if (FindChangeEntry(file) is not { } entry)
            return SuperagentOutcome.Fail("CHAT_NO_CHANGE", "当前会话没有未决变更");
        var hunks = entry.Hunks.ToList();
        if (index is { } position)
        {
            if (position < 0 || position >= hunks.Count)
                return SuperagentOutcome.Fail("CHAT_BAD_HUNK", $"hunk 序号越界（0..{hunks.Count - 1}）");
            hunks = [hunks[position]];
        }
        if (hunks.Count == 0)
            return SuperagentOutcome.Fail("CHAT_NO_CHANGE", "该变更没有可拒绝的 hunk");
        var current = entry;
        var reverted = 0;
        foreach (var hunk in hunks)
        {
            var fresh = await _changes.RevertHunkAsync(current, hunk).ConfigureAwait(true);
            if (fresh is null) continue;
            current = fresh;
            reverted++;
            if (!ReferenceEquals(fresh, entry)) SelectedDiffFile = fresh;
        }
        OnPropertyChanged(nameof(ChangeTitle));
        OnPropertyChanged(nameof(HasChanges));
        return reverted == 0
            ? SuperagentOutcome.Fail("CHAT_REVERT_FAILED", "hunk 没有撤回成功")
            : SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
            {
                ["file"] = current.Path,
                ["reverted"] = reverted,
            });
    }

    SuperagentOutcome ISuperagentCommandHost.ChatClearSelection()
    {
        TranscriptSelectionClearRequested?.Invoke();
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject { ["cleared"] = true });
    }

    SuperagentOutcome ISuperagentCommandHost.TodoSetAutopilot(bool enabled)
    {
        try
        {
            if (!TodoPolicy.Save(TodoPolicy.Read() with { Enabled = enabled }))
                return SuperagentOutcome.Fail("TODO_WRITE_FAILED", "agents.json 写入失败（可能已损坏隔离或写锁超时）");
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("TODO_WRITE_FAILED", ex.Message);
        }
        // 关闭时只改配置：调度循环留在原处，下一拍照 Disabled 让位；开启时确保循环已启动。
        if (enabled) _ = Task.Run(() => _state.Runtime?.Autopilot?.Start());
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject { ["enabled"] = enabled });
    }

    SuperagentOutcome ISuperagentCommandHost.AutomationRefresh()
    {
        AutomationService.ReloadFromDisk();
        if (AutomationPage is { } page) page.RefreshCommand.Execute(null);
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["jobs"] = AutomationService.AllJobs.Count,
        });
    }

    async Task<SuperagentOutcome> ISuperagentCommandHost.SessionSearchAsync(string query, string? workspace, int limit)
    {
        var needle = (query ?? "").Trim();
        if (needle.Length < 2)
            return SuperagentOutcome.Fail("SESSION_SEARCH_BAD_ARGS", "query 至少 2 个字符");
        var count = Math.Clamp(limit, 1, 50);
        string? only = null;
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            only = ((ISuperagentToolHost)this).SuperagentResolveWorkspace(workspace);
            if (only is null) return SuperagentOutcome.Fail("WORKSPACE_NOT_FOUND", "工作区不存在：" + workspace);
        }
        var roots = new List<(string Path, string Name)>();
        if (only is null)
        {
            roots.Add((_state.Cwd, WorkspaceLauncher.DisplayName(_state.Cwd)));
            foreach (var entry in WorkspaceLauncher.List())
            {
                if (string.Equals(entry.Path, _state.Cwd, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Directory.Exists(entry.Path)) continue;
                roots.Add((entry.Path, WorkspaceLauncher.DisplayName(entry.Path)));
                if (roots.Count >= 8) break;
            }
        }
        else
        {
            roots.Add((only, WorkspaceLauncher.DisplayName(only)));
        }

        List<SuperagentSessionHit> hits;
        try
        {
            hits = await Task.Run(() => SearchSessionRoots(roots, needle, count)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            return SuperagentOutcome.Fail("SESSION_SEARCH_FAILED", ex.Message);
        }
        var array = new System.Text.Json.Nodes.JsonArray();
        foreach (var hit in hits)
        {
            array.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["workspace"] = hit.Workspace,
                ["workspaceLabel"] = hit.WorkspaceLabel,
                ["sessionId"] = hit.SessionId,
                ["title"] = hit.Title,
                ["updatedAt"] = hit.UpdatedAt,
            });
        }
        return SuperagentOutcome.Ok(new System.Text.Json.Nodes.JsonObject
        {
            ["query"] = needle,
            ["hits"] = array,
        });
    }

    private static List<SuperagentSessionHit> SearchSessionRoots(
        IReadOnlyList<(string Path, string Name)> roots, string needle, int limit)
    {
        var hits = new List<SuperagentSessionHit>();
        foreach (var (path, name) in roots)
        {
            // 每个工作区只看第一页（100 条），避免为一次搜索把整盘摘要扫一遍。
            foreach (var session in SessionDiscovery.ListSessions(path, null).Sessions)
            {
                var title = string.IsNullOrWhiteSpace(session.Title) ? "(未命名会话)" : session.Title!;
                if (title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0 &&
                    session.SessionId.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                hits.Add(new SuperagentSessionHit(path, name, session.SessionId, title,
                    session.UpdatedAt ?? session.CreatedAt));
                if (hits.Count >= limit) return hits;
            }
        }
        return hits;
    }

    private ChangeEntry? FindChangeEntry(string? file) =>
        string.IsNullOrWhiteSpace(file)
            ? _changes.Entries.FirstOrDefault()
            : _changes.Entries.FirstOrDefault(candidate =>
                string.Equals(candidate.Path, file, StringComparison.OrdinalIgnoreCase));

    private TranscriptRow? LastTranscriptRow(string? target, bool user)
    {
        var runtime = _activeSession;
        if (runtime is null) return null;
        var wantUser = user || string.Equals(target, "user", StringComparison.OrdinalIgnoreCase);
        for (var i = runtime.Rows.Count - 1; i >= 0; i--)
        {
            var row = runtime.Rows[i];
            if (wantUser && row is UserRow) return row;
            if (!wantUser && row is AssistantRow) return row;
        }
        return null;
    }
}
