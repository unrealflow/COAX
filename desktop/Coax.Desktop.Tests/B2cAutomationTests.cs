using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-5 C-08：自动化路径 Glob 无回溯 / 带超时 / 缓存、BuildContext 异步不阻塞调用线程、
/// SharedConfig auto-continue 只读缓存与失效。
/// </summary>
public sealed class B2cAutomationTests : IDisposable
{
    private readonly string _root;

    public B2cAutomationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "coax-b2c-automation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { /* 测试清理 */ }
    }

    [Fact]
    public void Glob_Pathological_Pattern_Returns_Quickly_Without_Backtracking_Blowup()
    {
        var pattern = "a*a*a*a*a*a*a*a*a*b";
        var text = new string('a', 200) + "c";
        var sw = Stopwatch.StartNew();
        var matched = AutomationService.GlobMatch(pattern, text);
        sw.Stop();
        Assert.False(matched);
        Assert.True(sw.Elapsed.TotalSeconds < 2, $"elapsed={sw.Elapsed.TotalMilliseconds:0}ms");

        var hit = AutomationService.GlobMatch(pattern, new string('a', 40) + "b");
        Assert.True(hit);
    }

    [Fact]
    public void Glob_Cached_Pattern_Reuses_Compiled_Regex_And_Keeps_Semantics()
    {
        // 同一 pattern 连续匹配：结果稳定（缓存命中后仍等价于大小写不敏感、含匹配）。
        for (var i = 0; i < 20; i++)
        {
            Assert.True(AutomationService.GlobMatch("*.cs", $"src/File{i}.CS"));
            Assert.False(AutomationService.GlobMatch("*.cs", $"src/File{i}.txt"));
            Assert.True(AutomationService.GlobMatch("a?c", "xxabcxx"));
        }
    }

    [Fact]
    public async Task BuildContextAsync_Awaits_Git_Snapshot_Without_Blocking_Caller()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        await using var service = new AutomationService(_root);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.GitSnapshotProviderForTest = async ct =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new GitSnapshot(true, "abc123", "main", 2, " 1 file changed", " M a.cs", null);
        };

        var sw = Stopwatch.StartNew();
        var pending = service.BuildContextAsync("query", 4);
        sw.Stop();
        Assert.True(sw.Elapsed.TotalMilliseconds < 500, $"BuildContextAsync 阻塞调用方 {sw.Elapsed.TotalMilliseconds:0}ms");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pending.IsCompleted);

        release.SetResult();
        var context = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(context["git"]!["available"]!.GetValue<bool>());
        Assert.Equal("abc123", context["git"]!["head"]!.GetValue<string>());
        Assert.Equal(2, context["git"]!["changedFiles"]!.GetValue<int>());
        Assert.Equal("query", context["query"]!.GetValue<string>());
    }

    [Fact]
    public async Task BuildContextAsync_NonGit_Directory_Returns_Unavailable()
    {
        await using var service = new AutomationService(_root);
        var context = await service.BuildContextAsync(null, 2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(context["git"]!["available"]!.GetValue<bool>());
        Assert.Equal("工作区不是 git 仓库", context["git"]!["error"]!.GetValue<string>());
    }

    [Fact]
    public void AutoContinue_Config_Cache_Hits_And_Invalidates_On_Change()
    {
        var previousHome = Environment.GetEnvironmentVariable("CHATACP_HOME");
        var home = Path.Combine(Path.GetTempPath(), "coax-b2c-home-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable("CHATACP_HOME", home);
        try
        {
            SharedConfig.InvalidateAutoContinueCache();
            var path = Path.Combine(home, "auto-continue.json");
            File.WriteAllText(path, "{\"pattern\":\"aaaa\"}");
            var first = SharedConfig.AutoContinue;
            var second = SharedConfig.AutoContinue;
            Assert.Equal("aaaa", first.GetString("pattern"));
            // 缓存命中返回独立克隆根：不重复读盘 / 解析，同时写方 Set 不 Save 不会污染缓存。
            Assert.Equal("aaaa", second.GetString("pattern"));
            Assert.NotSame(first.Root, second.Root);

            // 外部改写为等长内容：键（长度 / mtime / Revision）可能不变，显式失效后必须重读。
            File.WriteAllText(path, "{\"pattern\":\"bbbb\"}");
            SharedConfig.InvalidateAutoContinueCache();
            Assert.Equal("bbbb", SharedConfig.AutoContinue.GetString("pattern"));

            // 外部改写长度：缓存键变化自动重读。
            File.WriteAllText(path, "{\"pattern\":\"cccccccc\"}");
            Assert.Equal("cccccccc", SharedConfig.AutoContinue.GetString("pattern"));

            // 关闭缓存走直读路径，结果一致。
            SharedConfig.AutoContinueCacheEnabledForTest = false;
            File.WriteAllText(path, "{\"pattern\":\"dddd\"}");
            Assert.Equal("dddd", SharedConfig.AutoContinue.GetString("pattern"));
        }
        finally
        {
            SharedConfig.AutoContinueCacheEnabledForTest = true;
            SharedConfig.InvalidateAutoContinueCache();
            Environment.SetEnvironmentVariable("CHATACP_HOME", previousHome);
            try { Directory.Delete(home, true); } catch (Exception) { /* 测试清理 */ }
        }
    }
}
