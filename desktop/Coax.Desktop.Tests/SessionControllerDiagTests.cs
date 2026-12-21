using System;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Coax.Acp;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>B3-1（C-11）：SessionController 分配诊断按开关采样；关闭时热路径不调用 GC.GetTotalAllocatedBytes。</summary>
public sealed class SessionControllerDiagTests
{
    private static GrokUpdate TextUpdate(string text) => new(
        GrokUpdateKind.AgentMessageChunk, "agent_message_chunk", null, text, null,
        Array.Empty<JsonObject>(), new JsonObject(), new JsonObject());

    private static SessionController NewController(out SessionRuntime runtime)
    {
        runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "diag-" + Guid.NewGuid().ToString("N")[..6],
            Session = null!,
        };
        var proxy = DispatchProxy.Create<ISessionControllerHost, ControllerHostProxy>();
        var controller = new SessionController(runtime, proxy);
        runtime.Controller = controller;
        return controller;
    }

    private static void Flush(SessionController controller)
    {
        var method = typeof(SessionController).GetMethod("Flush", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(controller, null);
    }

    [Fact]
    public void Diag_Sampling_Is_Gated_Off_By_Default_And_Counts_Remain_Zero()
    {
        var previous = SessionController.DiagSamplingEnabledForTest;
        SessionController.DiagSamplingEnabledForTest = false;
        try
        {
            var controller = NewController(out var runtime);
            runtime.PendingUpdates.Enqueue(TextUpdate("hi"));
            var probesBefore = SessionController.AllocProbeCallsForTest;
            Flush(controller);
            Assert.Equal(1, controller.DiagApplyCount);
            Assert.Equal(1, controller.DiagFlushCount);
            Assert.Equal(0, controller.DiagApplyAllocBytes);
            Assert.Equal(0, controller.DiagFlushAllocBytes);
            Assert.Equal(0, controller.DiagApplyMs);
            Assert.Equal(0, controller.DiagFlushMs);
            Assert.Equal(probesBefore, SessionController.AllocProbeCallsForTest);
        }
        finally
        {
            SessionController.DiagSamplingEnabledForTest = previous;
        }
    }

    [Fact]
    public void Diag_Sampling_Enabled_Records_Allocation_And_Probe_Calls()
    {
        var previous = SessionController.DiagSamplingEnabledForTest;
        SessionController.DiagSamplingEnabledForTest = true;
        try
        {
            var controller = NewController(out var runtime);
            var probesBefore = SessionController.AllocProbeCallsForTest;
            long observedApplyAlloc = 0;
            var rounds = 0;
            // 生产采样用 GC.GetTotalAllocatedBytes(precise: false)：返回线程分配上下文刷新后的非精确计数，
            // 单次 Flush 的采样差可能为 0。有界轮询（最多 20 轮）到观测到非零分配为止，仍断言每轮计数与探针公式；
            // 20 轮全 0 判定失败，保留回归信号，不修改生产口径。
            while (observedApplyAlloc <= 0 && rounds < 20)
            {
                rounds++;
                controller.ResetDiag();
                var probesRoundBefore = SessionController.AllocProbeCallsForTest;
                for (var i = 0; i < 3; i++) runtime.PendingUpdates.Enqueue(TextUpdate(new string('x', 4096)));
                Flush(controller);
                Assert.True(controller.DiagApplyCount >= 1);
                Assert.Equal(1, controller.DiagFlushCount);
                Assert.Equal(2 * controller.DiagApplyCount + 2,
                    SessionController.AllocProbeCallsForTest - probesRoundBefore);
                Assert.True(controller.DiagFlushAllocBytes >= 0);
                Assert.True(controller.DiagApplyMs >= 0);
                Assert.True(controller.DiagFlushMs >= 0);
                observedApplyAlloc += controller.DiagApplyAllocBytes;
            }
            Assert.True(observedApplyAlloc > 0,
                $"rounds={rounds} observedApplyAlloc={observedApplyAlloc}");
            Assert.True(SessionController.AllocProbeCallsForTest - probesBefore > 0);
        }
        finally
        {
            SessionController.DiagSamplingEnabledForTest = previous;
        }
    }

    [Fact]
    public void SessionController_Only_Samples_Allocation_Inside_Gated_Helper()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "desktop", "Coax.Desktop")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "desktop", "Coax.Desktop", "ViewModels",
            "SessionController.cs"));
        var matches = Regex.Matches(source, @"GC\.GetTotalAllocatedBytes\(");
        Assert.True(matches.Count == 1, "GC.GetTotalAllocatedBytes 只允许出现在采样入口，实际 " + matches.Count + " 处");
        var head = source[..matches[0].Index];
        var tailPart = head[Math.Max(0, head.Length - 500)..];
        Assert.Contains("if (!enabled) return 0;", tailPart);
        Assert.Contains("Interlocked.Increment(ref _allocProbeCallsForTest);", tailPart);
        Assert.DoesNotContain("当前实现是空方法", source);
        Assert.Contains("MemoryGuard.RelieveHeapPressure", source);
    }

    [Fact]
    public void Diag_Sampling_Flag_Flip_Mid_Slice_Does_Not_Produce_Negative_Delta()
    {
        var previous = SessionController.DiagSamplingEnabledForTest;
        SessionController.DiagSamplingEnabledForTest = true;
        try
        {
            var runtime = new SessionRuntime(new SynchronousUiDispatcher())
            {
                LocalId = "diag-flip-" + Guid.NewGuid().ToString("N")[..6],
                Session = null!,
            };
            var proxy = DispatchProxy.Create<ISessionControllerHost, FlipHostProxy>();
            var flip = (FlipHostProxy)(object)proxy;
            flip.OnApply = () => SessionController.DiagSamplingEnabledForTest = false;
            var controller = new SessionController(runtime, proxy);
            runtime.Controller = controller;
            runtime.PendingUpdates.Enqueue(TextUpdate(new string('x', 4096)));
            var probesBefore = SessionController.AllocProbeCallsForTest;
            Flush(controller);
            Assert.Equal(1, controller.DiagApplyCount);
            Assert.True(controller.DiagApplyAllocBytes >= 0,
                $"applyAlloc={controller.DiagApplyAllocBytes}");
            Assert.True(controller.DiagFlushAllocBytes >= 0,
                $"flushAlloc={controller.DiagFlushAllocBytes}");
            Assert.Equal(2 * controller.DiagApplyCount + 2,
                SessionController.AllocProbeCallsForTest - probesBefore);
        }
        finally
        {
            SessionController.DiagSamplingEnabledForTest = previous;
        }
    }

    private class FlipHostProxy : DispatchProxy
    {
        public Action? OnApply { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "ApplyUpdate":
                    OnApply?.Invoke();
                    return null;
                case "PostAgentLog":
                    return null;
            }
            var returnType = targetMethod?.ReturnType;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType == typeof(bool)) return false;
            if (returnType == typeof(int)) return 0;
            if (returnType == typeof(string)) return "";
            return null;
        }
    }
}
