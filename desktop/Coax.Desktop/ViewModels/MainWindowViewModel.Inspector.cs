using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Acp;
using ChatACP.WorkerServer.Core.Text;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;
using Coax.Acp;
using Coax.Desktop.Messages;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.Services.Orchestrator;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace Coax.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    // ───────────────────── Inspector（nx `#ins-root` / `.ins-*`） ────────────────────

    private bool _runtimeProjectionQueued;

    /// <summary>
    /// 切到某块工作区后按它的运行时重建窗口级投影（worker 池 / workflow 目录 / 检查器通道）。
    /// 这些集合挂在窗口上，数据源却是按工作区建的运行时；离开期间另一块工作区的列表占着它们，
    /// 而离开期间的变化都被 <c>ReferenceEquals(state, _state)</c> 挡掉了，切回来必须补一次。
    /// 排到本帧之后：workflow 目录要扫 global / workspace 两个根，不能加在切换关键路径上。
    /// </summary>
    private void QueueWorkspaceRuntimeProjection()
    {
        if (_runtimeProjectionQueued) return;
        _runtimeProjectionQueued = true;
        var state = _state;
        _ui.Post(() =>
        {
            _runtimeProjectionQueued = false;
            // 期间又切走了：由后一次负责，按当前状态重建会把别的运行时投到这块工作区上。
            if (!ReferenceEquals(state, _state)) return;
            if (_state.Runtime is null)
            {
                // 空工作区还没建运行时：收起上一块工作区的列表，不留可点的旧条目。
                ClearWorkspaceRuntimeProjection();
                return;
            }
            RefreshWorkers();
            Inspector.RefreshChannels();
            // workflow 目录要扫 global / workspace 两个根：再退一档到空闲，连 Background 的回调
            //（切工作区的 idle 标记也在这一档）都不占。
            _ui.Post(RefreshWorkflows, UiDispatchPriority.ContextIdle);
        }, UiDispatchPriority.Background);
    }

    /// <summary>
    /// 空工作区（运行时未建）的投影空态。这里不碰 <c>_workers</c> / <c>_workflows</c> / <c>_mcp</c>：
    /// 那几条属性是懒建运行时的入口，切进空工作区不该顺手起监听。
    /// </summary>
    private void ClearWorkspaceRuntimeProjection()
    {
        _workerTotal = 0;
        _workflowTotal = 0;
        Workers.Clear();
        Workflows.Clear();
        Spectators.Clear();
        // 空工作区没有通道行可点：上一块工作区的报文桶一并丢掉（归档文件仍在盘上）。
        Inspector.Reset();
        WciHits.Clear();
        // 选中项置空会顺带清掉会话标签 / 转录 / 编排下拉（它们在选中项为空时提前返回）。
        SelectedWorker = null;
        SelectedWorkflow = null;
        OnPropertyChanged(nameof(WorkerSummaryText));
        OnPropertyChanged(nameof(WorkerSectionCount));
        OnPropertyChanged(nameof(HasWorkers));
        OnPropertyChanged(nameof(WorkerEmptyText));
        OnPropertyChanged(nameof(WorkflowSectionCount));
        OnPropertyChanged(nameof(HasWorkflows));
        OnPropertyChanged(nameof(WorkflowEmptyText));
    }

    [RelayCommand]
    private void RefreshWorkflows()
    {
        var selectedId = SelectedWorkflow?.Id;
        // 引擎的 List() 是「单活动项 0～1 条」语义（WorkflowEngine.List 注释：当前编辑器 active），
        // 拿它当列表源头永远是空。库内全部脚本走 Catalog()（扫描 global / workspace 两个根目录）。
        var engines = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var known in Workflows) engines[known.Id] = known.EngineId;
        var catalog = _workflows.Catalog().ToList();
        _workflowTotal = catalog.Count;
        var filter = WorkerFilter.Trim();
        Workflows.Clear();
        foreach (var entry in catalog)
        {
            if (filter.Length > 0 && !FilterHit(filter, entry.Stem, entry.ScriptFile, entry.Storage)) continue;
            engines.TryGetValue(entry.ScriptFile, out var engineId);
            var run = engineId is null ? null : _workflows.Run(engineId);
            Workflows.Add(new WorkflowRow(entry.ScriptFile, entry.Stem, entry.Storage ?? "global",
                run?.Status ?? "idle", run?.LastError ?? "",
                run?.ReportPath ?? "") { EngineId = engineId });
        }
        if (selectedId is not null) SelectedWorkflow = Workflows.FirstOrDefault(w => w.Id == selectedId);
        // 左导航已经列出全部脚本，右栏默认停在 worker 会话（与参考一致）：不再自动选中第一条，
        // 点某条 workflow 才切到脚本编辑器（`SelectWorkflow` 会置 WorkflowMainMode）。
        if (SelectedWorkflow is not null) RefreshWorkflowRun();
        AutomationText = DescribeAutomation();
        OnPropertyChanged(nameof(WorkflowSectionCount));
        OnPropertyChanged(nameof(HasWorkflows));
        OnPropertyChanged(nameof(WorkflowEmptyText));
        RebuildSnapshot();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorkflow))]
    private async Task RunWorkflowAsync()
    {
        if (SelectedWorkflow is null) return;
        // workflow 会拉起 agent：先确保宿主工具桥 / MCP 已在本工作区绑好端口。
        EnsureServicesStarted();
        WorkflowStatusText = "运行中…";
        // 还没建过活动槽（用户没点过脚本）时先 Select：run_workflow 按 workflowId 命中库内脚本，
        // 脚本文件引用（`storage:stem`）会落到 preset 分支而找不到。
        var engineId = SelectedWorkflow.EngineId;
        if (string.IsNullOrEmpty(engineId))
        {
            try
            {
                engineId = _workflows.Select(SelectedWorkflow.Name).WorkflowId;
            }
            catch (Exception ex)
            {
                WorkflowStatusText = "选中失败：" + ex.Message;
                AddLog($"workflow {SelectedWorkflow.Id} 选中失败：{ex.Message}", "workflow");
                return;
            }
            foreach (var row in Workflows)
            {
                if (row.Id == SelectedWorkflow.Id) row.EngineId = engineId;
            }
        }
        var id = string.IsNullOrEmpty(engineId) ? SelectedWorkflow.Id : engineId!;
        WorkflowStatusText = "运行中…";
        var result = await _workflows.RunAsync(id, string.IsNullOrWhiteSpace(WorkflowInput) ? null : WorkflowInput, false);
        WorkflowStatusText = result["error"] is not null
            ? "失败：" + (Json.StrOf(result, "message") ?? "未知")
            : $"状态={Json.StrOf(result, "status")} · 报告={Json.StrOf(result, "reportPath") ?? "-"}";
        AddAction($"workflow {id} {WorkflowStatusText}", "workflow", $"workflow {id} 已运行");
        RefreshWorkflows();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorkflow))]
    private async Task WaitWorkflowAsync()
    {
        if (SelectedWorkflow is null) return;
        var result = await _workflows.WaitAsync(SelectedWorkflow.Id, 30_000);
        WorkflowStatusText = $"状态={Json.StrOf(result, "status")}";
        RefreshWorkflows();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedWorkflow))]
    private void StopWorkflow()
    {
        if (SelectedWorkflow is null) return;
        _workflows.Stop(SelectedWorkflow.Id);
        WorkflowStatusText = "已请求停止";
        AddAction($"workflow {SelectedWorkflow.Id} 已停止", "workflow", "workflow 已请求停止");
        RefreshWorkflows();
    }

    private bool HasSelectedWorkflow() => SelectedWorkflow is not null;

    [RelayCommand]
    private void SaveWorkflowScript()
    {
        if (SelectedWorkflow is null) return;
        var result = _workflows.UpdateScript(SelectedWorkflow.Id, WorkflowScriptText);
        var diag = result.Diagnostics;
        var saveText = diag is null
            ? $"workflow {SelectedWorkflow.Id} 脚本已保存"
            : $"workflow {SelectedWorkflow.Id} 脚本已保存 · 校验={(diag.Ok ? "通过" : "失败：" + diag.Error)}";
        AddAction(saveText, "workflow",
            diag is null ? "脚本已保存" : diag.Ok ? "脚本已保存 · 校验通过" : "脚本已保存 · 校验失败");
        RefreshWorkflows();
    }

    /// <summary>取（必要时建立）选中脚本的引擎槽 id：库动词都以引擎 workflowId 为入参。</summary>
    private string? EnsureWorkflowEngineId()
    {
        var row = SelectedWorkflow;
        if (row is null) return null;
        if (!string.IsNullOrEmpty(row.EngineId)) return row.EngineId;
        try
        {
            var selected = _workflows.Select(row.Name);
            row.EngineId = selected.WorkflowId;
            return selected.WorkflowId;
        }
        catch (Exception ex)
        {
            WorkflowStatusText = "选中失败：" + ex.Message;
            return null;
        }
    }

    private string WorkflowNameOrSelection() =>
        WorkflowNameInput.Trim().Length > 0 ? WorkflowNameInput.Trim() : SelectedWorkflow?.Name ?? "";

    [RelayCommand]
    private void CreateWorkflow()
    {
        var name = WorkflowNameOrSelection();
        if (name.Length == 0) { WorkflowStatusText = "请先填脚本名"; return; }
        try
        {
            var result = _workflows.CreateIn(name, WorkflowStorageInput);
            WorkflowStatusText = $"已新建 {name}（{result.Storage ?? WorkflowStorageInput}）";
            AddAction($"workflow 新建 {name}", "workflow", "脚本已创建");
            RefreshWorkflows();
            SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == name) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "新建失败：" + ex.Message; }
    }

    [RelayCommand]
    private async Task ImportWorkflowAsync()
    {
        var path = WorkflowPathInput.Trim();
        if (path.Length == 0 && FilePicker is not null) path = await FilePicker() ?? "";
        if (path.Length == 0) { WorkflowStatusText = "请先选择 .rhai 文件"; return; }
        try
        {
            var result = _workflows.Import(path);
            WorkflowStatusText = $"已导入 {path}";
            AddAction($"workflow 导入 {path}", "workflow", "脚本已导入库");
            RefreshWorkflows();
            if (result.MetaName is { Length: > 0 } stem)
                SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == stem) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "导入失败：" + ex.Message; }
    }

    [RelayCommand]
    private void ExportWorkflow()
    {
        var id = EnsureWorkflowEngineId();
        if (id is null) return;
        try
        {
            var path = _workflows.Export(id);
            WorkflowStatusText = "已导出：" + path;
            AddLog($"workflow {SelectedWorkflow?.Name} 导出：{path}", "workflow");
        }
        catch (Exception ex) { WorkflowStatusText = "导出失败：" + ex.Message; }
    }

    [RelayCommand]
    private void SaveAsWorkflow()
    {
        var id = EnsureWorkflowEngineId();
        if (id is null) return;
        var name = WorkflowNameOrSelection();
        if (name.Length == 0) { WorkflowStatusText = "请先填新脚本名"; return; }
        try
        {
            var result = _workflows.SaveAs(id, name);
            WorkflowStatusText = $"已另存为 {name}";
            AddAction($"workflow 另存为 {name}", "workflow", "脚本副本已建立");
            RefreshWorkflows();
            if (result.MetaName is { Length: > 0 } stem)
                SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == stem) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "另存为失败：" + ex.Message; }
    }

    [RelayCommand]
    private void RenameWorkflow()
    {
        var row = SelectedWorkflow;
        var id = EnsureWorkflowEngineId();
        if (row is null || id is null) return;
        var newName = WorkflowNameInput.Trim();
        if (newName.Length == 0) { WorkflowStatusText = "请先填新脚本名"; return; }
        try
        {
            _workflows.Rename(id, row.Name, newName);
            WorkflowStatusText = $"已重命名 {row.Name} → {newName}";
            AddAction($"workflow 重命名 {row.Name} → {newName}", "workflow", "脚本已重命名");
            RefreshWorkflows();
            SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == newName) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "重命名失败：" + ex.Message; }
    }

    /// <summary>在 workspace 与 global 两库之间移动（storage 值直接来自下拉）。</summary>
    [RelayCommand]
    private void MoveWorkflow()
    {
        var row = SelectedWorkflow;
        var id = EnsureWorkflowEngineId();
        if (row is null || id is null) return;
        var target = WorkflowStorageInput;
        if (string.Equals(row.Storage, target, StringComparison.OrdinalIgnoreCase))
        {
            WorkflowStatusText = $"脚本已在 {target}";
            return;
        }
        try
        {
            _workflows.MoveTo(id, target);
            WorkflowStatusText = $"已移动到 {target}";
            AddAction($"workflow {row.Name} 移动到 {target}", "workflow", "脚本已移动");
            RefreshWorkflows();
            SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name == row.Name) ?? SelectedWorkflow;
        }
        catch (Exception ex) { WorkflowStatusText = "移动失败：" + ex.Message; }
    }

    [RelayCommand]
    private void RevealWorkflow()
    {
        var id = EnsureWorkflowEngineId();
        if (id is null) return;
        try
        {
            var (path, shown) = _workflows.Reveal(id);
            WorkflowStatusText = shown ? "已在资源管理器中定位：" + path : "脚本路径：" + path;
        }
        catch (Exception ex) { WorkflowStatusText = "定位失败：" + ex.Message; }
    }

    [RelayCommand]
    private void DeleteWorkflow()
    {
        var row = SelectedWorkflow;
        var id = EnsureWorkflowEngineId();
        if (row is null || id is null) return;
        try
        {
            _workflows.Delete(id);
            WorkflowStatusText = $"已删除 {row.Name}";
            AddAction($"workflow 删除 {row.Name}", "workflow", "脚本已从库移除");
            SelectedWorkflow = null;
            RefreshWorkflows();
        }
        catch (Exception ex) { WorkflowStatusText = "删除失败：" + ex.Message; }
    }

    [RelayCommand]
    private void ValidateWorkflow()
    {
        if (SelectedWorkflow is null) return;
        var diag = _workflows.Validate(SelectedWorkflow.Id);
        AddLog($"workflow {SelectedWorkflow.Id} 校验={(diag.Ok ? "通过" : "失败：" + diag.Error)}", "workflow");
    }

    [RelayCommand]
    private void WciSearch()
    {
        if (string.IsNullOrWhiteSpace(WciQuery)) return;
        var result = _wci.Discover(WciQuery, 10);
        WciHits.Clear();
        _state.WciHits.Clear();
        if (Json.Arr(result["items"]) is { } items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                var symbols = Json.Arr(item["symbols"]) is { } arr
                    ? string.Join(", ", arr.Take(5).Select(s => Json.Str(s) ?? "").Where(s => s.Length > 0))
                    : "";
                var hit = new WciHitRow(Json.StrOf(item, "path") ?? "", Json.IntOf(item, "score") ?? 0, symbols);
                WciHits.Add(hit);
                // 命中跟着工作区存：切走再切回来恢复的是本工作区的列表。
                _state.WciHits.Add(hit);
            }
        }
        WciStatusText = $"{WciHits.Count} 个命中 · 索引 {_wci.FileCount} 文件 / {_wci.SegmentCount} 作用域";
    }

    [RelayCommand]
    private void WciOutline()
    {
        var paths = WciHits.Count > 0
            ? WciHits.Take(6).Select(h => h.Path).ToArray()
            : (string.IsNullOrWhiteSpace(WciQuery) ? [] : [WciQuery]);
        if (paths.Length == 0) return;
        var result = _wci.Outline(paths, 20);
        WciExtractText = result.ToJsonString();
        WciStatusText = "outline → 右侧 JSON（segmentId 可直接用于 wci_extract）";
    }

    /// <summary>WCI symbols 视图：按符号名命中索引里的作用域。</summary>
    [RelayCommand]
    private void WciSymbols()
    {
        if (string.IsNullOrWhiteSpace(WciQuery)) return;
        var result = _wci.Symbols(WciQuery, 30);
        WciExtractText = result.ToJsonString();
        WciStatusText = $"symbols({WciQuery}) → {Json.Arr(result["items"])?.Count ?? 0} 个作用域";
    }

    /// <summary>WCI keywords 视图：对首个命中文件做标识符词频。</summary>
    [RelayCommand]
    private void WciKeywords()
    {
        var path = WciHits.FirstOrDefault()?.Path ?? WciQuery;
        if (string.IsNullOrWhiteSpace(path)) return;
        var result = _wci.Keywords(path, 30);
        WciExtractText = result.ToJsonString();
        WciStatusText = $"keywords({path}) → {Json.Arr(result["items"])?.Count ?? 0} 个关键词";
    }

    /// <summary>WCI stats：索引规模、落盘路径、共读图规模、摘要 LLM 配置。</summary>
    [RelayCommand]
    private void WciStats()
    {
        var result = _wci.Stats();
        WciExtractText = result.ToJsonString();
        WciStatusText = $"stats：{Json.IntOf(result, "files") ?? 0} 文件 / {Json.IntOf(result, "segments") ?? 0} 作用域 · " +
                        $"缓存={(Json.BoolOf(result, "loadedFromCache") == true ? "是" : "否")}";
    }

    /// <summary>WCI flush：只重扫 size/mtime 变化的文件并原子落盘。</summary>
    [RelayCommand]
    private void WciFlush()
    {
        var result = _wci.Flush();
        WciExtractText = result.ToJsonString();
        WciStatusText = $"flush：扫描 {Json.IntOf(result, "scanned") ?? 0} · 刷新 {Json.IntOf(result, "refreshed") ?? 0} · " +
                        $"移除 {Json.IntOf(result, "removed") ?? 0} · 落盘={(Json.BoolOf(result, "storeWritten") == true ? "成功" : "失败")}";
    }

    /// <summary>WCI clearCache：删掉落盘索引与共读图，内存索引在下次查询时重建。</summary>
    [RelayCommand]
    private void WciClearCache()
    {
        var result = _wci.ClearCache();
        WciExtractText = result.ToJsonString();
        var count = Json.Arr(result["removed"])?.Count ?? 0;
        WciStatusText = $"clearCache：删除 {count} 个索引文件；下次查询重建";
    }

    /// <summary>WCI seedIndex：强制重新读取落盘索引（元数据未变则零扫描复用）。</summary>
    [RelayCommand]
    private void WciSeedIndex()
    {
        var result = _wci.SeedIndex();
        WciExtractText = result.ToJsonString();
        WciStatusText = $"seedIndex：{(Json.BoolOf(result, "seeded") == true ? "命中落盘缓存" : "需要重建")} · " +
                        $"{Json.IntOf(result, "files") ?? 0} 文件 / {Json.IntOf(result, "segments") ?? 0} 作用域";
    }

    /// <summary>WCI related：静态邻居 + 历史共读图。</summary>
    [RelayCommand]
    private void WciRelated()
    {
        var paths = WciHits.Count > 0
            ? WciHits.Take(3).Select(h => h.Path).ToArray()
            : (string.IsNullOrWhiteSpace(WciQuery) ? [] : [WciQuery]);
        if (paths.Length == 0) return;
        var result = _wci.Related(paths, 1, 20);
        WciExtractText = result.ToJsonString();
        WciStatusText = $"related({paths[0]}) → {Json.Arr(result["items"])?.Count ?? 0} 条邻居";
    }

    private string DescribeAutomation()
    {
        var jobs = _automation.Jobs;
        var git = _agentsConfig.GetBool("workers", "enabled");
        return $"cron 作业 {jobs.Count} 个（{jobs.Count(j => j.Enabled)} 启用） · " +
               $"auto-continue={(AutoContinueEnabled ? "开" : "关")} · workers={(git == false ? "关" : "开")}";
    }

    private void OnCronFired(CronJob job)
    {
        AddAction($"cron 到点：{job.Id} → {Truncate(job.Prompt, 80)}", "automation", $"cron {job.Id} 到点");
        // 提醒语义：输入框为空时填入提示词并标记该条已处理；已有草稿时保留草稿，
        // 提醒本身留在「自动化 → cron 提醒」列表里逐条可见。
        var row = _state.AutomationPanel.Reminders.LastOrDefault(r => r.JobId == job.Id && !r.Applied);
        if (string.IsNullOrWhiteSpace(InputText))
        {
            InputText = job.Prompt;
            if (row is not null) row.Applied = true;
            // F6 reuseSession：直接续到当前空闲会话，省掉一次手工回车；忙碌时仍只填草稿。
            if (job.ReuseSession && !IsBusy && _activeSession is { Session.IsAlive: true })
                _ = SendTextAsync(job.Prompt);
        }
        else
        {
            ShowToast($"cron 到点：{job.Id}（草稿已保留，提醒已记入自动化面板）");
        }
    }

    /// <summary>worker 回合完成：通知注入回 primary（对齐 ChatACP 的 notify 注入语义）。</summary>
    private void OnWorkerCompleted(ChatACP.WorkerServer.Core.Workers.WorkerCompletionNotice notice)
    {
        var summary = notice.Ok ? "完成" : "失败";
        AddAction($"worker {notice.WorkerId}（{notice.Duty}）{summary}" +
                  (notice.WrittenFiles.Count > 0 ? $" · 写入 {notice.WrittenFiles.Count} 文件" : "") +
                  (string.IsNullOrWhiteSpace(notice.AssistantText) ? "" : "\n" + Truncate(notice.AssistantText, 1200)),
            "worker", $"worker {notice.WorkerId}（{notice.Duty}）{summary}");
        RefreshWorkers();

        // 注入回 primary：仅在配置显式开启且主会话空闲时发一轮（默认关，避免意外消耗额度）。
        if ((_agentsConfig.GetBool("workers", "notifyInjectPrimary") ?? false) && !IsBusy && _session is not null)
        {
            // 宿主通知不是用户补充：可见消息照常入流，但不占用户回合号、不被编排细调采纳。
            _ = Task.Run(() => SendTextAsync(notice.Text, revisionEligible: false));
        }
    }

    // ─────────────── MCP 侧的三个回调（host_context 快照 / ask_user / Keep-Undo）───────────────

    /// <summary>host_context 的应用内快照：只在 UI 线程构建缓存，MCP 线程只读克隆（避免跨线程访问集合）。</summary>
    private void RebuildSnapshot()
    {
        // 复核目标：读工作区自己的回路（不在这里按需建服务）。
        var loop = _state.ReviewLoop?.Snapshot();
        var snap = new JsonObject
        {
            ["app"] = "Coax.Desktop",
            ["pid"] = Environment.ProcessId,
            ["cwd"] = Cwd,
            ["agent"] = AgentText,
            ["sessionId"] = _session?.SessionId,
            ["busy"] = IsBusy,
            ["status"] = StatusText,
            ["models"] = new JsonArray([.. Models.Select(m => (JsonNode?)m)]),
            ["quota"] = QuotaPercent,
            ["changes"] = new JsonObject
            {
                ["pending"] = _changes.PendingCount,
                ["entries"] = new JsonArray([.. Changes.Select(c => (JsonNode?)new JsonObject
                {
                    ["path"] = c.Path,
                    ["delta"] = c.DeltaText,
                    ["status"] = c.Status.ToString(),
                })]),
            },
            ["workers"] = new JsonObject
            {
                ["count"] = Workers.Count,
                ["busy"] = Workers.Count(w => w.Busy),
                ["spectators"] = Spectators.Count,
                ["items"] = new JsonArray([.. Workers.Select(w => (JsonNode?)new JsonObject
                {
                    ["workerId"] = w.Id,
                    ["duty"] = w.Duty,
                    ["status"] = w.Status,
                    ["busy"] = w.Busy,
                })]),
            },
            ["workflows"] = new JsonArray([.. Workflows.Select(w => (JsonNode?)new JsonObject
            {
                ["workflowId"] = w.Id,
                ["name"] = w.Name,
                ["runStatus"] = w.RunStatus,
            })]),
            ["overlays"] = new JsonObject
            {
                ["palette"] = PaletteOpen,
                ["history"] = HistoryOpen,
                ["inspector"] = InspectorOpen,
                ["settings"] = SettingsOpen,
                ["workbench"] = WorkbenchOpen,
            },
            ["mcp"] = new JsonObject
            {
                ["running"] = _mcp.Running,
                ["endpoints"] = new JsonArray([.. _mcp.Endpoints.Select(e => (JsonNode?)(_mcp.Url + e))]),
            },
            ["bridge"] = new JsonObject
            {
                ["running"] = _bridge.Running,
                ["url"] = _bridge.Url,
                ["tools"] = HostToolBridge.ToolNames.Count,
            },
            ["automation"] = new JsonObject
            {
                ["cron"] = _automation.Jobs.Count,
                ["enabled"] = _automation.Jobs.Count(j => j.Enabled),
                ["autoContinue"] = AutoContinueEnabled,
                ["tasks"] = _automation.Tasks.List().Count,
                ["cronPath"] = AutomationPanel.CronPath,
                ["tasksPath"] = AutomationPanel.TasksPath,
            },
            ["reviewLoop"] = ReviewLoopJson(loop),
            ["vpn"] = new JsonObject
            {
                ["enabled"] = _vpn.Enabled,
                ["running"] = _vpn.Running,
                ["pid"] = _vpn.Status.Pid,
                ["mixedPort"] = _vpn.MixedPort,
                ["externalController"] = _vpn.ExternalController,
                ["statusText"] = _vpn.StatusText,
            },
        };
        // 快照按工作区各存一份：后台工作区的 agent 读到的 Cwd / 会话 / 台账属于它自己。
        var state = _state;
        lock (state.SnapshotGate) state.SnapshotCache = snap;
    }

    /// <summary>host_context 的 reviewLoop 段：界面四态与 goal 共用同一份视图。</summary>
    private static JsonObject ReviewLoopJson(ReviewLoopState? loop) => new()
    {
        ["hasCarrier"] = loop?.HasCarrier ?? false,
        ["active"] = loop?.Active ?? false,
        ["phase"] = (loop?.Phase ?? ReviewLoopPhase.Idle).ToString().ToLowerInvariant(),
        ["round"] = loop?.Round ?? 0,
        ["goal"] = loop?.Goal is { } goal
            ? new JsonObject
            {
                ["messageId"] = goal.MessageId,
                ["text"] = goal.Text,
                ["status"] = goal.Status.ToString().ToLowerInvariant(),
                ["reason"] = goal.Reason,
            }
            : null,
    };

    /// <summary>目标四态变化时同步刷新所属工作区的 host_context 缓存（后台工作区写自己那份）。</summary>
    private static void UpdateReviewLoopSnapshot(WorkspaceState workspace, ReviewLoopState loop)
    {
        var section = ReviewLoopJson(loop);
        lock (workspace.SnapshotGate)
        {
            if (workspace.SnapshotCache is not JsonObject snap)
            {
                snap = new JsonObject
                {
                    ["app"] = "Coax.Desktop",
                    ["cwd"] = workspace.Cwd,
                    ["pending"] = true,
                };
                workspace.SnapshotCache = snap;
            }
            snap["reviewLoop"] = section;
        }
    }

    private static JsonObject BuildAppSnapshot(WorkspaceState state)
    {
        lock (state.SnapshotGate)
        {
            return state.SnapshotCache is { } cached
                ? (JsonObject)cached.DeepClone()
                : new JsonObject { ["app"] = "Coax.Desktop", ["cwd"] = state.Cwd, ["pending"] = true };
        }
    }

    /// <summary>ask_user：把 MCP 的 questions 转成 elicitation 形态，复用界面上的提问卡片。</summary>
    private async Task<JsonObject> AskUserFromMcpAsync(WorkspaceState state, JsonObject args, CancellationToken ct)
    {
        var questions = Json.Arr(args["questions"]) ?? [];
        var props = new JsonObject();
        var required = new JsonArray();
        var lines = new List<string>();
        foreach (var item in questions.OfType<JsonObject>())
        {
            var key = Json.StrOf(item, "key") ?? ("q" + (props.Count + 1));
            var type = Json.StrOf(item, "type") ?? "text";
            var prop = new JsonObject
            {
                ["title"] = Json.StrOf(item, "question") ?? key,
                ["description"] = Json.StrOf(item, "description"),
                ["type"] = type switch
                {
                    "select" => "string",
                    "multiselect" => "multiselect",
                    "number" => "number",
                    "boolean" => "boolean",
                    _ => "string",
                },
            };
            if (Json.Arr(item["options"]) is { } options)
            {
                var oneOf = new JsonArray();
                foreach (var option in options.OfType<JsonObject>())
                {
                    oneOf.AddNode((JsonNode)new JsonObject
                    {
                        ["const"] = Json.StrOf(option, "value") ?? Json.StrOf(option, "label") ?? "",
                        ["title"] = Json.StrOf(option, "label") ?? Json.StrOf(option, "value") ?? "",
                        ["description"] = Json.StrOf(option, "description") ?? "",
                    });
                }
                prop["oneOf"] = oneOf;
            }
            if (item["default"] is { } def) prop["default"] = def.DeepClone();
            props[key] = prop;
            if (Json.BoolOf(item, "required") == true) required.AddValue(key);
            lines.Add($"{Json.StrOf(item, "question")}{(Json.BoolOf(item, "required") == true ? "（必填）" : "")}");
        }

        var parameters = new JsonObject
        {
            ["mode"] = "form",
            ["message"] = lines.Count > 0 ? string.Join("；", lines) : "agent 需要你的输入",
            ["requestedSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = required,
            },
        };

        // 提问卡落到发起这次 MCP 调用的工作区会话上；没有会话时明确拒绝，不借用前台的卡片。
        if (state.ActiveSession is not { } target)
            return new JsonObject { ["ok"] = false, ["error"] = "NO_SESSION", ["message"] = "该工作区没有活动会话" };
        var response = await RequestElicitationAsync(target, parameters).ConfigureAwait(false);
        var action = Json.StrOf(response, "action") ?? "decline";
        var result = new JsonObject { ["ok"] = true, ["action"] = action };
        if (action == "accept" && response["content"] is { } content) result["answers"] = content.DeepClone();
        return result;
    }

    /// <summary>Keep/Undo 快照的 MCP 侧联动：agent 可查待审改动并显式保留/撤销。</summary>
    private async Task<JsonObject> ChangeSnapshotFromMcpAsync(WorkspaceState state, JsonObject args)
    {
        // 台账属于发起请求的那个工作区：后台工作区的 agent 读不到、也改不了当前工作区正在审的改动。
        if (state.Runtime?.Changes is not { } tracker)
            return new JsonObject { ["ok"] = false, ["error"] = "NO_RUNTIME", ["message"] = "该工作区还没有运行中的改动台账" };
        var action = Json.StrOf(args, "action") ?? "list";
        var all = Json.BoolOf(args, "all") ?? false;
        var path = Json.StrOf(args, "path");
        var pending = tracker.Entries.Where(c => c.IsPending).ToList();

        switch (action)
        {
            case "list":
                return new JsonObject
                {
                    ["ok"] = true,
                    ["pending"] = pending.Count,
                    ["entries"] = new JsonArray([.. pending.Select(c => (JsonNode?)new JsonObject
                    {
                        ["path"] = c.Path,
                        ["badge"] = c.Badge,
                        ["delta"] = c.DeltaText,
                        ["isNew"] = c.IsNew,
                    })]),
                };
            case "keep":
            case "undo":
            {
                var targets = all
                    ? pending
                    : (path is null
                        ? []
                        : tracker.Entries.Where(c => c.IsPending &&
                              string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)).ToList());
                if (targets.Count == 0)
                    return new JsonObject { ["ok"] = false, ["error"] = "NO_PENDING_CHANGE", ["message"] = "没有匹配的待审改动" };

                foreach (var entry in targets)
                {
                    if (action == "keep") await tracker.KeepAsync(entry).ConfigureAwait(false);
                    else await tracker.UndoAsync(entry).ConfigureAwait(false);
                }
                Post(() =>
                {
                    if (!ReferenceEquals(state, _state)) return;
                    OnPropertyChanged(nameof(HasChanges));
                    OnPropertyChanged(nameof(ChangeTitle));
                    RebuildSnapshot();
                });
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = action,
                    ["count"] = targets.Count,
                    ["remaining"] = tracker.PendingCount,
                };
            }
            default:
                return new JsonObject { ["ok"] = false, ["error"] = "BAD_ACTION", ["message"] = "action 只支持 list / keep / undo" };
        }
    }

    private static string Truncate(string? text, int max) => GraphemeTruncation.Truncate(text, max);

    /// <summary>
    /// 退出收尾：停该工作区的终端 PTY / 会话进程 / 运行时服务 / 自动化调度。
    /// 只按传入的状态收尾（窗口收尾时每个驻留工作区各来一次），不读「当前」字段。
    /// </summary>
    public async Task ShutdownWorkspaceAsync(WorkspaceState state)
    {
        ExitTrace.Mark($"ws.shutdown.begin {state.Cwd}");
        _idleReclaimTimer?.Stop();
        // 该工作区的 agent 命令先请求停止（窗口级注册表保留条目；别的工作区不受影响）。
        AgentTerminals.StopWorkspace(state.WorkspaceId);

        // 每个终端页签各持一个 PTY：同步终止是毫秒级，先统一停掉。
        foreach (var row in state.Terminals.ToList()) row.Terminal.Shutdown();
        state.Terminals.Clear();
        state.ActiveTerminalId = "";

        // 工作区级服务与各个会话彼此独立：并行停，总时长取决于最慢的一项，而不是累加。
        var sessions = state.Sessions.ToList();
        // 复核回路绑在当前会话上：工作区收尾时一并中止，免得返工入口往已停的进程里注入。
        foreach (var runtime in sessions)
            state.ReviewLoop?.AbortIfSession(runtime.LocalId, "工作区已关闭，复核回路中止");
        state.Sessions.Clear();
        state.ActiveSession = null;
        var sessionStops = sessions.Select(StopSessionAsync).ToArray();
        var runtimeStop = StopRuntimeAsync(state.Runtime);
        // 自动化调度挂在状态上（不随运行时建），收尾也要停：定时器比工作区活得久会重复触发 cron。
        var automationStop = StopAsync(state.Automation.DisposeAsync);
        await Task.WhenAll(sessionStops.Append(runtimeStop).Append(automationStop)).ConfigureAwait(false);
        state.Runtime = null;
        ExitTrace.Mark($"ws.shutdown.done {state.Cwd}");
    }

    private static async Task StopAsync(Func<ValueTask> stop)
    {
        try { await stop().ConfigureAwait(false); }
        catch (Exception) { /* 退出期竞态 */ }
    }

    /// <summary>先发 <c>session/cancel</c> 解锁在途回合，再停进程（stdin EOF → 收紧后的宽限 → 强杀兜底）。</summary>
    private async Task StopSessionAsync(SessionRuntime runtime)
    {
        ReleaseLeaderSession(runtime);
        try { runtime.ProcessLease?.Dispose(); } catch (Exception) { /* 已释放 */ }
        runtime.ProcessLease = null;
        try { runtime.DisposeArchive(); } catch (Exception) { /* 段文件在临时目录 */ }
        try { await runtime.Session.CancelAsync().ConfigureAwait(false); } catch (Exception) { /* 连接可能已断 */ }
        try { await runtime.Session.StopAsync().ConfigureAwait(false); } catch (Exception) { /* 进程可能已退出 */ }
        try { await runtime.Session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 同上 */ }
    }

    private static async Task StopRuntimeAsync(WorkspaceRuntime? runtime)
    {
        if (runtime is null) return;
        try { await runtime.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* 退出期竞态 */ }
    }

    private static string NewMcpToken() =>
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    // ───────────────────────────── 内部工具 ─────────────────────────────

    private void AddSystem(string text) => Rows.Add(new SystemRow(text));

    private void AddLog(string text, string category)
    {
        if (text.Length == 0) return;
        // 后台服务（MCP / worker / 宿主桥）也会直接调日志；Diagnostics 与检查器通道只在 UI 线程改，
        // 否则与 GroupBy 枚举并发时可能读到 List 插入途中的空槽（实测 NullReferenceException）。
        if (!_ui.CheckAccess())
        {
            _ui.Post(() => AddLog(text, category));
            return;
        }
        // agent / 工具输出可能带 ANSI 控制序列：应用日志与检查器都是纯文本，先剥掉再入列。
        text = AnsiText.Strip(text);
        if (text.Length == 0) return;
        // 运行日志受 log.level 过滤（对齐 chatacp.logLevel）；报文通道由 WireTap 单独写入，不受影响。
        if (!LogVisible(category)) return;
        // 会话流只放 ACP 内容（nx transcript 只渲染消息 / 思考 / 工具 / 计划 / 卡片）；
        // 进程、桥、VPN、主题、工人工会话这类宿主日志统一进 Inspector「运行日志」通道。
        Inspector.AppendDiagnostic(text, category);
    }

    /// <summary>用户动作的可见反馈：Inspector 留痕 + 短 toast（nx `.toast-item` 槽位）。</summary>
    private void AddAction(string text, string category, string toast)
    {
        AddLog(text, category);
        if (toast.Length > 0) ShowToast(toast);
    }

    /// <summary>外观/取证类日志（视图层调用），写进会话流的 "ui" 分类。</summary>
    public void NoteUi(string message) => AddLog(message, "ui");

    /// <summary>
    /// 工具 content 的可见文本：直接复用 <see cref="GrokToolResult.TextOf"/>，
    /// 覆盖嵌套 <c>content.content.text</c>、单块与块数组；<c>diff</c> 块由工具行的「修改」段承载。
    /// </summary>
    private static string TextOf(JsonNode? node) => GrokToolResult.TextOf(node);

    private static string Summarize(JsonObject payload)
    {
        var json = payload.ToJsonString();
        return Truncate(json, 160);
    }

    private void Post(Action action)
    {
        if (_ui.CheckAccess()) action();
        else _ui.Post(action);
    }

    private static string DefaultCwd()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 12 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "TestSpace");
            if (Directory.Exists(candidate) && Directory.Exists(Path.Combine(dir, "server")))
                return candidate;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        return Directory.GetCurrentDirectory();
    }

    /// <summary>工作区运行时 id：同一目录稳定复现，不同工作区的 worker / workflow 库互不串。</summary>
    private static string WorkspaceIdOf(string path)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant());
        var hash = System.Security.Cryptography.SHA1.HashData(bytes);
        return "ws-" + Convert.ToHexString(hash)[..10].ToLowerInvariant();
    }
}
