using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;
using System.Text.Json.Nodes;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Workers;

// B5：workers.set_label（面板右键重命名）——改 WorkerSlot.Label + lastUsed[duty].label 持久化。
public class WorkerLabelTests : System.IDisposable
{
    private readonly TestHarness _h = new(TestHarness.BaseAgentsJson);

    public void Dispose() => _h.Dispose();

    [Fact]
    public void SetLabel_UpdatesSlotAndPersistsLastUsed()
    {
        var w = _h.CreateWorker("echo", WorkerDutyId.Designer, label: "old-label");
        // lastUsed[duty].label 初始为创建时的 label
        Assert.Equal("old-label", _h.Config.GetLastUsed()!["designer"]!["label"]!.GetValue<string>());

        _h.Service.SetLabel(w.WorkerId, "new-label");

        var entry = _h.Config.GetLastUsed()!["designer"]!.AsObject();
        Assert.Equal("new-label", entry["label"]!.GetValue<string>());
        // agentName / modelId 不动
        Assert.Equal("echo", entry["agentName"]!.GetValue<string>());
        // 列表项 label 同步
        var listed = _h.Service.HandleWorkersToolAsync(
            new WorkersToolArgs { Mode = "list" }, _h.McpPrimary()).GetAwaiter().GetResult();
        var data = Assert.IsType<JsonObject>(listed.Data);
        var item = data["workers"]!.AsArray()
            .First(x => x!["workerId"]!.GetValue<string>() == w.WorkerId);
        Assert.Equal("new-label", item["label"]!.GetValue<string>());
    }

    [Fact]
    public void SetLabel_EmptyOrTooLong_Throws()
    {
        var w = _h.CreateWorker();
        var err = Assert.Throws<WorkerServerException>(() => _h.Service.SetLabel(w.WorkerId, "  "));
        Assert.Equal(ErrorCodes.MissingParam, err.Code);

        err = Assert.Throws<WorkerServerException>(() => _h.Service.SetLabel(w.WorkerId, new string('x', 61)));
        Assert.Equal(ErrorCodes.InvalidParam, err.Code);
    }
}
