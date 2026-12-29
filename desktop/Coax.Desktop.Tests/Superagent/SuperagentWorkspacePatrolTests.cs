using System;
using System.Collections.Generic;
using Coax.Desktop.Services.Superagent;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 「全部工作区巡检」卡片正文：运行中 / 已完成未查看会话与无活动工作区清单（2026-12-16）。
/// </summary>
public sealed class SuperagentWorkspacePatrolTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-16T23:30:00+08:00");

    /// <summary>卡片按本机时区显示会话时间；期望值也必须过同一转换，否则 UTC runner 与 UTC+8 本机结果不同。</summary>
    private static string Local(string iso) =>
        DateTimeOffset.Parse(iso).ToLocalTime().ToString("MM-dd HH:mm");

    [Fact]
    public void Build_Lists_Running_And_Completed_Unread_Sessions_Per_Workspace()
    {
        var report = SuperagentWorkspacePatrol.Build(
        [
            new SuperagentPatrolWorkspace("COAX", [
                new SuperagentRecentSessionInfo("run-1", "正在改标题栏", DateTimeOffset.Parse("2026-12-16T23:20:00+08:00"),
                    Busy: true, Unread: 0, Status: "running"),
                new SuperagentRecentSessionInfo("done-1", "已完成未点开", DateTimeOffset.Parse("2026-12-16T22:00:00+08:00"),
                    Busy: false, Unread: 2, Status: "unread"),
                new SuperagentRecentSessionInfo("seen-1", "已读会话", DateTimeOffset.Parse("2026-12-16T21:00:00+08:00")),
            ]),
            new SuperagentPatrolWorkspace("ChatACP", []),
            new SuperagentPatrolWorkspace("dsh", [
                new SuperagentRecentSessionInfo("idle-1", "旧会话", DateTimeOffset.Parse("2026-12-15T10:00:00+08:00")),
            ]),
        ], Now);

        Assert.Contains("## 工作区巡检 2026-12-16 23:30", report);
        Assert.Contains("### COAX（运行中 1 / 已完成未查看 1）", report);
        Assert.Contains("运行中：", report);
        Assert.Contains($"- 正在改标题栏（run-1，{Local("2026-12-16T23:20:00+08:00")}）", report);
        Assert.Contains("已完成未查看：", report);
        Assert.Contains($"- 已完成未点开（done-1，{Local("2026-12-16T22:00:00+08:00")}）", report);
        Assert.DoesNotContain("已读会话", report);
        Assert.Contains("无活动工作区：ChatACP、dsh", report);
    }

    [Fact]
    public void Build_Reports_No_Activity_When_All_Workspaces_Are_Idle()
    {
        var report = SuperagentWorkspacePatrol.Build(
        [
            new SuperagentPatrolWorkspace("A", []),
            new SuperagentPatrolWorkspace("B", []),
        ], Now);

        Assert.Contains("没有正在运行或已完成未查看的会话。", report);
        Assert.Contains("无活动工作区：A、B", report);
    }

    [Fact]
    public void Session_Metadata_Has_No_Body_Field()
    {
        // 记录只暴露元数据字段：会话正文没有入口（防止后续把 Text 之类的字段加回来）。
        Assert.Null(typeof(SuperagentRecentSessionInfo).GetProperty("Text"));
        Assert.Null(typeof(SuperagentRecentSessionInfo).GetProperty("Body"));
    }
}
