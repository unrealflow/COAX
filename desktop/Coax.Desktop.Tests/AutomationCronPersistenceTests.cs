using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// cron 存储读写对称（2026-12-17）：<c>trigger=turn</c> 的作业没有 cron 表达式，写盘是 <c>"cron": ""</c>。
/// 读取侧若把空串当「缺字段」丢弃，重启后作业从内存消失，下一次写盘会把它从磁盘永久抹掉。
/// 这里锁死往返：upsert → 强制重载 → 作业与字段仍在；连续两次写盘不丢；真缺 cron 的 cron 作业留下日志。
/// </summary>
public sealed class AutomationCronPersistenceTests : IDisposable
{
    private const string TurnJobId = "primary回合推飞书-20261217205939873";
    private const string Script = @"C:\coax-test\scripts\primary-output.ps1";

    private readonly string? _previousHome;
    private readonly string _home;
    private readonly string _workspace;
    private readonly List<string> _logs = [];

    public AutomationCronPersistenceTests()
    {
        _previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        _home = Path.Combine(Path.GetTempPath(), "coax-cron-persist-" + Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(_home, "ws");
        Directory.CreateDirectory(_workspace);
        Environment.SetEnvironmentVariable("CHATACP_HOME", _home);
        ResetCronStore();
    }

    public void Dispose()
    {
        ResetCronStore();
        Environment.SetEnvironmentVariable("CHATACP_HOME", _previousHome);
        try { Directory.Delete(_home, true); } catch (Exception) { }
    }

    [Fact]
    public void Turn_Job_With_Empty_Cron_Survives_Reload_And_Repeated_Persists()
    {
        AutomationService.UpsertJob(
            TurnJobId, "Primary 回合推飞书", "", "Primary 回合推飞书", AutomationService.AllWorkspacesTarget,
            enabled: true, trigger: "turn", script: Script, input: "primaryOutput",
            channels: ["feishu"]);

        // 写盘形状：turn 作业合法地落空串，读取侧必须认这个形状。
        var disk = ReadDisk();
        var written = Assert.Single(disk["jobs"]!.AsArray().OfType<JsonObject>(),
            j => j["id"]!.GetValue<string>() == TurnJobId);
        Assert.Equal("", written["cron"]!.GetValue<string>());

        // 强制重载（等价于重启后首次读盘）。
        ResetCronStore();
        var reloaded = Assert.Single(AutomationService.AllJobs, j => j.Id == TurnJobId);
        Assert.True(reloaded.IsTurn);
        Assert.Equal("turn", reloaded.Trigger);
        Assert.Equal("", reloaded.Cron);
        Assert.Equal(AutomationService.AllWorkspacesTarget, reloaded.Workspace);
        Assert.Equal(Script, reloaded.Script);
        Assert.Equal("primaryOutput", reloaded.Input);
        Assert.Equal(new[] { "feishu" }, reloaded.Channels);
        Assert.Null(reloaded.NextRun);

        // 连续两次写盘（每次都会「读盘 → 合并 → 整表写回」）：作业不得被抹掉。
        AutomationService.SetJobEnabled(TurnJobId, AutomationService.AllWorkspacesTarget, true);
        AutomationService.SetJobEnabled(TurnJobId, AutomationService.AllWorkspacesTarget, true);

        Assert.Single(AutomationService.AllJobs, j => j.Id == TurnJobId);
        var after = Assert.Single(ReadDisk()["jobs"]!.AsArray().OfType<JsonObject>(),
            j => j["id"]!.GetValue<string>() == TurnJobId);
        Assert.Equal("turn", after["trigger"]!.GetValue<string>());
        Assert.Equal(Script, after["script"]!.GetValue<string>());
    }

    [Fact]
    public void Cron_Job_Without_Cron_Is_Skipped_With_A_Log_Line()
    {
        var path = Path.Combine(_home, "cron.json");
        File.WriteAllText(path, """
            {
              "version": 1,
              "rev": 1,
              "jobs": [
                {
                  "id": "lost-cron",
                  "prompt": "缺 cron",
                  "enabled": true,
                  "workspace": "@control",
                  "trigger": "cron"
                },
                {
                  "id": "turn-no-cron-key",
                  "prompt": "缺 cron 键的 turn 作业",
                  "enabled": true,
                  "workspace": "@all",
                  "trigger": "turn",
                  "script": "C:\\coax-test\\scripts\\primary-output.ps1"
                }
              ]
            }
            """);

        // 构造服务会触发首次读盘；日志走实例回调，断言丢弃不再静默。
        _ = new AutomationService(_workspace, _logs.Add);
        var ids = AutomationService.AllJobs.Select(j => j.Id).ToList();

        Assert.DoesNotContain("lost-cron", ids);
        Assert.Contains("turn-no-cron-key", ids);
        Assert.Contains(_logs, line => line.Contains("lost-cron") && line.Contains("跳过"));
    }

    [Fact]
    public void JobToggle_Finds_The_Reloaded_Turn_Job_And_Flips_Enabled()
    {
        AutomationService.UpsertJob(
            TurnJobId, "Primary 回合推飞书", "", "Primary 回合推飞书", AutomationService.AllWorkspacesTarget,
            enabled: true, trigger: "turn", script: Script, input: "primaryOutput",
            channels: ["feishu"]);
        AutomationService.UpsertJob(
            "t10", "10:00 关闭", "0 10 * * *", "启停 Primary 作业", AutomationService.ControlTarget,
            enabled: true, action: new CronJobAction(CronJobAction.JobToggle, TurnJobId, false));

        // 重载后启停作业能按 Id + @all 找到目标（此前目标加载丢了，只会落「启停目标不存在」）。
        ResetCronStore();
        Assert.True(AutomationService.FireNow("t10", AutomationService.ControlTarget));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline
               && AutomationService.AllJobs.FirstOrDefault(j => j.Id == TurnJobId)?.Enabled != false)
            Thread.Sleep(10);

        Assert.False(Assert.Single(AutomationService.AllJobs, j => j.Id == TurnJobId).Enabled);
    }

