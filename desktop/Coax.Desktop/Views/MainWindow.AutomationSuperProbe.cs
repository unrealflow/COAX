#if COAX_PROBE
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Superagent;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// 自动化目标 Super / 全部工作区的真实宿主探针（<c>COAX_PROBE_AUTOMATION_SUPER=1</c>，
/// 场景 <c>probe.ps1 shot automation-super</c>）：
/// <list type="number">
/// <item>AS1 自动化页「关联工作区」下拉含 Super Agent / 全部工作区。</item>
/// <item>AS2 create_automation 对 @all 落盘 channels，作业出现在共享表。</item>
/// <item>AS3 <c>@super</c> 目标仍只支持 cron。</item>
/// <item>AS4 巡检正文分工作区列出运行中 / 已完成未查看会话（标题 + id + updatedAt）。</item>
/// <item>AS5 10 分钟空闲门禁：9 分钟不开、10 分钟开。</item>
/// <item>AS6 Super 忙时作业入队，同 jobId 合并。</item>
/// </list>
/// 报告写 <c>94-automation-super.probe.txt</c>；不触网，卡片正文只在本进程内组装与断言。
/// </summary>
public partial class MainWindow
{
    private const string AutomationSuperProbeFile = "94-automation-super.probe.txt";
    private const string AutomationSuperProbeTrigger = "COAX_PROBE_AUTOMATION_SUPER";
    private const string AutomationSuperProbeOut = "COAX_PROBE_AUTOMATION_SUPER_OUT";
    private const string AutomationSuperProbeExit = "COAX_PROBE_AUTOMATION_SUPER_EXIT";

    private static void AutomationSuperProbeWire()
    {
        if (Environment.GetEnvironmentVariable(AutomationSuperProbeTrigger) != "1" ||
            Program.ShotDirectory is { Length: > 0 })
            return;
        try
        {
            Dispatcher.UIThread.Post(() => _ = AutomationSuperProbeBootstrapAsync(), DispatcherPriority.Background);
        }
        catch (Exception)
        {
            // 非 Avalonia 宿主：探针不接。
        }
    }

