using System;
using System.Collections.ObjectModel;
using System.IO;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// §3.1 表面路由（<see cref="SuperSurfaceRouting"/>）：切走再切回保留草稿 / 滚动 / 状态 / 用量、
/// 停止键目标、回报图标三态、回报文档归属工作区。
/// </summary>
public sealed class SuperSurfaceRoutingTests : IDisposable
{
    private readonly string _rootA;
    private readonly string _rootB;

    public SuperSurfaceRoutingTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _rootA = Path.Combine(Path.GetTempPath(), "coax-super-surface-a-" + id);
        _rootB = Path.Combine(Path.GetTempPath(), "coax-super-surface-b-" + id);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        try { Directory.Delete(_rootA, true); } catch (Exception) { }
        try { Directory.Delete(_rootB, true); } catch (Exception) { }
    }

    [Fact]
    public void Switching_Surfaces_Preserves_Each_Draft_Scroll_Status_And_Usage()
    {
        var a = NewRuntime("session-a", "会话 A");
        var b = NewRuntime("session-b", "会话 B");
        var sup = NewRuntime("super", "Super agent", superagent: true);

        // A → Super → B → A：每次离开都把输入栏 / 页头值写回该表面自己的运行时。
        SuperSurfaceRouting.Capture(a, new SurfaceSnapshot(
            "草稿 A", false, "错误", "回合失败", "error", "12k", false, "会话 A", Usage(7)));
        SuperSurfaceRouting.Capture(sup, new SurfaceSnapshot(
            "草稿 S", true, "Ready", "Super agent · 全局会话", "ready", "", false, "Super agent", null));
        SuperSurfaceRouting.Capture(b, new SurfaceSnapshot(
            "草稿 B", true, "Ready", "会话 B", "ready", "3k", false, "会话 B", Usage(2)));

        var backToA = SuperSurfaceRouting.Restore(a);
        Assert.Equal("草稿 A", backToA.DraftText);
        Assert.False(backToA.AtBottom);
        Assert.Equal("error", backToA.StatusState);
        Assert.Equal("12k", backToA.UsageText);
        Assert.Equal(7, backToA.TurnUsage?.TotalTokens);

        var backToSuper = SuperSurfaceRouting.Restore(sup);
        Assert.Equal("草稿 S", backToSuper.DraftText);
        Assert.True(backToSuper.AtBottom);
        Assert.Equal("Super agent", backToSuper.Title);
        Assert.Null(backToSuper.TurnUsage);

        var backToB = SuperSurfaceRouting.Restore(b);
        Assert.Equal("草稿 B", backToB.DraftText);
        Assert.Equal(2, backToB.TurnUsage?.TotalTokens);
    }

    [Fact]
    public void Capture_Does_Not_Override_Runtime_Busy()
    {
        var runtime = NewRuntime("session-a", "会话 A");
        Assert.True(runtime.TryBeginTurn(out var token));
        SuperSurfaceRouting.Capture(runtime, new SurfaceSnapshot(
            "草稿", true, "Ready", "会话 A", "ready", "", false, "会话 A", null));
        Assert.True(runtime.Busy);
        Assert.True(runtime.EndTurn(token));
        Assert.False(runtime.Busy);
    }

    [Fact]
    public void Unread_Accumulates_Off_Surface_And_Clears_On_Surface()
    {
        var runtime = NewRuntime("super", "Super agent", superagent: true);
        SuperSurfaceRouting.RowArrived(runtime, superSurfaceActive: false);
        SuperSurfaceRouting.RowArrived(runtime, superSurfaceActive: false);
        Assert.Equal(2, runtime.Unread);

        SuperSurfaceRouting.RowArrived(runtime, superSurfaceActive: true);
        Assert.Equal(0, runtime.Unread);

        SuperSurfaceRouting.RowArrived(runtime, superSurfaceActive: false);
        Assert.Equal(1, runtime.Unread);
        SuperSurfaceRouting.MarkSeen(runtime);
        Assert.Equal(0, runtime.Unread);
    }

    [Fact]
    public void RowsArrived_CountsBatch_AndClearsOnSurface()
    {
        var runtime = NewRuntime("super", "Super agent", superagent: true);
        SuperSurfaceRouting.RowsArrived(runtime, 3, superSurfaceActive: false);
        Assert.Equal(3, runtime.Unread);
        SuperSurfaceRouting.RowsArrived(runtime, 5, superSurfaceActive: true);
        Assert.Equal(0, runtime.Unread);
    }

    [Fact]
    public void Stop_Routes_To_Super_Only_On_The_Super_Surface()
    {
        Assert.True(SuperSurfaceRouting.RoutesStopToSuper(NewRuntime("super", "Super agent", superagent: true)));
        Assert.False(SuperSurfaceRouting.RoutesStopToSuper(NewRuntime("session-a", "会话 A")));
        Assert.False(SuperSurfaceRouting.RoutesStopToSuper(null));
    }

    /// <summary>页头按钮：Super 表面只操作 Super 自己（历史 / 重载进程 / 导出）；工作区表面走原路径。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Header_Actions_Route_To_Super_Only_On_The_Super_Surface(bool superSurface, bool expected)
    {
        Assert.Equal(expected, SuperSurfaceRouting.RoutesHistoryToSuper(superSurface));
        Assert.Equal(expected, SuperSurfaceRouting.RoutesRestartToSuper(superSurface));
        Assert.Equal(expected, SuperSurfaceRouting.RoutesExportToSuper(superSurface));
    }

    [Theory]
    [InlineData(DispatchedReportPhase.Waiting, "⏳")]
    [InlineData(DispatchedReportPhase.Cancelled, "⊘")]
    [InlineData(DispatchedReportPhase.Reported, "✓")]
    public void Report_Badge_Maps_The_Three_Phases(DispatchedReportPhase phase, string glyph)
    {
        var (actual, tip) = SuperSurfaceRouting.ReportBadge(phase, "提示");
        Assert.Equal(glyph, actual);
        Assert.Equal("提示", tip);
    }

    [Fact]
    public void Report_Badge_Is_Empty_Without_A_Phase()
    {
        var (glyph, tip) = SuperSurfaceRouting.ReportBadge(DispatchedReportPhase.None, "提示");
        Assert.Equal("", glyph);
        Assert.Equal("", tip);
    }

    [Fact]
    public void Report_Path_Resolves_To_Its_Containing_Workspace()
    {
        var report = Path.Combine(_rootB, ".wci", "superagent", "reports", "sess-1-1.md");
        Assert.Equal(Normalized(_rootB),
            SuperSurfaceRouting.WorkspaceForPath(report, [_rootA, _rootB, null]));
        Assert.Null(SuperSurfaceRouting.WorkspaceForPath(report, [_rootA]));

        // 嵌套工作区按最长前缀取更具体的那份。
        var nested = Path.Combine(_rootB, "nested");
        Directory.CreateDirectory(nested);
        var nestedReport = Path.Combine(nested, "reports", "r.md");
        Assert.Equal(Normalized(nested),
            SuperSurfaceRouting.WorkspaceForPath(nestedReport, [_rootB, nested]));
    }

    [Fact]
    public void Returning_From_Super_Swaps_The_Workspace_Draft_And_Send_Target()
    {
        // 窗口适配层回归（不造 MainWindowViewModel）：Super 表面留草稿后点回当前活动会话，
        // 输入框必须换成该会话自己的草稿，发送目标仍是它；再次进 Super 仍恢复 Super 的草稿。
        var host = new FakeComposerHost();
        var composer = new ComposerViewModel(host);
        var workspace = NewRuntime("session-a", "会话 A");
        var super = NewRuntime("super", "Super agent", superagent: true);
        workspace.DraftText = "ws-draft";
        super.DraftText = "super-draft";

        // 进工作区会话，编辑草稿后切进 Super：离开时把编辑写回该会话。
        host.ActiveSession = workspace;
        SuperSurfaceRouting.EnterComposer(composer, workspace);
        Assert.Equal("ws-draft", composer.InputText);
        composer.InputText = "ws-edit";
        SuperSurfaceRouting.Capture(workspace, Snapshot("ws-edit", "会话 A"));
        host.ActiveSession = super;
        SuperSurfaceRouting.EnterComposer(composer, super);
        Assert.Equal("super-draft", composer.InputText);

        // Super 留草稿 → 点回当前活动会话：Super 的草稿不能留在工作区会话的输入框里。
        composer.InputText = "super-draft-2";
        SuperSurfaceRouting.Capture(super, Snapshot("super-draft-2", "Super agent"));
        host.ActiveSession = workspace;
        SuperSurfaceRouting.EnterComposer(composer, workspace);
        Assert.Equal("ws-edit", composer.InputText);
        Assert.NotEqual("super-draft-2", composer.InputText);
        // 发送目标：输入框背后的会话仍是这条工作区会话，回车不会落到 Super 上。
        Assert.Same(workspace, host.ActiveSession);

        // 再进 Super：Super 自己的草稿仍在。
        host.ActiveSession = super;
        SuperSurfaceRouting.EnterComposer(composer, super);
        Assert.Equal("super-draft-2", composer.InputText);
    }

    private static SurfaceSnapshot Snapshot(string draft, string title) => new(
        draft, true, "Ready", title, "ready", "", false, title, null);

    private sealed class FakeComposerHost : IComposerHost
    {
        public string Cwd => @"C:\ws";
        public bool IsBusy { get; set; }
        public bool IsApplyingState { get; set; }
        public SessionRuntime? ActiveSession { get; set; }
        public GrokSession? Session => ActiveSession?.Session;
        public ContextBudget.LiveUsageGate? LiveUsageGate => ActiveSession?.LiveUsageGate;
        public ObservableCollection<ImageAttachment> IdleImages { get; } = [];
        public IReadOnlyList<SessionRuntime> SessionRuntimes => [];
        public bool IsSuperSurface { get; set; }
        public bool SurfaceCommandsRunLocally { get; set; }
        public bool TryExecuteSurfaceCommand(string name) => SurfaceCommandsRunLocally;
        public string? SuperModelName { get; set; }
        public void ApplySuperModel(string displayName) { }
        public void Post(Action action) => action();
        public void PostLoaded(Action action) => action();
        public void ShowToast(string text) { }
        public void AddLog(string text, string category) { }
        public void SetModelText(string value) { }
        public void OnComposerTextChanged(string value) { }
        public void NotifyCanSendChanged() { }
    }

    private static SessionRuntime NewRuntime(string localId, string title, bool superagent = false) =>
        new(new SynchronousUiDispatcher())
        {
            LocalId = localId,
            Title = title,
            IsSuperagent = superagent,
        };

    private static ContextUsage Usage(long totalTokens) =>
        new(null, null, null, totalTokens, null, null, null);

    private static string Normalized(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
