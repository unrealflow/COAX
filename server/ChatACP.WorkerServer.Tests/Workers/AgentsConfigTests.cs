using ChatACP.WorkerServer.Core;
using Xunit;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 6) AgentsConfig：临时 agents.json（含未知键 wci.llm.apiKey）patch lastUsed 后未知键仍在；
//    CAS 冲突重试；workflow last 指针；normalize 视图；GetAgent 映射；热生效事件。
public class AgentsConfigTests : IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    [Fact]
    public void PatchLastUsed_PreservesUnknownKeys()
    {
        _h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", "echo:designer", "model-a");
        var raw = File.ReadAllText(_h.ConfigPath);
        // typed 反序列化整写会丢掉 wci.llm.apiKey —— JsonNode 原文 patch 必须保留
        Assert.Contains("sk-test-DO-NOT-LOSE", raw);
        Assert.Contains("\"uiTheme\": \"nova\"", raw);
        Assert.Contains("\"defaultAgent\": \"echo\"", raw);
        var root = JsonNode.Parse(raw)!.AsObject();
        Assert.Equal("echo", root["workers"]!["lastUsed"]!["designer"]!["agentName"]!.GetValue<string>());
        Assert.Equal("echo:designer", root["workers"]!["lastUsed"]!["designer"]!["label"]!.GetValue<string>());
    }

    [Fact]
    public void PatchLastUsed_MergesOverPrevious()
    {
        _h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", "label-1", "model-a");
        // 单字段更新（set_model）：agentName 传空 = 保留，label 传 null = 保留
        _h.Config.PatchLastUsed(WorkerDutyId.Designer, "", null, "model-b");
        var entry = _h.Config.GetLastUsed()!["designer"]!.AsObject();
        Assert.Equal("echo", entry["agentName"]!.GetValue<string>());
        Assert.Equal("label-1", entry["label"]!.GetValue<string>());
        Assert.Equal("model-b", entry["modelId"]!.GetValue<string>());
    }

    [Fact]
    public void RemoveLastUsed_RemovesOnlyTargetDuty()
    {
        _h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", null, null);
        _h.Config.PatchLastUsed(WorkerDutyId.Reviewer, "echo2", null, null);
        _h.Config.RemoveLastUsed(WorkerDutyId.Designer);
        var lastUsed = _h.Config.GetLastUsed()!;
        Assert.Null(lastUsed["designer"]);
        Assert.Equal("echo2", lastUsed["reviewer"]!["agentName"]!.GetValue<string>());
        // 未知键仍在
        Assert.Contains("sk-test-DO-NOT-LOSE", File.ReadAllText(_h.ConfigPath));
    }

    [Fact]
    public void PatchWorkflowLast_RoundTripAndClear()
    {
        _h.Config.PatchWorkflowLast(new JsonObject { ["scriptFile"] = "workspace:chain", ["updatedAt"] = 12345L });
        var last = _h.Config.GetWorkflowLast();
        Assert.NotNull(last);
        Assert.Equal("workspace:chain", last!["scriptFile"]!.GetValue<string>());
        Assert.Equal(12345L, last["updatedAt"]!.GetValue<long>());

        // 删除当前项 → unlink 后写 last.cleared（null 值键 = 移除）
        _h.Config.PatchWorkflowLast(new JsonObject { ["scriptFile"] = null, ["cleared"] = true });
        last = _h.Config.GetWorkflowLast();
        Assert.Null(last!["scriptFile"]);
        Assert.True(last["cleared"]!.GetValue<bool>());
    }

    [Fact]
    public void GetAgent_MapsEntry()
    {
        var entry = _h.Config.GetAgent("echo");
        Assert.NotNull(entry);
        Assert.Equal("echo", entry!.Name);
        Assert.Equal("node", entry.Command);
        Assert.Equal(["echo.mjs"], entry.Args);
        Assert.Null(_h.Config.GetAgent("missing"));
    }

    [Fact]
    public void GetAgentNames_ListsAgents()
    {
        var names = _h.Config.GetAgentNames();
        Assert.Contains(names, n => n.Name == "echo" && n.DisplayName == "echo" && !n.Virtual);
        Assert.Contains(names, n => n.Name == "echo2");
    }

    [Fact]
    public void WorkersView_Normalize()
    {
        var view = _h.Config.Workers;
        Assert.True(view.Enabled);
        Assert.Equal(0, view.MaxWorkers);
        Assert.Equal("confirm", view.DirtyFilePolicy);
        Assert.Equal("readonly", view.InjectMcpToWorkers);
        Assert.True(view.InjectMcpToPrimary);
        Assert.False(view.RestoreLastUsedOnOpen);
        Assert.Equal("workers", view.McpToolName);
    }

    [Fact]
    public void WorkersView_ServerSubBlockPassthrough()
    {
        var path = Path.Combine(_h.TempDir, "agents-server.json");
        File.WriteAllText(path, """
            {
              "agents": { "echo": { "command": "node", "args": ["a"] } },
              "workers": {
                "enabled": true,
                "maxWorkers": 3,
                "dirtyFilePolicy": "block",
                "server": { "enabled": true, "port": 8123, "permissionTimeoutMs": 42, "fallbackLocal": true }
              }
            }
            """);
        using var cfg = new ChatACP.WorkerServer.Core.Config.AgentsConfig(path);
        var view = cfg.Workers;
        Assert.Equal(3, view.MaxWorkers);
        Assert.Equal("block", view.DirtyFilePolicy);
        Assert.True(view.Server["enabled"]!.GetValue<bool>());
        Assert.Equal(8123, view.Server["port"]!.GetValue<int>());
        Assert.Equal(42, view.Server["permissionTimeoutMs"]!.GetValue<int>());
    }

    [Fact]
    public async Task CasConflict_ExternalWriter_RetriesAndLands()
    {
        // 外部并发整写（模拟插件进程），patch 必须检测冲突并重试
        var stopExternal = new CancellationTokenSource();
        var external = Task.Run(async () =>
        {
            var i = 0;
            while (!stopExternal.IsCancellationRequested)
            {
                try
                {
                    var raw = await File.ReadAllTextAsync(_h.ConfigPath);
                    var node = JsonNode.Parse(raw)!.AsObject();
                    node["theme"] = new JsonObject { ["uiTheme"] = $"nova-{i}" };
                    File.WriteAllText(_h.ConfigPath, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
                    i++;
                }
                catch { /* 外部写坏一次也无所谓 */ }
                try { await Task.Delay(3, stopExternal.Token); } catch (OperationCanceledException) { break; }
            }
        });
        await Task.Delay(30); // 保证与 patch 重叠

        // 有界重试到「至少一次 CAS 冲突」再收口：外部写与 patch 的交错取决于调度，
        // 固定 30 次在并行负载下会抖（本用例既有 flake 的根因）。冲突一旦被观测到，
        // 后续断言与固定次数版本一致。
        var conflictsBefore = _h.Config.CasConflicts;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var attempts = 0;
        while (DateTime.UtcNow < deadline && attempts < 400)
        {
            try
            {
                _h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", $"cas-label-{attempts}", null);
            }
            catch (WorkerServerException err) when (err.Code == ErrorCodes.Busy)
            {
                // 3 次重试都撞上 → 下轮再试（外部写仍在进行）
            }
            attempts++;
            if (_h.Config.CasConflicts > conflictsBefore) break;
            await Task.Delay(1);
        }
        stopExternal.Cancel();
        await external;
        // 外部写停后再落一次 patch（racy 期最后一块外部整写可能盖掉 patch，最后写者胜）
        _h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", "cas-label-final", null);

        // 最终态：lastUsed 存在且文件仍是合法 JSON（未知键未丢）
        var final = JsonNode.Parse(await File.ReadAllTextAsync(_h.ConfigPath))!.AsObject();
        Assert.Equal("echo", final["workers"]!["lastUsed"]!["designer"]!["agentName"]!.GetValue<string>());
        Assert.Equal("sk-test-DO-NOT-LOSE", final["wci"]!["llm"]!["apiKey"]!.GetValue<string>());
        Assert.True(_h.Config.CasConflicts > 0, "expected at least one CAS conflict during concurrent writes");
    }

    [Fact]
    public void Patch_OnTruncatedExternalWrite_DoesNotClobberUnknownKeys()
    {
        // 模拟外部整写的截断窗口：文件此刻不是合法 JSON（含密钥的原文被截掉一半）。
        // patch 必须以 Busy 失败；若按空对象落盘，wci.llm.apiKey 会被整文件抹掉。
        var full = File.ReadAllText(_h.ConfigPath);
        var truncated = full[..(full.Length / 2)];
        File.WriteAllText(_h.ConfigPath, truncated);

        var err = Assert.Throws<WorkerServerException>(() =>
            _h.Config.PatchLastUsed(WorkerDutyId.Designer, "echo", "cas-label", null));
        Assert.Equal(ErrorCodes.Busy, err.Code);
        Assert.Equal(truncated, File.ReadAllText(_h.ConfigPath));
    }

    [Fact]
    public async Task OnChanged_FiresAfterExternalWrite()
    {
        var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Config.OnChanged += () => fired.TrySetResult(true);
        await Task.Delay(100); // watcher 起稳
        var raw = await File.ReadAllTextAsync(_h.ConfigPath);
        var node = JsonNode.Parse(raw)!.AsObject();
        node["agents"]!["echo3"] = new JsonObject { ["command"] = "node", ["args"] = new JsonArray("e3.mjs") };
        await File.WriteAllTextAsync(_h.ConfigPath, node.ToJsonString() + "\n");
        var done = await Task.WhenAny(fired.Task, Task.Delay(8000)) == fired.Task;
        Assert.True(done, "OnChanged did not fire after external write");
        Assert.NotNull(_h.Config.GetAgent("echo3"));
    }

    [Fact]
    public void MissingFile_BehavesLikeEmptyConfig()
    {
        var path = Path.Combine(_h.TempDir, "not-exist.json");
        using var cfg = new ChatACP.WorkerServer.Core.Config.AgentsConfig(path);
        Assert.Null(cfg.GetAgent("echo"));
        Assert.Empty(cfg.GetAgentNames());
        Assert.False(cfg.Workers.Enabled);
        // patch 到缺失文件 → 从空对象创建
        cfg.PatchLastUsed(WorkerDutyId.Designer, "echo", null, null);
        Assert.NotNull(cfg.GetLastUsed());
        Assert.True(File.Exists(path));
    }
}
