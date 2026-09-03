using ChatACP.WorkerServer.Core;
using Xunit;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Tests.Workers;

// 1) WorkerDuty：4 duty 门闩（WRITE_FORBIDDEN / WRITE_OUTSIDE_WORKSPACE）、
//    composeWorkerSendText 形状、next hop 链。
public class WorkerDutyTests
{
    private static readonly string[] Roots = [@"D:\ws\demo"];

    [Fact]
    public void DutyGate_DesignerBlocked()
    {
        var gate = WorkerDuty.AssertWorkerWriteAllowed(WorkerDutyId.Designer);
        Assert.False(gate.Ok);
        Assert.Equal(ErrorCodes.WriteForbidden, gate.Code);
        Assert.Contains("only developer may write", gate.Message);

        Assert.False(WorkerDuty.AssertWorkerWriteAllowed(WorkerDutyId.Reviewer).Ok);
        Assert.False(WorkerDuty.AssertWorkerWriteAllowed(WorkerDutyId.DesignerReviewer).Ok);
    }

    [Fact]
    public void DutyGate_DeveloperAllowed()
    {
        Assert.True(WorkerDuty.AssertWorkerWriteAllowed(WorkerDutyId.Developer).Ok);
    }

    [Fact]
    public void WorkspaceGate_OutsideRejected()
    {
        var inside = WorkerDuty.AssertWorkerWriteInWorkspace(@"D:\ws\demo\src\main.cs", Roots);
        Assert.True(inside.Ok);

        var outside = WorkerDuty.AssertWorkerWriteInWorkspace(@"C:\Users\x\skills\foo.md", Roots);
        Assert.False(outside.Ok);
        Assert.Equal(ErrorCodes.WriteOutsideWorkspace, outside.Code);
        Assert.Contains("Path is outside workspace", outside.Message);
    }

    [Fact]
    public void WorkspaceGate_EmptyPathRejected()
    {
        var gate = WorkerDuty.AssertWorkerWriteInWorkspace("  ", Roots);
        Assert.False(gate.Ok);
        Assert.Equal(ErrorCodes.WriteOutsideWorkspace, gate.Code);
    }

    [Fact]
    public void ComposeWorkerSendText_Shape()
    {
        var composed = WorkerDuty.ComposeWorkerSendText(WorkerDutyId.Designer, "hello world");
        // inject + \n\n---\n\n + user text
        Assert.Contains("[ChatACP Worker · Designer/设计师] designer:", composed);
        Assert.Contains("Write: forbidden (host blocks). Read/analyze only.", composed);
        Assert.Contains("Stay on duty", composed);
        Assert.Contains("Terminal (prefer first):", composed);
        Assert.EndsWith("\n\n---\n\nhello world", composed);

        // inject only when body empty
        var injectOnly = WorkerDuty.ComposeWorkerSendText(WorkerDutyId.Developer, "  \n ");
        Assert.DoesNotContain("\n\n---\n\n", injectOnly);
        Assert.Contains("Write: workspace only via ACP fs/write_text_file", injectOnly);

        // strip is the inverse
        Assert.Equal("hello world", WorkerDuty.StripDutyInjectPrefix(composed));
    }

    [Fact]
    public void ComposeWorkerSendText_MergedDuty()
    {
        var composed = WorkerDuty.ComposeWorkerSendText(WorkerDutyId.DesignerReviewer, "review this");
        Assert.Contains("[ChatACP Worker · Designer+Reviewer/设计+审查] designer+reviewer:", composed);
        Assert.Contains("read-only, writing is blocked", composed);
    }

    [Fact]
    public void NextHopChain()
    {
        Assert.Equal(WorkerDutyId.Developer, WorkerDuty.NextWorkerDutyHop(WorkerDutyId.Designer));
        Assert.Equal(WorkerDutyId.Reviewer, WorkerDuty.NextWorkerDutyHop(WorkerDutyId.Developer));
        Assert.Equal("primary", WorkerDuty.NextWorkerDutyHop(WorkerDutyId.Reviewer));
        Assert.Equal("primary", WorkerDuty.NextWorkerDutyHop(WorkerDutyId.DesignerReviewer));
    }

    [Fact]
    public void ResolveDuty_FallbackDefault()
    {
        Assert.Equal(WorkerDutyId.Designer, WorkerDuty.ResolveDuty(null));
        Assert.Equal(WorkerDutyId.Designer, WorkerDuty.ResolveDuty("bogus"));
        Assert.Equal(WorkerDutyId.Developer, WorkerDuty.ResolveDuty(" Developer "));
    }

    [Fact]
    public void ChainPathFor_Window()
    {
        Assert.Equal("designer", WorkerService.ChainPathFor(WorkerDutyId.Designer, 1));
        Assert.Equal("designer→developer→reviewer", WorkerService.ChainPathFor(WorkerDutyId.Reviewer, 3));
        Assert.Equal("developer→reviewer", WorkerService.ChainPathFor(WorkerDutyId.Reviewer, 2));
        Assert.Equal("designer+reviewer", WorkerService.ChainPathFor(WorkerDutyId.DesignerReviewer, 2));
    }
}
