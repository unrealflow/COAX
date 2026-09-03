using ChatACP.WorkerServer.Core;
using Xunit;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 9) /tool（HandleWorkersToolAsync）：7 mode 分派 + 错误码全集 + worker caller readonly 门；
//    IWorkflowWorkerDispatch（AgentAsync 复用 idle / skipped；HostToolAsync fs/git）。
public class WorkerToolTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    [Fact]
    public void Tool_MissingMode_AndUnknownMode()
    {
        var res = _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "" }, _h.McpPrimary()).GetAwaiter().GetResult();
        Assert.False(res.Ok);
        Assert.Equal(ErrorCodes.MissingParam, res.Error!.Code);

        res = _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "status" }, _h.McpPrimary()).GetAwaiter().GetResult();
        Assert.False(res.Ok);
        Assert.Equal(ErrorCodes.UnknownMode, res.Error!.Code);
        Assert.Contains("list, wait, sessions", res.Error.Message);
    }

    [Fact]
    public void Tool_WorkersDisabled_NonListForbidden_ListEmptyOk()
    {
        var json = TestHarness.BaseAgentsJson.Replace("\"enabled\": true", "\"enabled\": false");
        using var h = new TestHarness(json);
        var res = h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "send", Text = "x" }, h.McpPrimary()).GetAwaiter().GetResult();
        Assert.False(res.Ok);
        Assert.Equal(ErrorCodes.ForbiddenMode, res.Error!.Code);
        Assert.Contains("workers.enabled is false", res.Error.Message);

        res = h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "list" }, h.McpPrimary()).GetAwaiter().GetResult();
        Assert.True(res.Ok);
        var data = Assert.IsType<JsonObject>(res.Data);
        Assert.False(data["enabled"]!.GetValue<bool>());
        Assert.Equal(0, data["workers"]!.AsArray().Count);
    }

    [Fact]
    public void Tool_PrimaryWithoutWorkspaceHeader_MissingParam()
    {
        var res = _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "wait", WorkerId = "w_x" },
            new ToolCallerContext { CallerRole = "primary", CallerChannel = "mcp", WorkspaceId = null }).GetAwaiter().GetResult();
        Assert.False(res.Ok);
        Assert.Equal(ErrorCodes.MissingParam, res.Error!.Code);
    }

    [Fact]
    public async Task Tool_WorkerCallerReadonlyGates()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Designer);
        // stop 在 readonly 注入下 FORBIDDEN_MODE
        var res = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "stop", WorkerId = w.WorkerId }, _h.WorkerCaller(w.WorkerId));
        Assert.False(res.Ok);
        Assert.Equal(ErrorCodes.ForbiddenMode, res.Error!.Code);
        Assert.Contains("readonly", res.Error.Message);

        // set_model 同
        res = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "set_model", WorkerId = w.WorkerId, ModelId = "model-a" }, _h.WorkerCaller(w.WorkerId));
        Assert.Equal(ErrorCodes.ForbiddenMode, res.Error!.Code);

        // send 允许（互调 idle worker，即使 readonly）
        res = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "send", WorkerId = w.WorkerId, Text = "peer" }, _h.WorkerCaller(w.WorkerId));
        Assert.True(res.Ok);
        await TestUtil.UntilAsync(() => !_h.Service.Sessions(w.WorkerId).Single().Busy, what: "idle");
    }

    [Fact]
    public void Tool_RunWorkflow_WorkerCaller_Forbidden()
    {
        var w = _h.CreateWorker();
        var res = _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "run_workflow", PresetId = "default-chain" }, _h.WorkerCaller(w.WorkerId)).GetAwaiter().GetResult();
        Assert.False(res.Ok);
        Assert.Equal(ErrorCodes.ForbiddenMode, res.Error!.Code);
        Assert.Contains("primary-only", res.Error.Message);
    }

    [Fact]
    public async Task Tool_RunWorkflow_Unwired_WorkflowValidation()
    {
        var res = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "run_workflow", PresetId = "x" }, _h.McpPrimary());
        Assert.False(res.Ok);
        Assert.Equal(ErrorCodes.WorkflowValidation, res.Error!.Code);
    }

    [Fact]
    public async Task Tool_RunWorkflow_Wired_McpPrimaryDefaultsAsync()
    {
        JsonObject? captured = null;
        _h.Service.SetWorkflowRunner(req =>
        {
            captured = new JsonObject
            {
                ["wait"] = req.Wait,
                ["notifyPrimary"] = req.NotifyPrimary,
                ["timeoutMs"] = req.TimeoutMs,
                ["input"] = req.Input,
                ["status"] = "running",
            };
            return Task.FromResult<JsonObject?>(captured);
        });
        var res = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs
        {
            Mode = "run_workflow", PresetId = "default-chain", Input = "go",
        }, _h.McpPrimary());
        Assert.True(res.Ok);
        var data = Assert.IsType<JsonObject>(res.Data);
        Assert.False(data["wait"]!.GetValue<bool>()); // MCP Primary 默认 wait:false
        Assert.True(data["notifyPrimary"]!.GetValue<bool>());

        // HTTP 默认 wait:true
        await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs
        {
            Mode = "run_workflow", PresetId = "default-chain",
        }, new ToolCallerContext { CallerRole = "primary", CallerChannel = "http", WorkspaceId = TestHarness.WsId });
        Assert.True(captured!["wait"]!.GetValue<bool>());
    }

    [Fact]
    public void Tool_List_ScopedToCallerWorkspace()
    {
        _h.Registry.Register("ws-2", Path.Combine(_h.TempDir, "ws2"));
        _h.CreateWorker("echo", WorkerDutyId.Designer); // ws-1
        _h.Service.Create("ws-2", "echo2", WorkerDutyId.Reviewer, null, false, null, "panel");

        var res = _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "list" }, _h.McpPrimary()).GetAwaiter().GetResult();
        var data = Assert.IsType<JsonObject>(res.Data);
        Assert.Equal(1, data["workers"]!.AsArray().Count); // 窗口 A 的 primary 拿不到 ws-2 的 worker
        Assert.Equal(WorkerDutyId.Designer, data["workers"]![0]!["duty"]!.GetValue<string>());

        // 面板（跨区合法通道，不带 workspaceId）看全部
        var res2 = _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "list" },
            new ToolCallerContext { CallerRole = "primary", CallerChannel = "panel", WorkspaceId = null }).GetAwaiter().GetResult();
        var data2 = Assert.IsType<JsonObject>(res2.Data);
        Assert.Equal(2, data2["workers"]!.AsArray().Count);
    }

    [Fact]
    public async Task Tool_Sessions_And_Wait()
    {
        var w = _h.CreateWorker();
        var res = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "sessions", WorkerId = w.WorkerId }, _h.McpPrimary());
        Assert.True(res.Ok);

        var resWait = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs
        {
            Mode = "wait", WorkerId = w.WorkerId, NotifyMode = "none",
        }, _h.McpPrimary());
        Assert.True(resWait.Ok);
        var data = Assert.IsType<WorkerWaitData>(resWait.Data);
        Assert.Equal(w.WorkerId, data.WorkerId);
        Assert.True(data.Waited);
    }

    [Fact]
    public async Task Tool_Stop_WorkerNotFound_And_PanelStopClearsLastUsed()
    {
        var res = await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "stop", WorkerId = "w_nope" }, _h.McpPrimary());
        Assert.Equal(ErrorCodes.WorkerNotFound, res.Error!.Code);

        // 面板创建写 lastUsed；面板删除且无同 duty 存活 → RemoveLastUsed
        var w = _h.CreateWorker("echo", WorkerDutyId.Reviewer);
        Assert.NotNull(_h.Config.GetLastUsed()!["reviewer"]);
        _h.Service.Stop(w.WorkerId, force: false);
        await TestUtil.UntilAsync(() => _h.Service.BuildState(null).Workers.Count == 0, what: "removed");
        Assert.Null(_h.Config.GetLastUsed()!["reviewer"]);
    }

    [Fact]
    public async Task Tool_Stop_McpKeepsLastUsed()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Reviewer);
        Assert.NotNull(_h.Config.GetLastUsed()!["reviewer"]);
        await _h.Service.HandleWorkersToolAsync(new WorkersToolArgs { Mode = "stop", WorkerId = w.WorkerId }, _h.McpPrimary());
        await TestUtil.UntilAsync(() => _h.Service.BuildState(null).Workers.Count == 0, what: "removed");
        // MCP stop 保留 lastUsed（restore last exit set）
        Assert.NotNull(_h.Config.GetLastUsed()!["reviewer"]);
    }

    // ─── workflow 派发接缝 ───

    [Fact]
    public async Task WorkflowDispatch_AgentAsync_ReusesIdleWorker()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Designer);
        var result = await _h.Service.AgentAsync("wf-design", "design the login page", WorkerDutyId.Designer,
            label: null, phase: null, outputSchema: null, capabilityMode: null, runLogPath: "", CancellationToken.None);
        Assert.Equal(w.WorkerId, result["agent_id"]!.GetValue<string>());
        Assert.True(result["success"]!.GetValue<bool>());
        Assert.False(result["skipped"]!.GetValue<bool>());
        Assert.Equal(0, result["tokens_used"]!.GetValue<long>()); // 恒 0（TS stub 语义）
        Assert.StartsWith("[workflow:wf-design · agent:1 designer]", _h.ManagerForWorker(w.WorkerId).Prompts[0].Text);
        // 只注入 workflow 前缀 prompt（skipDutyCompose）
        Assert.Contains("[ChatACP Worker · Designer/设计师]", _h.ManagerForWorker(w.WorkerId).Prompts[0].Text);
    }

    [Fact]
    public async Task WorkflowDispatch_AgentAsync_SkipsWhenNoIdleWorker()
    {
        var result = await _h.Service.AgentAsync("wf-x", "task", WorkerDutyId.Reviewer,
            null, null, null, null, "", CancellationToken.None);
        Assert.True(result["skipped"]!.GetValue<bool>());
        Assert.False(result["success"]!.GetValue<bool>());
        Assert.Contains("PRIMARY_CREATE_LOCKED", result["last_error"]!.GetValue<string>());
    }

    [Fact]
    public async Task WorkflowDispatch_AgentAsync_SchemaAndLogPathComposed()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Developer);
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["ok"] = new JsonObject { ["type"] = "boolean" } },
        };
        var result = await _h.Service.AgentAsync("wf-y", "write it", WorkerDutyId.Developer,
            label: "step-2", phase: null, outputSchema: schema, capabilityMode: "read-only",
            runLogPath: @"D:\ws\.vscode\workers\workflow-wf-y-sv-x.md", CancellationToken.None);
        Assert.True(result["success"]!.GetValue<bool>());
        var prompt = _h.ManagerForWorker(w.WorkerId).Prompts[0].Text;
        Assert.StartsWith("[workflow:wf-y · agent:1 developer step-2]", prompt);
        Assert.Contains("capability_mode=read-only：", prompt);
        Assert.Contains("不要写文件。", prompt);
        Assert.Contains("只输出符合以下 JSON Schema 的 JSON 对象：", prompt);
        Assert.Contains("[workflow 日志] 当前 workflow 运行日志（含各步骤导出文件路径）：", prompt);
    }

    [Fact]
    public void WorkflowDispatch_ListIdleWorkers_FiltersByDuty()
    {
        _h.CreateWorker("echo", WorkerDutyId.Designer);
        _h.CreateWorker("echo2", WorkerDutyId.Developer);
        var idle = _h.Service.ListIdleWorkers(TestHarness.WsId, WorkerDutyId.Developer);
        Assert.Single(idle);
        Assert.Equal(WorkerDutyId.Developer, idle[0].Duty);
    }

    [Fact]
    public async Task WorkflowDispatch_HostTool_ReadWriteAndUnknown()
    {
        var read = await _h.Service.HostToolAsync("read_file",
            new JsonObject { ["path"] = "missing.txt" }, CancellationToken.None);
        Assert.False(read["exists"]!.GetValue<bool>());

        var write = await _h.Service.HostToolAsync("write_file",
            new JsonObject { ["path"] = "notes/a.md", ["content"] = "hello" }, CancellationToken.None);
        Assert.True(write["ok"]!.GetValue<bool>());
        Assert.True(File.Exists(write["path"]!.GetValue<string>()));

        // write_file 收紧 developer 门闩 — 但路径以 workspace 为界，区外拒绝
        var err = await Assert.ThrowsAsync<WorkerServerException>(() =>
            _h.Service.HostToolAsync("write_file",
                new JsonObject { ["path"] = @"C:\Windows\x.md", ["content"] = "x" }, CancellationToken.None));
        Assert.Equal(ErrorCodes.WriteOutsideWorkspace, err.Code);

        // 未知工具 → UNKNOWN_TOOL
        var unknownErr = await Assert.ThrowsAsync<WorkerServerException>(async () =>
            await _h.Service.HostToolAsync("teleport", new JsonObject(), CancellationToken.None));
        Assert.Equal(ErrorCodes.UnknownTool, unknownErr.Code);

        var git = await _h.Service.HostToolAsync("git_diff_since",
            new JsonObject { ["since"] = "HEAD~1" }, CancellationToken.None);
        Assert.True(git.ContainsKey("diff"));
    }
}