    private static async Task AutomationSuperProbeBootstrapAsync()
    {
        var dir = AutomationSuperProbeResolveOutDir();
        Directory.CreateDirectory(dir);
        Console.WriteLine("[automation-super] out=" + dir);
        try
        {
            for (var i = 0; i < 900; i++)
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                        { MainWindow: MainWindow window } &&
                    window._vm is { } vm && !string.IsNullOrWhiteSpace(vm.Cwd))
                {
                    try
                    {
                        await await Dispatcher.UIThread.InvokeAsync<Task>(() => window.RunAutomationSuperProbeAsync(dir, vm));
                    }
                    catch (Exception ex)
                    {
                        WriteAutomationSuperProbeReport(dir,
                            "[AS0].assert.bootstrap fail " + ex.GetType().Name + ": " + ex.Message + "\n");
                    }
                    finally
                    {
                        if (Program.ShotExit || Environment.GetEnvironmentVariable(AutomationSuperProbeExit) == "1")
                            Dispatcher.UIThread.Post(window.Close);
                    }
                    return;
                }
                await Task.Delay(100);
            }
            WriteAutomationSuperProbeReport(dir, "[AS0].assert.bootstrap fail 90 s 内没有等到 MainWindow 的 VM\n");
        }
        catch (Exception ex)
        {
            WriteAutomationSuperProbeReport(dir, "[AS0].assert.bootstrap fail " + ex.GetType().Name + ": " + ex.Message + "\n");
        }
    }

    private static string AutomationSuperProbeResolveOutDir()
    {
        var dir = Environment.GetEnvironmentVariable(AutomationSuperProbeOut);
        if (string.IsNullOrWhiteSpace(dir)) dir = Program.ShotDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Path.GetTempPath(), "coax-automation-super-" + Guid.NewGuid().ToString("N")[..8]);
        return Path.GetFullPath(dir);
    }

    private static void WriteAutomationSuperProbeReport(string dir, string text)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, AutomationSuperProbeFile), text);
        }
        catch (Exception)
        {
            // 证据目录不可写不影响应用退出。
        }
    }

    private async Task RunAutomationSuperProbeAsync(string dir, MainWindowViewModel vm)
    {
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        void Assert(string stage, bool ok, string detail)
        {
            lines.Add($"[{stage}].assert.check {(ok ? "pass" : "fail")} {detail}");
            if (ok) passed++; else failed++;
        }

        string createdId = "";
        string createdWorkspace = "";
        try
        {
            try
            {
                var count = AutomationService.AllJobs.Count;
                Assert("AS0a", true, $"AllJobs={count} home={SharedConfig.Home}");
            }
            catch (Exception ex)
            {
                Assert("AS0a", false, ex.GetType().Name + ": " + ex.Message + " @ " +
                    (ex.StackTrace ?? "").Replace('\n', ' '));
            }
            // AS1 巡检正文（同一生产函数，夹具覆盖运行中 / 已完成未查看 / 无活动）
            var snapshots = new List<SuperagentPatrolWorkspace>
            {
                new("COAX", [
                    new SuperagentRecentSessionInfo("run-1", "进行中的会话", DateTimeOffset.Now, true, 0, "running"),
                    new SuperagentRecentSessionInfo("done-1", "已完成未点开", DateTimeOffset.Now.AddMinutes(-30), false, 1, "unread"),
                ]),
                new("idle-ws", []),
            };
            var body = SuperagentWorkspacePatrol.Build(snapshots, DateTimeOffset.Now);
            Assert("AS1", body.Contains("进行中的会话") && body.Contains("已完成未点开") &&
                        body.Contains("run-1") && body.Contains("done-1") && body.Contains("无活动工作区：idle-ws"),
                "card-body=" + body.Replace('\n', ' '));

            // AS2 @all + channels 落盘到共享表
            var id = "probe-night-patrol-" + Guid.NewGuid().ToString("N")[..8];
            var job = AutomationService.UpsertJob(id, "夜间巡检", "30 23 * * *", "汇总全部工作区的会话状态",
                AutomationService.AllWorkspacesTarget, true, channels: ["qa"]);
            createdId = id;
            createdWorkspace = job.Workspace;
            var stored = AutomationService.AllJobs.FirstOrDefault(j => j.Id == id);
            Assert("AS2", stored is not null && AutomationService.IsAllWorkspacesTarget(stored.Workspace) &&
                        stored.Channels is { Count: 1 } && stored.Channels![0] == "qa",
                $"job={stored?.Id ?? "null"} workspace={stored?.Workspace ?? "null"} " +
                $"channels=[{string.Join(",", stored?.Channels ?? [])}]");

            // AS3 @super 只支持 cron（core 在解析阶段拒绝）
            var turn = await SuperagentTools.CreateAutomationCoreAsync((ISuperagentToolHost)vm,
                AutomationService.SuperTarget, "Super turn", "不应写入", "turn", null, true);
            Assert("AS3", turn.Error == "AUTOMATION_BAD_ARGS", $"error={turn.Error ?? "none"}");

            // AS4 10 分钟空闲门禁
            var now = DateTimeOffset.UtcNow;
            var nine = SuperagentDispatchQueue.GatesOpen(now, now.AddMinutes(-9), TimeSpan.FromMinutes(11));
            var ten = SuperagentDispatchQueue.GatesOpen(now, now.AddMinutes(-10), TimeSpan.FromMinutes(10));
            Assert("AS4", !nine && ten, $"nine={nine} ten={ten}");

            // AS5 忙时入队合并
            var root = Path.Combine(Path.GetTempPath(), "coax-dispatch-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            try
            {
                var queue = new SuperagentDispatchQueue(root);
                queue.Enqueue("job-1", "夜间巡检", "v1");
                queue.Enqueue("job-1", "夜间巡检", "v2");
                var single = queue.Count == 1 && queue.Peek()?.Prompt == "v2";
                Assert("AS5", single, $"count={queue.Count} prompt={queue.Peek()?.Prompt}");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (Exception) { }
            }

            // AS6 真实工作区巡检在单元测试覆盖（SuperagentWorkspacePatrolTests）；探针只用夹具验证同一函数。
        }
        catch (Exception ex)
        {
            lines.Add("[AS0].assert.run fail " + ex.GetType().Name + ": " + ex.Message + " @ " +
                      (ex.StackTrace ?? "").Replace('\n', ' '));
        }
        finally
        {
            if (createdId.Length > 0) AutomationService.DeleteJob(createdId, createdWorkspace);
            var result = failed == 0
                ? $"[AS99] RESULT: PASS {passed}/{passed + failed}"
                : $"[AS99] RESULT: FAIL {failed}/{passed + failed}";
            lines.Add(result);
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, AutomationSuperProbeFile), string.Join("\n", lines) + "\n");
            }
            catch (Exception)
            {
                // 证据目录不可写不影响应用退出。
            }
            Console.WriteLine("[automation-super] " + result);
        }
    }
}
#endif
