using System;
using System.Collections.Generic;
using System.Linq;
using ChatACP.WorkerServer.Core;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>InspectorViewModel 的通道投影 / 时间线 / 日志与 F8 审计展示（plan §2.3 第 5 步）。</summary>
public sealed class InspectorViewModelTests
{
    private sealed class FakeHost : IInspectorHost
    {
        public IUiDispatcher Ui { get; } = new SynchronousUiDispatcher();
        public List<SessionRuntime> Sessions { get; } = [];
        public IReadOnlyList<SessionRuntime> SessionRuntimes => Sessions;
        public SessionRuntime? ActiveSession { get; set; }
        public bool IsBusy { get; set; }
        public bool InspectorOpen { get; set; } = true;
        public bool RuntimeBuilt { get; set; } = true;
        public string? WireLogPath { get; set; }
        public List<WorkerListItem> Workers { get; } = [];
        public List<string> Toasts { get; } = [];
        public List<string> Copies { get; } = [];

        public IReadOnlyList<WorkerListItem> ListWorkers() => Workers;
        public string ChannelIdFor(SessionRuntime runtime) => "primary:" + runtime.LocalId;
        public void ShowToast(string text) => Toasts.Add(text);
        public void CopyText(string text) => Copies.Add(text);
    }

    private static SessionRuntime NewSession(string localId) =>
        new(new SynchronousUiDispatcher()) { LocalId = localId, Session = null! };

    [Fact]
    public void RefreshChannels_ListsSessionsAppAndAudit()
    {
        var host = new FakeHost();
        host.Sessions.Add(NewSession("a"));
        var inspector = new InspectorViewModel(host);

        inspector.RefreshChannels();

        Assert.Equal(["primary:a", InspectorViewModel.AppChannelId, InspectorViewModel.AuditChannelId],
            inspector.InsChannels.Select(c => c.Id).ToArray());
        Assert.Equal("session", inspector.InsChannels[0].Kind);
        Assert.Null(inspector.SelectedInsChannel);
        Assert.True(inspector.NoInsSelection);
        Assert.Equal("ok", inspector.InsStateKey);
        Assert.Contains("3 channels", inspector.InsCountsText);
    }

    [Fact]
    public void RefreshChannels_EmptyWorkspaceHasPlaceholderPrimary()
    {
        var host = new FakeHost { RuntimeBuilt = false };
        var inspector = new InspectorViewModel(host);

        inspector.RefreshChannels();

        Assert.Equal(["primary", InspectorViewModel.AppChannelId],
            inspector.InsChannels.Select(c => c.Id).ToArray());
        Assert.Equal("Agent not started", inspector.InsChannels[0].Sub);
    }

    [Fact]
    public void Append_RoutesIntoSelectedTimelineAndCounts()
    {
        var host = new FakeHost();
        host.Sessions.Add(NewSession("a"));
        var inspector = new InspectorViewModel(host);
        inspector.RefreshChannels();
        inspector.SelectInsChannelCommand.Execute(inspector.InsChannels[0]);

        inspector.Append(new WireLine("primary:a", "12:00:00", "←", "session/update", "一"));
        inspector.Append(new WireLine("primary:a", "12:00:01", "→", "result/error", "二") { IsError = true });

        Assert.Equal(2, inspector.WireLines.Count);
        Assert.Equal("二", inspector.WireLines[0].Msg);
        Assert.Equal(2, inspector.InsChannels[0].Count);
        Assert.Equal(1, inspector.InsSteps.Single(s => s.Label == "Errors").Count);
        Assert.False(inspector.InsTimelineEmpty);
        Assert.True(inspector.HasInsEvents);
    }

    [Fact]
    public void AppendDiagnostic_LandsInAppChannelAndDiagnostics()
    {
        var host = new FakeHost();
        var inspector = new InspectorViewModel(host);
        inspector.RefreshChannels();
        inspector.SelectInsChannelCommand.Execute(
            inspector.InsChannels.Single(c => c.Id == InspectorViewModel.AppChannelId));

        inspector.AppendDiagnostic("连接失败", "error");
        inspector.AppendDiagnostic("协议通知", "vendor");
        inspector.AppendDiagnostic("权限自动允许", "permission");
        inspector.AppendDiagnostic("普通日志", "bridge");

        Assert.Equal(4, inspector.Diagnostics.Count);
        Assert.Equal("普通日志", inspector.Diagnostics[0].Text);
        Assert.Equal(4, inspector.WireLines.Count);
        Assert.True(inspector.WireLines.Single(l => l.Msg == "连接失败").IsError);
        Assert.False(inspector.WireLines.Single(l => l.Msg == "协议通知").IsError);
        Assert.False(inspector.WireLines.Single(l => l.Msg == "权限自动允许").IsError);
        Assert.False(inspector.WireLines.Single(l => l.Msg == "普通日志").IsError);
    }