    [Fact]
    public void ReloadFromDisk_Picks_Up_External_Edits_And_Broadcasts()
    {
        AutomationService.UpsertJob("keep-me", "保留", "0 9 * * *", "保留", AutomationService.ControlTarget, enabled: true);
        AutomationService.UpsertJob("drop-me", "外部删掉", "0 10 * * *", "外部删掉", AutomationService.ControlTarget, enabled: true);
        Assert.Contains(AutomationService.AllJobs, j => j.Id == "drop-me");

        var shared = 0;
        Action onShared = () => Interlocked.Increment(ref shared);
        AutomationService.ChangedShared += onShared;
        try
        {
            File.WriteAllText(Path.Combine(_home, "cron.json"), """
                {
                  "version": 1,
                  "rev": 9,
                  "jobs": [
                    { "id": "keep-me", "cron": "0 9 * * *", "prompt": "保留", "enabled": true, "workspace": "@control" },
                    { "id": "external-new", "cron": "0 11 * * *", "prompt": "外部新增", "enabled": true, "workspace": "@control" }
                  ]
                }
                """);
            Assert.DoesNotContain(AutomationService.AllJobs, j => j.Id == "external-new");

            AutomationService.ReloadFromDisk();

            var ids = AutomationService.AllJobs.Select(j => j.Id).ToList();
            Assert.Contains("external-new", ids);
            Assert.DoesNotContain("drop-me", ids);
            Assert.True(shared > 0);
        }
        finally
        {
            AutomationService.ChangedShared -= onShared;
        }
    }

    private static JsonObject ReadDisk() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            Environment.GetEnvironmentVariable("CHATACP_HOME")!, "cron.json")))!.AsObject();

    /// <summary>清空进程级 cron 静态状态（B4-2：调用集中测试复位入口）。</summary>
    private static void ResetCronStore() => AutomationService.ResetForTest();
}
