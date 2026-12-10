using Coax.Desktop.Services.Contracts;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class CoaxIpcContractTests
{
    [Fact]
    public void AllMessagesAreUniquePerChannelDirection()
    {
        var keys = CoaxIpcContract.Messages
            .Select(m => m.Channel + "/" + m.Direction + "/" + m.Name)
            .ToArray();

        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.All(CoaxIpcContract.Messages, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Channel));
            Assert.False(string.IsNullOrWhiteSpace(m.Direction));
            Assert.False(string.IsNullOrWhiteSpace(m.Name));
        });
    }

    [Fact]
    public void AllMessagesCarryCurrentSchemaVersion()
    {
        Assert.NotEmpty(CoaxIpcContract.Messages);
        Assert.All(CoaxIpcContract.Messages, m => Assert.Equal(CoaxIpcContract.SchemaVersion, m.Version));
    }

    [Fact]
    public void PtyFramesCoverControlAndAttachment()
    {
        var names = CoaxIpcContract.Messages
            .Where(m => m.Channel.StartsWith("pty.", StringComparison.Ordinal))
            .Select(m => m.Name)
            .ToHashSet();

        Assert.Contains(PtyControl.Ping, names);
        Assert.Contains(PtyControl.List, names);
        Assert.Contains(PtyControl.Kill, names);
        Assert.Contains(PtyControl.KillAll, names);
        Assert.Contains(PtyControl.Tail, names);
        Assert.Contains(PtyFrame.Attach, names);
        Assert.Contains(PtyFrame.Journal, names);
        Assert.Contains(PtyFrame.Input, names);
        Assert.Contains(PtyFrame.Resize, names);
        Assert.Contains(PtyFrame.Data, names);
        Assert.Contains(PtyFrame.Exit, names);
    }

    [Fact]
    public void AcpAndHostBridgeAreRegistered()
    {
        var names = CoaxIpcContract.Messages.Select(m => m.Name).ToHashSet();
        Assert.Contains(CoaxIpcContract.Acp.SessionUpdate, names);
        Assert.Contains(CoaxIpcContract.Acp.SessionLoad, names);
        Assert.Contains(HostBridgeContract.RouteCall, names);
        Assert.Contains(HostBridgeContract.RouteHealth, names);
    }

    [Fact]
    public void FrameTerminatorsDoNotCollide()
    {
        Assert.NotEqual(PtyFrame.DataChar, PtyFrame.ExitChar);
        Assert.NotEqual(PtyFrame.DataChar, PtyFrame.JournalChar);
        Assert.NotEqual(PtyFrame.InputChar, PtyFrame.JournalChar);
        Assert.NotEqual(PtyFrame.End, PtyFrame.DataChar);
    }

    [Fact]
    public void HostToolContractMatchesBridgeWhitelist()
    {
        Assert.Equal(
            Coax.Desktop.Services.HostToolBridge.ToolNames.OrderBy(n => n, StringComparer.Ordinal),
            CoaxIpcContract.ToolNames.OrderBy(n => n, StringComparer.Ordinal));
        var advertised = CoaxIpcContract.Messages
            .Where(m => m.Channel == "host.tools")
            .Select(m => m.Name)
            .ToHashSet();
        Assert.Equal(CoaxIpcContract.ToolNames.Count, advertised.Count);
    }
}
