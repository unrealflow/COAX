using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coax.Desktop.Services;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// B2-5 C-10 同步等待清单审计与 B2-6 C-21 服务启动状态机：
/// 生产代码只剩进程入口 / 退出等待白名单；EnsureServicesStarted 单飞、失败可重试、停止后可重绑。
/// </summary>
public sealed class B2cLifecycleAuditTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop"))
                && Directory.Exists(Path.Combine(dir.FullName, "docs")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录");
    }

    private static WorkspaceState NewState() => new()
    {
        Cwd = Path.GetTempPath(),
        WorkspaceId = "b2c",
        Automation = null!,
        Vpn = null!,
    };
    [Fact]
    public void Production_Sync_Waits_Are_Only_Whitelisted_Process_Entries()
    {
        var root = RepoRoot();
        var roots = new[]
        {
            Path.Combine(root, "desktop", "Coax.Desktop"),
            Path.Combine(root, "desktop", "Coax.Acp"),
            Path.Combine(root, "desktop", "Coax.AcpHost"),
        };
        var getResult = new Regex(@"\.GetAwaiter\(\)\.GetResult\(\)", RegexOptions.Compiled);
        var taskWait = new Regex(@"(?<!Monitor)\.Wait\(", RegexOptions.Compiled);
        var waitAll = new Regex(@"Task\.Wait(All|Any)\(", RegexOptions.Compiled);
        // 白名单按「文件 + 行内容片段」登记：行号随无关改动位移，内容片段只在同步等待本身被改写时失配。
        var allowed = new (string File, string Snippet)[]
        {
            ("desktop/Coax.Desktop/Services/PtyHostServer.cs",
                "AcceptLoopAsync(pipeName, cts.Token).GetAwaiter().GetResult()"),
            ("desktop/Coax.Desktop/Services/CoaxCli.cs",
                "response.Content.ReadAsStringAsync().GetAwaiter().GetResult()"),
            ("desktop/Coax.Desktop/Views/MainWindow.Evidence.cs",
                "qpReady.Wait(TimeSpan.FromSeconds(20))"),
            // 退出期有界等待：Dispose 取消延后清理后最多等 2 s，超时留给进程回收。
            ("desktop/Coax.Desktop/Services/TurnHistoryService.cs",
                "task.Wait(TimeSpan.FromSeconds(2))"),
            ("desktop/Coax.Desktop/Services/PtyHostClient.cs",
                "public bool WaitForExit(int milliseconds) => _exit.Wait(Math.Max(0, milliseconds))"),
            ("desktop/Coax.AcpHost/Program.cs",
                "accept.GetAwaiter().GetResult()"),
        };
        var hits = new List<(string File, int Line, string Code)>();
        foreach (var baseDir in roots)
        {
            if (!Directory.Exists(baseDir)) continue;
            foreach (var file in Directory.EnumerateFiles(baseDir, "*.cs", SearchOption.AllDirectories))
            {
                var normalized = file.Replace('\\', '/');
                if (normalized.Contains("/obj/", StringComparison.Ordinal)
                    || normalized.Contains("/bin/", StringComparison.Ordinal)) continue;
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    var code = StripComment(lines[i]);
                    if (!getResult.IsMatch(code) && !taskWait.IsMatch(code) && !waitAll.IsMatch(code)) continue;
                    hits.Add((relative, i + 1, code.Trim()));
                }
            }
        }
        var unexpected = hits
            .Where(hit => !allowed.Any(entry =>
                string.Equals(entry.File, hit.File, StringComparison.OrdinalIgnoreCase)
                && hit.Code.Contains(entry.Snippet, StringComparison.OrdinalIgnoreCase)))
            .Select(hit => $"{hit.File}:{hit.Line}")
            .ToList();
        Assert.True(unexpected.Count == 0, "仍有未登记的同步等待：\n" + string.Join("\n", unexpected));
    }

    private static string StripComment(string line)
    {
        var idx = line.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? line[..idx] : line;
    }

    [Fact]
    public async Task Services_State_Machine_Is_Single_Flight_And_Retries_After_Failure()
    {
        var state = NewState();
        Assert.False(state.ServicesStarted);
        var winners = 0;
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            if (state.TryBeginServicesStart()) System.Threading.Interlocked.Increment(ref winners);
        })).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(1, winners);
        Assert.True(state.ServicesStarting);
        Assert.False(state.TryBeginServicesStart());

        var waiter = state.WaitServicesReadyAsync();
        Assert.False(waiter.IsCompleted);
        var boom = new InvalidOperationException("bind failed");
        state.FailServicesStart(boom);
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiter);
        Assert.False(state.ServicesStarted);
        Assert.False(state.ServicesStarting);

        // 失败后复位到未启动：第二次调用可以重试并成功。
        Assert.True(state.TryBeginServicesStart());
        state.CompleteServicesStart();
        Assert.True(state.ServicesStarted);
        await state.WaitServicesReadyAsync();
        Assert.False(state.TryBeginServicesStart());
    }

    [Fact]
    public async Task Services_State_Reset_Allows_Rebinding_After_Idle_Stop()
    {
        var state = NewState();
        Assert.True(state.TryBeginServicesStart());
        state.CompleteServicesStart();
        Assert.True(state.ServicesStarted);
        state.ResetServicesStart();
        Assert.False(state.ServicesStarted);
        Assert.False(state.ServicesStarting);
        // 可再次抢占启动并完成。
        Assert.True(state.TryBeginServicesStart());
        state.CompleteServicesStart();
        await state.WaitServicesReadyAsync();
        Assert.True(state.ServicesStarted);
    }
}
