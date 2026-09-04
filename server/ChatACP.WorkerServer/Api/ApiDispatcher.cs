using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Bridge;
using ChatACP.WorkerServer.Core.Config;
using ChatACP.WorkerServer.Core.Workers;
using ChatACP.WorkerServer.Core.Workflow;

namespace ChatACP.WorkerServer;

/// <summary>
/// unary RPC 分派（POST /api/&lt;method&gt;，设计文档 §8.2 方法表）。
/// 领域错误（WorkerServerException）→ {ok:false,error}；未知 method → NOT_FOUND。
/// </summary>
public sealed class ApiDispatcher
{
    private readonly WorkerService _workers;
    private readonly WorkflowEngine _workflow;
    private readonly WorkspaceRegistry _registry;
    private readonly HostBridgeClient _bridge;
    private readonly EventHub _hub;
    private readonly ServerConfig? _config;
    private readonly string? _configDir;
    private readonly IAgentsConfig _agentsConfig;

    public ApiDispatcher(WorkerService workers, WorkflowEngine workflow, WorkspaceRegistry registry,
        HostBridgeClient bridge, EventHub hub, IAgentsConfig agentsConfig, ServerConfig? serverConfig = null)
    {
        _workers = workers;
        _workflow = workflow;
        _registry = registry;
        _bridge = bridge;
        _hub = hub;
        _agentsConfig = agentsConfig;
        _config = serverConfig;
        _configDir = serverConfig?.ConfigDir;
    }

