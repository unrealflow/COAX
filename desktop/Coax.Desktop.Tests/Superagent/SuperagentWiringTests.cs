using System;
using System.IO;
using Xunit;

namespace Coax.Desktop.Tests.Superagent;

/// <summary>
/// 接线守卫：窗口 VM 构造函数要触达全局服务，单测不实例化它。这里按仓库既有做法
/// （<c>UiContractTests</c> / <c>ViewModelDependencyTests</c>）扫描源码，盯住「能力存在但没接线」的回归。
/// </summary>
public sealed class SuperagentWiringTests
{
    [Fact]
    public void SuperagentSession_Is_Wired_To_Reset_AutoContinue_On_User_Messages()
    {
        // 行为覆盖在 SuperagentSessionTests（注入 Action 断言用户轮清零 / 自动轮不清零）；
        // 这里只兜底窗口装配处没有把回调接上，避免「能力存在但没接线」再次静默回归。
        var source = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Superagent.cs");
        Assert.Contains("onUserMessage: _superAutoContinue.OnUserMessage", source);
    }

    [Fact]
    public void SuperagentSession_Persist_Failures_Are_Wired_To_Window_Feedback()
    {
        var source = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Superagent.cs");
        Assert.Contains("_superSession.PersistFailed += OnSuperPersistFailed", source);
        Assert.Contains("ShowToast(\"Super agent \" + message)", source);
        Assert.Contains("AddLog(\"Super agent \" + message, \"superagent\")", source);
    }

    [Fact]
    public void TurnSeq_Is_Advanced_Only_By_OnSessionTurnEnd()
    {
        // 回合序号只由 OnSessionTurnEnd（Probes.cs）推进；Send.cs 再自增会让「第 N 轮」翻倍。
        var send = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Send.cs");
        Assert.DoesNotContain("runtime.TurnSeq++", send);
    }

    [Fact]
    public void Every_Return_From_Super_Swaps_The_Composer_Through_One_Entry()
    {
        // P1-N1：从 Super 点回当前活动会话必须与普通切会话同口径换输入栏。
        // 行为覆盖在 SuperSurfaceRoutingTests（草稿 / 发送目标）；这里盯住窗口两条换面路径
        // （ActivateSession 的同一会话分支、ShowSuperSurface）都只走 SuperSurfaceRouting.EnterComposer，
        // 不允许再出现裸 Composer.SwitchToSession 把换面绕开。
        var agent = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Agent.cs");
        Assert.Contains("private void ProjectSessionSurface(SessionRuntime runtime)", agent);
        Assert.Equal(2, Count(agent, "ProjectSessionSurface(runtime)"));
        Assert.Equal(1, Count(agent, "SuperSurfaceRouting.EnterComposer(Composer, runtime)"));
        Assert.DoesNotContain("Composer.SwitchToSession", agent);

        var superagent = Read("desktop", "Coax.Desktop", "ViewModels", "MainWindowViewModel.Superagent.cs");
        Assert.Contains("SuperSurfaceRouting.EnterComposer(Composer, runtime)", superagent);
        Assert.DoesNotContain("Composer.SwitchToSession", superagent);
    }

    private static int Count(string text, string needle)
    {
        var count = 0;
        for (var index = text.IndexOf(needle, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(needle, index + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, Path.Combine(parts)));
    }
}