    [Theory]
    [InlineData("error", "error")]
    [InlineData("vendor", "debug")]
    [InlineData("permission", "info")]
    [InlineData("wire", "trace")]
    [InlineData("ui", "debug")]
    [InlineData("bridge", "info")]
    public void DiagnosticCategoryLevels_MatchLogClassification(string category, string level)
    {
        Assert.Equal(level, MainWindowViewModel.LevelOfCategory(category));
    }

    [Fact]
    public void NoteAudit_LandsInAuditChannelWithOutcome()
    {
        var host = new FakeHost();
        host.Sessions.Add(NewSession("a"));
        var inspector = new InspectorViewModel(host);
        inspector.RefreshChannels();
        var audit = inspector.InsChannels.Single(c => c.Id == InspectorViewModel.AuditChannelId);
        inspector.SelectInsChannelCommand.Execute(audit);

        inspector.NoteAudit(new McpAuditEntry(1, "primary", "chatacp-tools", "browser", "denied",
            "write-capability", ["url"], 42, 7));

        var line = inspector.WireLines.Single();
        Assert.Equal("browser", line.Method);
        Assert.Equal("denied", line.Badge);
        Assert.Contains("chatacp-tools/browser", line.Msg);
        Assert.Contains("write-capability", line.Msg);
        Assert.True(line.IsError);
        Assert.Equal(1, audit.Count);
        // 头部状态只跟会话 / worker 状态点走：审计行不把整块面板染红。
        Assert.Equal("ok", inspector.InsStateKey);
    }

    [Fact]
    public void RefreshChannelsLight_AddsAndPrunesWorkers()
    {
        var host = new FakeHost();
        host.Sessions.Add(NewSession("a"));
        var inspector = new InspectorViewModel(host);
        inspector.RefreshChannels();
        var auditIndex = inspector.InsChannels.Select(c => c.Kind).ToList().IndexOf("mcp");

        host.Workers.Add(new WorkerListItem { WorkerId = "w1", Label = "设计师", Duty = "designer", Status = "running", Busy = true });
        inspector.RefreshChannelsLight();
        Assert.Equal(InspectorViewModel.WorkerPrefix + "w1", inspector.InsChannels[1].Id);
        Assert.Equal("running", inspector.InsChannels[1].DotKey);
        // worker 行插在「运行日志 / MCP 审计」之前。
        var workerIndex = inspector.InsChannels.Select(c => c.Kind).ToList().IndexOf("worker");
        Assert.True(workerIndex < auditIndex);

        host.Workers.Clear();
        inspector.RefreshChannelsLight();
        Assert.DoesNotContain(inspector.InsChannels, c => c.Kind == "worker");
    }

    [Fact]
    public void ClearInsChannel_EmptiesTimelineButKeepsChannel()
    {
        var host = new FakeHost();
        var inspector = new InspectorViewModel(host);
        inspector.RefreshChannels();
        var app = inspector.InsChannels.Single(c => c.Id == InspectorViewModel.AppChannelId);
        inspector.SelectInsChannelCommand.Execute(app);
        inspector.AppendDiagnostic("一", "ui");

        inspector.ClearInsChannelCommand.Execute(null);

        Assert.Empty(inspector.WireLines);
        Assert.Equal(0, app.Count);
        Assert.True(inspector.InsTimelineEmpty);
        Assert.Contains("Cleared", inspector.InsFooterNote);
    }

    [Fact]
    public void CopyInsTimeline_WritesTsvThroughHost()
    {
        var host = new FakeHost();
        var inspector = new InspectorViewModel(host);
        inspector.RefreshChannels();
        inspector.SelectInsChannelCommand.Execute(
            inspector.InsChannels.Single(c => c.Id == InspectorViewModel.AppChannelId));
        inspector.AppendDiagnostic("一", "ui");

        inspector.CopyInsTimelineCommand.Execute(null);

        var copied = Assert.Single(host.Copies);
        Assert.EndsWith("\tui\t\t一", copied);
        Assert.Single(host.Toasts);
        Assert.Contains("Copied", inspector.InsFooterNote);
    }

    [Fact]
    public void Reset_DropsChannelsForWorkspaceSwitch()
    {
        var host = new FakeHost();
        host.Sessions.Add(NewSession("a"));
        var inspector = new InspectorViewModel(host);
        inspector.RefreshChannels();
        inspector.Append(new WireLine("primary:a", "12:00:00", "←", "notification", "一"));
        Assert.Equal(1, inspector.BufferCount);

        inspector.Reset();

        Assert.Empty(inspector.InsChannels);
        Assert.Equal(0, inspector.BufferCount);
    }
}