    public async Task<object> DispatchAsync(string method, JsonObject? args, CancellationToken ct)
    {
        args ??= new JsonObject();
        switch (method)
        {
            // ── 系统 / 工作区 ──
            case "state": return State(args);
            case "server.config": return ServerConfigInfo();
            case "workspaces.register": return RegisterWorkspace(args);
            case "workspaces.unregister": return UnregisterWorkspace(args);
            case "workspaces.files": return WorkspaceFiles(args);
            case "shutdown": return new JsonObject { ["ok"] = true };   // 实际停机由 Program 处理

            // ── v3：完成通知消费（设计文档 §10，NotifyInbox）──
            case "notifications.poll": return NotificationsPoll(args);
            case "notifications.wait": return await NotificationsWaitAsync(args, ct).ConfigureAwait(false);
            case "notifications.ack": return NotificationsAck(args);

            // ── v3 面板：主题包（~/.chatacp/theme-packs，Codex-Dream-Skin 包格式）──
            case "themes.list": return ThemesList();
            case "themes.prefs": return ThemesPrefs();

            // ── workers：面板操作 ──
            case "workers.select": return WorkersSelect(args);
            case "workers.create": return Create(args);
            case "workers.send": return await _workers.SendAsync(PanelArgs(args), PanelCaller(args)).ConfigureAwait(false);
            case "workers.wait": return await _workers.WaitAsync(PanelArgs(args), PanelCaller(args)).ConfigureAwait(false);
            case "workers.stop": Do(() => _workers.Stop(Req(args, "workerId"), Arg(args, "force")?.GetValue<bool>() ?? false)); return Ok();
            case "workers.cancel": Do(() => _workers.Cancel(Req(args, "workerId"), Opt(args, "localId"))); return Ok();
            case "workers.set_notify":
            {
                var sessions = _workers.SetNotify(Req(args, "workerId"), Opt(args, "localId"), Req(args, "mode"));
                return new JsonObject
                {
                    ["notifyMode"] = sessions.FirstOrDefault()?.NotifyMode,
                    ["notifyEnabled"] = sessions.FirstOrDefault()?.NotifyEnabled,
                    ["notifyPending"] = sessions.FirstOrDefault()?.NotifyPending,
                };
            }
            case "workers.set_model": Do(() => _workers.SetModel(Req(args, "workerId"), Req(args, "modelId"))); return Ok();
            case "workers.set_label": Do(() => _workers.SetLabel(Req(args, "workerId"), Req(args, "label"))); return Ok();
            case "workers.set_config_option":
            {
                var value = Arg(args, "value") ?? new JsonObject();
                Do(() => _workers.SetConfigOption(Req(args, "workerId"), Req(args, "configId"), value, Opt(args, "category")));
                return Ok();
            }
            case "workers.switch_agent": Do(() => _workers.SwitchAgent(Req(args, "workerId"), Req(args, "agentName"))); return Ok();
            case "workers.sessions": return _workers.Sessions(Req(args, "workerId"));
            case "workers.sessions.list": return _workers.ListSessions(Req(args, "workerId"), Opt(args, "cursor"));
            case "workers.sessions.load": await _workers.LoadSessionAsync(Req(args, "workerId"), Req(args, "sessionId")).ConfigureAwait(false); return Ok();
            case "workers.sessions.new": Do(() => _workers.NewSession(Req(args, "workerId"))); return Ok();
            case "workers.sessions.add": Do(() => _workers.AddSession(Req(args, "workerId"))); return Ok();
            case "workers.sessions.close": Do(() => _workers.CloseSession(Req(args, "workerId"), Req(args, "localId"))); return Ok();
            case "workers.sessions.fork": Do(() => _workers.ForkSession(Req(args, "workerId"), Opt(args, "localId"), Opt(args, "messageId"))); return Ok();
            case "workers.rewind": return await _workers.RewindAsync(Req(args, "workerId"), Opt(args, "localId"), Req(args, "messageId"), Req(args, "text")).ConfigureAwait(false);
            case "workers.message.delete": Do(() => _workers.DeleteMessage(Req(args, "workerId"), Opt(args, "localId"), Req(args, "messageId"))); return Ok();
            case "workers.focus_session": Do(() => _workers.FocusSession(Req(args, "workerId"), Req(args, "localId"))); return Ok();
            case "workers.export_session":
                return new JsonObject
                {
                    ["path"] = _workers.ExportSession(Req(args, "workerId"), Req(args, "filename"), Req(args, "markdown")),
                };
            case "workers.load_earlier":
                return _workers.LoadEarlier(Req(args, "workerId"), Opt(args, "beforeId"),
                    Arg(args, "limit")?.GetValue<int>() ?? 200);
            case "workers.list":
            {
                var a = PanelArgs(args);
                a.Mode = WorkersToolMode.List;
                a.IncludeCatalog = Arg(args, "includeCatalog")?.GetValue<bool>();
                return ToolData(await _workers.HandleWorkersToolAsync(a, PanelCaller(args)).ConfigureAwait(false));
            }
            case "agents.list": return _workers.GetAgentNames(Opt(args, "workspaceId"));

            // ── 交互回应 ──
            case "permissions.respond":
            {
                var optionId = Arg(args, "optionId") is JsonValue ov && ov.TryGetValue<string>(out var os) ? os : null;
                OkOrNotFound(_workers.PermissionRespond(Req(args, "requestId"), optionId));
                return Ok();
            }
            case "confirms.respond":
                OkOrNotFound(_workers.ConfirmRespond(Req(args, "requestId"), Arg(args, "approved")?.GetValue<bool>() ?? false));
                return Ok();
            case "elicitation.respond":
            {
                JsonObject? values = null;
                if (args["values"] is JsonObject vo) values = vo;
                else if (args["values"] is JsonValue vv && vv.TryGetValue<string>(out var vs))
                    values = new JsonObject { ["value"] = vs };
                else if (args["values"] is JsonArray va)
                    values = new JsonObject { ["list"] = va.DeepClone() };
                OkOrNotFound(_workers.ElicitationRespond(Req(args, "requestId"), values));
                return Ok();
            }
            case "plan.respond":
            {
                var action = Arg(args, "action") is JsonValue av && av.TryGetValue<string>(out var as2) ? as2 : "approve";
                var text = Arg(args, "text") is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts : null;
                OkOrNotFound(_workers.PlanRespond(Req(args, "requestId"), action, text));
                return Ok();
            }

            // ── 宿主动作（best-effort 经 bridge）──
            case "open_file":
                return await OpenInEditorAsync(args, method).ConfigureAwait(false);
            // open_diff：服务端真实行级 diff（A3），bridge 在线时顺带打开 diff 视图。
            case "open_diff":
                return await OpenDiff(args).ConfigureAwait(false);

            // ── 改动审阅 / 还原（A3：服务端真实 diff + revert_file）──
            case "workers.revert_file":
                return RevertFile(args);
            case "workers.dismiss_writes":
                return _workers.DismissWrites(Req(args, "workerId"));
            case "workers.revert_all":
                return _workers.RevertAll(Req(args, "workerId"));

            // ── workflow ──
            case "workflow.select": return _workflow.Select(Workspace(args), Opt(args, "workflowId"));
            case "workflow.update_script": return _workflow.UpdateScript(Req(args, "workflowId"), Req(args, "script"));
            case "workflow.validate": return _workflow.Validate(Req(args, "workflowId"), Arg(args, "deep")?.GetValue<bool>() ?? false);
            case "workflow.run": return await WorkflowRunAsync(args, ct).ConfigureAwait(false);
            case "workflow.stop": Do(() => _workflow.Stop(Req(args, "workflowId"))); return Ok();
            case "workflow.resume":
            {
                var run = await _workflow.ResumeAsync(Req(args, "workflowId"), ct).ConfigureAwait(false);
                return RunJson(run);
            }
            case "workflow.delete": Do(() => _workflow.Delete(Workspace(args), Req(args, "workflowId"))); return Ok();
            case "workflow.create": return _workflow.Create(Workspace(args), Req(args, "label"), Arg(args, "storage")?.GetValue<string>() ?? "workspace");
            case "workflow.open_from_library": return _workflow.OpenFromLibrary(Workspace(args), Opt(args, "scriptFile"));
            case "workflow.save_as": return _workflow.SaveAs(Req(args, "workflowId"), Req(args, "name"));
            case "workflow.rename": return _workflow.Rename(Req(args, "workflowId"), Req(args, "currentStem"), Req(args, "newStem"));
            case "workflow.move_to": return _workflow.MoveTo(Req(args, "workflowId"), Req(args, "storage"));
            case "workflow.import": return _workflow.Import(Workspace(args), Req(args, "path"));
            case "workflow.reveal": return new JsonObject { ["path"] = _workflow.Reveal(Req(args, "workflowId")) };
            case "workflow.show_in_explorer":
            {
                var (path, shown) = _workflow.ShowInExplorer(Req(args, "workflowId"));
                return new JsonObject { ["path"] = path, ["shown"] = shown };
            }
            case "workflow.export": return new JsonObject { ["path"] = _workflow.Export(Workspace(args), Req(args, "workflowId")) };
            case "workflow.wait":
            {
                var run = await _workflow.WaitAsync(Req(args, "workflowId"), Arg(args, "timeoutMs")?.GetValue<int>() ?? 300_000, ct).ConfigureAwait(false);
                return RunJson(run);
            }

            default:
                throw new WorkerServerException(ErrorCodes.NotFound, $"unknown api method: {method}");
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static JsonObject Ok() => new();

    private static object ToolData(WorkersToolResult result)
    {
        if (!result.Ok) throw new WorkerServerException(result.Error?.Code ?? ErrorCodes.Internal, result.Error?.Message ?? "tool failed");
        return result.Data ?? new JsonObject();
    }

    private static void Do(Action a)
    {
        try { a(); }
        catch (WorkerServerException) { throw; }
        catch (Exception ex) { throw new WorkerServerException(ErrorCodes.Internal, ex.Message); }
    }

    private static void OkOrNotFound(bool found)
    {
        if (!found) throw new WorkerServerException(ErrorCodes.NotFound, "request not found (already resolved?)");
    }

    private static string Req(JsonObject a, string key) =>
        a[key]?.GetValue<string>() is { Length: > 0 } s ? s
            : throw new WorkerServerException(ErrorCodes.MissingParam, $"{key} is required");

    private static string? Opt(JsonObject a, string key) => a[key]?.GetValue<string>();

    private static JsonNode? Arg(JsonObject a, string key)
    {
        foreach (var (k, v) in a)
            if (k == key) return v;
        return null;
    }

    private WorkersToolArgs PanelArgs(JsonObject a)
    {
        var args = new WorkersToolArgs();
        foreach (var (k, v) in a)
        {
            switch (k)
            {
                case "workerId": args.WorkerId = v?.GetValue<string>(); break;
                case "localId": args.LocalId = v?.GetValue<string>(); break;
                case "text": args.Text = v?.GetValue<string>(); break;
                case "images": args.Images = v as JsonArray; break;
                case "wait": args.Wait = v?.GetValue<bool>(); break;
                case "timeoutMs": args.TimeoutMs = v is JsonValue jv && jv.TryGetValue<int>(out var n) ? n : null; break;
                case "notifyMode": args.NotifyMode = v?.GetValue<string>(); break;
                case "includeMessages": args.IncludeMessages = v?.GetValue<bool>(); break;
                case "includeThoughts": args.IncludeThoughts = v?.GetValue<bool>(); break;
                case "force": args.Force = v?.GetValue<bool>(); break;
                case "modelId": args.ModelId = v?.GetValue<string>(); break;
                case "sessionId": args.SessionId = v?.GetValue<string>(); break;
            }
        }
        return args;
    }

    private ToolCallerContext PanelCaller(JsonObject a) => new()
    {
        CallerRole = "panel",
        CallerChannel = "panel",
        WorkspaceId = Opt(a, "workspaceId"),
    };

    private object State(JsonObject a)
    {
        var selected = Opt(a, "selectedWorkerId") ?? _hub.GlobalSelection;
        var snap = _workers.BuildState(selected);
        snap.StateSeq = _hub.CurrentSeq;
        // v3：state 聚合 workflow 运行态（§8.2 面板/CLI 轮询 runStatus）。
        // List(workspaceId) 单活动项语义 → 跨 workspace 聚合。
        var workflows = new List<WorkflowListItem>();
        foreach (var ws in _registry.All())
            workflows.AddRange(_workflow.List(ws.WorkspaceId));
        snap.Workflows = workflows;
        return snap;
    }

    /// <summary>设置弹窗 Server 区只读展示：config 目录/关键项（不暴露密钥）。</summary>
    private object ServerConfigInfo()
    {
        var cfg = _config;
        return new JsonObject
        {
            ["configDir"] = cfg?.ConfigDir ?? _configDir ?? "",
            ["port"] = cfg?.Port ?? 0,
            ["host"] = cfg?.Host ?? "127.0.0.1",
            ["maxWorkers"] = cfg?.MaxWorkers ?? 0,
            ["maxAgentProcesses"] = cfg?.MaxAgentProcesses ?? 0,
            ["themePacksDir"] = cfg?.ThemePacksDir ?? "",
            ["dirtyFilePolicy"] = cfg?.DirtyFilePolicy ?? "",
            ["runtimeJson"] = RuntimeState.RuntimeJsonPath,
        };
    }

    private object WorkersSelect(JsonObject a)
    {
        var workerId = Opt(a, "workerId");
        _workers.SetSelection("global", workerId);
        _hub.SetGlobalSelection(workerId);
        if (workerId is not null)
        {
            // 立即推该 worker 的 messages 整表（§8.5：切选先清空再收整表）
            var snap = _workers.BuildState(workerId);
            snap.StateSeq = _hub.CurrentSeq;
            var entry = snap.Workers.FirstOrDefault(w => w.WorkerId == workerId);
            if (entry?.Messages is not null && entry.ActiveLocalId is not null)
                _hub.WorkerMessages(entry.WorkspaceId, workerId, entry.ActiveLocalId, entry.Messages,
                    entry.MessagesTruncated ?? false, entry.MessagesRevision ?? 0);
        }
        return new JsonObject { ["workerId"] = workerId };
    }

    private object Create(JsonObject a)
    {
        var role = Opt(a, "role") ?? "worker";
        if (role is not ("worker" or "hub")) role = "worker";
        var item = _workers.Create(Workspace(a), Req(a, "agentName"), Opt(a, "duty") ?? WorkerDutyId.Default,
            Opt(a, "label"), Arg(a, "forceNew")?.GetValue<bool>() ?? false, Opt(a, "modelId"), "panel", role);
        return item;
    }

    private string Workspace(JsonObject a)
    {
        var ws = Opt(a, "workspaceId");
        if (!string.IsNullOrEmpty(ws)) return ws!;
        var all = _registry.All();
        return all.Count > 0
            ? all[0].WorkspaceId
            : throw new WorkerServerException(ErrorCodes.NoWorkspace, "no workspace registered");
    }

    private object RegisterWorkspace(JsonObject a)
    {
        var reg = new WorkspaceRegistration
        {
            WorkspacePath = Req(a, "workspacePath"),
            Name = Opt(a, "name"),
            // v3：bridge 可选（独立模式不注册插件 bridge）
            BridgeUrl = Opt(a, "bridgeUrl") ?? "",
            BridgeToken = Opt(a, "bridgeToken") ?? "",
            PluginPid = Arg(a, "pluginPid") is JsonValue pv && pv.TryGetValue<int>(out var pid) ? pid : null,
            ContextWindow = Arg(a, "contextWindow") is JsonValue cv && cv.TryGetValue<long>(out var cw) ? cw : null,
            Capabilities = (a["capabilities"] as JsonArray)?.OfType<JsonValue>()
                .Select(v => v.GetValue<string>()).Where(s => s is not null).ToList() ?? [],
            VirtualAgents = (a["virtualAgents"] as JsonArray)?.Select(v => new AgentNameEntry
            {
                Name = v?["name"]?.GetValue<string>() ?? "",
                DisplayName = v?["displayName"]?.GetValue<string>(),
                Virtual = true,
            }).ToList() ?? [],
        };
        var info = _registry.Register(reg);
        // 仅当显式提供 bridge 坐标才注册 bridge 端点（v3 独立模式缺省不注册）。
        if (!string.IsNullOrEmpty(reg.BridgeUrl))
            _bridge.Register(info.WorkspaceId, reg);
        // persistent=true → 追加进 workspaces.json（重启常驻）。
        if (Arg(a, "persistent")?.GetValue<bool>() == true && _configDir is not null)
        {
            try
            {
                ServerConfigLoader.AppendWorkspace(_configDir, new WorkspaceConfigEntry
                {
                    Id = info.WorkspaceId,
                    Path = reg.WorkspacePath,
                    Name = reg.Name,
                    ContextWindow = reg.ContextWindow,
                });
            }
            catch (Exception err)
            {
                _hub.Log("warn", $"workspaces.register persistent failed: {err.Message}");
            }
        }
        return new JsonObject { ["workspaceId"] = info.WorkspaceId, ["serverVersion"] = _hub.ServerVersion };
    }

    private object NotificationsPoll(JsonObject a)
    {
        var inbox = _workers.NotifyInbox;
        if (inbox is null) return new JsonObject { ["notices"] = new JsonArray(), ["nextSeq"] = 0, ["enabled"] = false };
        var ws = Opt(a, "workspaceId");
        var notices = inbox.Poll(ws);
        var nextSeq = notices.Count > 0 ? notices.Max(n => n.Seq) : 0L;
        var arr = new JsonArray();
        foreach (var n in notices) arr.Add(System.Text.Json.JsonSerializer.SerializeToNode(n, ApiJson.Options));
        return new JsonObject { ["notices"] = arr, ["nextSeq"] = nextSeq, ["enabled"] = true };
    }

    private async Task<object> NotificationsWaitAsync(JsonObject a, CancellationToken ct)
    {
        var inbox = _workers.NotifyInbox;
        if (inbox is null) return new JsonObject { ["notices"] = new JsonArray(), ["timedOut"] = true, ["enabled"] = false };
        var ws = Opt(a, "workspaceId");
        var timeoutMs = Arg(a, "timeoutMs") is JsonValue tv && tv.TryGetValue<int>(out var t) ? t : 300_000;
        var notice = await inbox.WaitAsync(ws, timeoutMs, ct).ConfigureAwait(false);
        var arr = new JsonArray();
        if (notice is not null) arr.Add(System.Text.Json.JsonSerializer.SerializeToNode(notice, ApiJson.Options));
        return new JsonObject
        {
            ["notices"] = arr,
            ["timedOut"] = notice is null,
            ["nextSeq"] = notice?.Seq ?? 0L,
            ["enabled"] = true,
        };
    }

    private object NotificationsAck(JsonObject a)
    {
        var inbox = _workers.NotifyInbox;
        if (inbox is null) return new JsonObject { ["acked"] = false, ["enabled"] = false };
        var ws = Req(a, "workspaceId");
        var seq = Arg(a, "seq") is JsonValue sv && sv.TryGetValue<long>(out var s) ? s : 0;
        return new JsonObject { ["acked"] = inbox.Ack(ws, seq), ["enabled"] = true };
    }

    /// <summary>
    /// themes.list：扫描 ThemePacksDir 一级子目录读 theme.json（Codex-Dream-Skin 包格式：
    /// schemaVersion / id / name / image / appearance / art{focusX,focusY} / colors）。
    /// 坏包跳过；css 与背景图经 /themes/&lt;pack&gt;/&lt;file&gt; 静态服务取用。
    /// </summary>
    private object ThemesList()
    {
        var packs = new JsonArray();
        var dir = _config?.ThemePacksDir ?? "";
        if (dir.Length > 0 && Directory.Exists(dir))
        {
            foreach (var sub in Directory.EnumerateDirectories(dir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var jsonPath = Path.Combine(sub, "theme.json");
                    if (!File.Exists(jsonPath)) continue;
                    var node = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
                    if (node is null) continue;
                    var packId = Path.GetFileName(sub.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var image = node["image"]?.GetValue<string>() ?? "";
                    var art = node["art"] as JsonObject;
                    packs.Add(new JsonObject
                    {
                        ["id"] = packId,
                        ["name"] = node["name"]?.GetValue<string>() ?? packId,
                        ["appearance"] = node["appearance"]?.GetValue<string>() ?? "dark",
                        ["image"] = image.Length > 0 ? $"/themes/{packId}/{image}" : null,
                        ["hasImage"] = image.Length > 0,
                        ["focusX"] = art?["focusX"] is JsonValue fx && fx.TryGetValue<double>(out var fxv) ? fxv : 0.5,
                        ["focusY"] = art?["focusY"] is JsonValue fy && fy.TryGetValue<double>(out var fyv) ? fyv : 0.44,
                    });
                }
                catch
                {
                    // 坏包跳过（不阻塞列表）
                }
            }
        }
        return new JsonObject { ["packs"] = packs, ["dir"] = dir };
    }

    /// <summary>
    /// themes.prefs：透传 ~/.chatacp/agents.json 的 theme 块（与 ChatACP 仓库共用同一份配置）。
    /// uiTheme 由面板 localStorage 包选择覆盖（面板自有）；其余键（imageWeight /
    /// chromeOpacity / chromeBlur / workersUiTheme / themePackPath / legacy 别名）按
    /// ChatACP agentConfig.ts ThemeAgentsJsonConfig 语义透传，前端 normalize 后一致应用。
    /// </summary>
    private object ThemesPrefs()
    {
        var theme = _agentsConfig.GetTheme();
        return new JsonObject { ["theme"] = theme ?? new JsonObject() };
    }

    private object UnregisterWorkspace(JsonObject a)
    {
        var id = Req(a, "workspaceId");
        _bridge.Unregister(id);
        _registry.Unregister(id);
        return Ok();
    }

    /// <summary>B3：工作区文件树（@ 引用数据源）——相对路径列表，跳过常见噪音目录。</summary>
    private object WorkspaceFiles(JsonObject a)
    {
        var id = Opt(a, "workspaceId");
        WorkspaceInfo ws;
        if (!string.IsNullOrEmpty(id))
        {
            ws = _registry.Get(id) ?? throw new WorkerServerException(ErrorCodes.WorkerNotFound, $"workspace not found: {id}");
        }
        else
        {
            var all = _registry.All();
            ws = all.FirstOrDefault(w => w.Online) ?? all.FirstOrDefault()
                ?? throw new WorkerServerException(ErrorCodes.NoWorkspace, "no workspace registered");
        }
        var root = ws.WorkspacePath;
        var files = new List<string>();
        if (Directory.Exists(root))
            CollectWorkspaceFiles(root, "", files, 0);
        files.Sort(StringComparer.OrdinalIgnoreCase);
        var arr = new JsonArray();
        foreach (var f in files) arr.Add(f);
        return new JsonObject { ["workspaceId"] = ws.WorkspaceId, ["root"] = root, ["files"] = arr };
    }

    private static readonly string[] IgnoredDirs =
    [
        ".git", ".hg", ".svn", "node_modules", "bin", "obj", "dist", "build",
        ".vscode", ".idea", ".vs", ".chatacp", "sessions-export",
    ];

    private static void CollectWorkspaceFiles(string dir, string rel, List<string> files, int depth)
    {
        if (depth > 8 || files.Count >= 800) return;
        IEnumerable<string> subdirs;
        IEnumerable<string> fileNames;
        try
        {
            subdirs = Directory.EnumerateDirectories(dir);
            fileNames = Directory.EnumerateFiles(dir);
        }
        catch
        {
            return; // 无权限目录跳过
        }
        foreach (var sub in subdirs)
        {
            var name = Path.GetFileName(sub);
            if (IgnoredDirs.Contains(name)) continue;
            CollectWorkspaceFiles(sub, rel.Length == 0 ? name : $"{rel}/{name}", files, depth + 1);
        }
        foreach (var f in fileNames)
        {
            if (files.Count >= 800) return;
            var name = Path.GetFileName(f);
            files.Add(rel.Length == 0 ? name : $"{rel}/{name}");
        }
    }

    private async Task<object> OpenInEditorAsync(JsonObject a, string method)
    {
        var workspaceId = Workspace(a);
        var path = Req(a, "path");
        // v3：bridge 在线 → best-effort 打开；离线 → 返回路径文本（面板展示+复制）。
        if (_bridge.IsOnline(workspaceId))
        {
            var res = await _bridge.CallAsync(workspaceId, method,
                new JsonObject { ["path"] = path }).ConfigureAwait(false);
            return new JsonObject
            {
                ["opened"] = res is not null && res["ok"]?.GetValue<bool>() == true,
                ["path"] = path,
            };
        }
        return new JsonObject { ["opened"] = false, ["path"] = path, ["text"] = true };
    }

    /// <summary>
    /// open_diff（A3）：服务端真实行级 diff（磁盘 vs agent 改动前基线）。bridge 在线
    /// 时顺带请求宿主打开 diff 视图（best-effort，不阻塞返回）。
    /// </summary>
    private async Task<object> OpenDiff(JsonObject a)
    {
        var workspaceId = Workspace(a);
        var path = Req(a, "path");
        var diff = _workers.OpenDiff(Opt(a, "workerId"), workspaceId, path);
        if (_bridge.IsOnline(workspaceId))
        {
            var res = await _bridge.CallAsync(workspaceId, "open_diff",
                new JsonObject { ["path"] = path }).ConfigureAwait(false);
            diff["opened"] = res is not null && res["ok"]?.GetValue<bool>() == true;
        }
        else
        {
            diff["opened"] = false;
        }
        return diff;
    }

    /// <summary>workers.revert_file（A3）：写回 agent 改动前基线（新增文件 → 删除）。</summary>
    private object RevertFile(JsonObject a)
    {
        var workerId = Req(a, "workerId");
        var path = Req(a, "path");
        return _workers.RevertFile(workerId, path);
    }

    private async Task<object> WorkflowRunAsync(JsonObject a, CancellationToken ct)
    {
        var args = new WorkersToolArgs
        {
            WorkflowId = Opt(a, "workflowId"),
            Input = Opt(a, "input"),
            Wait = Arg(a, "wait") is JsonValue wv ? wv.GetValue<bool>() : false,   // 面板默认异步，SSE 驱动 UI
            NotifyMode = WorkerNotifyMode.None,                                    // 面板 Run 不注入 Primary
        };
        var caller = PanelCaller(a);
        var run = await _workflow.RunByPresetOrIdAsync(Workspace(a), args, caller, ct).ConfigureAwait(false);
        return RunJson(run);
    }

    /// <summary>WorkflowRun → 扁平 JSON（合并 timedOut/hint envelope，§7 注意事项）。</summary>
    private JsonObject RunJson(WorkflowRun run)
    {
        var node = JsonSerializer.SerializeToNode(run, ApiJson.Options) as JsonObject ?? new JsonObject();
        var envelope = _workflow.GetToolEnvelope(run);
        if (envelope is not null)
        {
            node["timedOut"] = envelope.TimedOut;
            node["hint"] = envelope.Hint;
        }
        return node;
    }
}

/// <summary>API 层序列化统一 camelCase（含 WriteNull 动态对象）。</summary>
public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}
