using System.Text.Json.Nodes;
using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.Fold;

/// <summary>
/// 子代理生命周期：三条通知的字段解析、活动词取最新工具、完成 / 失败 / 取消文案与时长格式。
/// </summary>
public sealed class SubagentLifecycleTests
{
    private static JsonObject Params(string kind, JsonObject update)
    {
        update["sessionUpdate"] = kind;
        return new JsonObject { ["sessionId"] = "parent", ["update"] = update };
    }

    [Fact]
    public void SpawnedParsesDescriptionAndType()
    {
        var evt = SubagentEvent.Parse(Params("subagent_spawned", new JsonObject
        {
            ["subagent_id"] = "sub-a",
            ["child_session_id"] = "child-a",
            ["subagent_type"] = "explore",
            ["description"] = "核对折叠预览",
        }));

        Assert.NotNull(evt);
        Assert.Equal(SubagentEventKind.Spawned, evt!.Kind);
        Assert.Equal("sub-a", evt.SubagentId);
        Assert.Equal("explore", evt.SubagentType);
        Assert.Equal("子代理运行中：\"核对折叠预览\"", SubagentLifecycle.RunningTitle(evt.Description, evt.Activity));
    }

    [Fact]
    public void ProgressExposesLatestToolAsActivity()
    {
        var evt = SubagentEvent.Parse(Params("subagent_progress", new JsonObject
        {
            ["subagent_id"] = "sub-a",
            ["duration_ms"] = 18_400,
            ["tool_call_count"] = 3,
            ["tools_used"] = new JsonArray { "read_file", "grep", "read_file" },
        }));

        Assert.NotNull(evt);
        Assert.Equal(SubagentEventKind.Progress, evt!.Kind);
        Assert.Equal("read_file", evt.Activity);
        Assert.Equal("子代理运行中：\"\" · read_file",
            SubagentLifecycle.RunningTitle(null, evt.Activity));
    }

    [Fact]
    public void FinishedCompletedUsesDurationInTitle()
    {
        var evt = SubagentEvent.Parse(Params("subagent_finished", new JsonObject
        {
            ["subagent_id"] = "sub-a",
            ["status"] = "completed",
            ["duration_ms"] = 42_300,
        }));

        Assert.NotNull(evt);
        Assert.Equal(SubagentEventKind.Finished, evt!.Kind);
        Assert.Equal("子代理完成（42s）：\"核对\"",
            SubagentLifecycle.FinishedTitle(evt.Status, evt.DurationMs, "核对", evt.Error));
    }

    [Fact]
    public void FinishedFailedCarriesError()
    {
        var title = SubagentLifecycle.FinishedTitle("failed", 5_000, "探索", "timeout");
        Assert.Equal("子代理失败（5.0s，timeout）：\"探索\"", title);
    }

    [Theory]
    [InlineData(0, "0.0s")]
    [InlineData(500, "0.5s")]
    [InlineData(5_200, "5.2s")]
    [InlineData(9_900, "9.9s")]
    [InlineData(10_000, "10s")]
    [InlineData(42_300, "42s")]
    [InlineData(60_000, "1m0s")]
    [InlineData(65_000, "1m5s")]
    [InlineData(125_000, "2m5s")]
    [InlineData(3_600_000, "1h0m")]
    [InlineData(3_930_000, "1h5m")]
    public void DurationFormatMatchesGrokScale(long ms, string expected) =>
        Assert.Equal(expected, SubagentLifecycle.FormatDuration(ms));

    [Fact]
    public void OtherNotificationsDoNotParseAsSubagent()
    {
        Assert.Null(SubagentEvent.Parse(Params("turn_completed", new JsonObject())));
        Assert.Null(SubagentEvent.Parse(new JsonObject { ["sessionId"] = "parent" }));
    }

    [Fact]
    public void ParseCarriesAttemptIdAndEventSeq()
    {
        var parameters = Params("subagent_spawned", new JsonObject
        {
            ["subagent_id"] = "sub-a",
            ["attempt_id"] = "attempt-7",
        });
        parameters["_meta"] = new JsonObject { ["eventId"] = "sess-42" };

        var evt = SubagentEvent.Parse(parameters);

        Assert.NotNull(evt);
        Assert.Equal("attempt-7", evt!.AttemptId);
        Assert.Equal(42, evt.EventSeq);
    }

    [Fact]
    public void SpawnThenProgressApplies()
    {
        var tracker = new SubagentAttemptTracker();
        Assert.Equal(SubagentLifecycleEffect.Apply,
            tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 1, "探索")).Effect);
        Assert.Equal(SubagentLifecycleEffect.Apply,
            tracker.Reduce(Evt(SubagentEventKind.Progress, "a", "att-1", 2)).Effect);
        Assert.Equal(SubagentAttemptPhase.Running, tracker.PhaseOf("a", "att-1"));
    }

    [Fact]
    public void ProgressWithoutSpawnIsDropped()
    {
        var tracker = new SubagentAttemptTracker();
        Assert.Equal(SubagentLifecycleEffect.Drop,
            tracker.Reduce(Evt(SubagentEventKind.Progress, "a", "att-1", 5)).Effect);
    }

    [Fact]
    public void FinishBeforeSpawnWaitsThenApplies()
    {
        var tracker = new SubagentAttemptTracker();
        Assert.Equal(SubagentLifecycleEffect.AwaitSpawn,
            tracker.Reduce(Evt(SubagentEventKind.Finished, "a", "att-1", 10)).Effect);

        var spawn = tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 11, "探索"));
        Assert.Equal(SubagentLifecycleEffect.ApplyWithPendingFinish, spawn.Effect);
        Assert.NotNull(spawn.PendingFinish);
        Assert.Equal(SubagentAttemptPhase.Finished, tracker.PhaseOf("a", "att-1"));
    }

    [Fact]
    public void StaleFinishDoesNotOverwriteNewAttempt()
    {
        var tracker = new SubagentAttemptTracker();
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 1, "第一次"));
        tracker.Reduce(Evt(SubagentEventKind.Finished, "a", "att-1", 2));

        Assert.Equal(SubagentLifecycleEffect.ApplyNewAttempt,
            tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-2", 3, "第二次")).Effect);

        // 旧 attempt 的重放完成：只记账，不改当前行。
        Assert.Equal(SubagentLifecycleEffect.Drop,
            tracker.Reduce(Evt(SubagentEventKind.Finished, "a", "att-1", 2)).Effect);
        Assert.Equal("att-2", tracker.CurrentAttempt("a"));
        Assert.Equal(SubagentAttemptPhase.Running, tracker.PhaseOf("a", "att-2"));
    }

    [Fact]
    public void LateFinishForSupersededAttemptIsRecordOnly()
    {
        var tracker = new SubagentAttemptTracker();
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 1, "第一次"));
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-2", 3, "第二次"));

        Assert.Equal(SubagentLifecycleEffect.RecordOnly,
            tracker.Reduce(Evt(SubagentEventKind.Finished, "a", "att-1", 2)).Effect);
        Assert.Equal(SubagentAttemptPhase.Running, tracker.PhaseOf("a", "att-2"));
    }

    [Fact]
    public void NewAttemptReportsRetiredRunningAttempt()
    {
        var tracker = new SubagentAttemptTracker();
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 1, "第一次"));

        // 旧 attempt 还在运行就被接管：Grok 的 ApplyNewAttempt 会 finish_running 旧行。
        var decision = tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-2", 3, "第二次"));
        Assert.Equal(SubagentLifecycleEffect.ApplyNewAttempt, decision.Effect);
        Assert.Equal("att-1", decision.RetiredAttempt);
        Assert.Equal(SubagentAttemptPhase.Running, tracker.PhaseOf("a", "att-1"));
        Assert.Equal(SubagentAttemptPhase.Running, tracker.PhaseOf("a", "att-2"));
    }

    [Fact]
    public void RetiredAttemptIsReportedEvenWhenItAlreadyFinished()
    {
        var tracker = new SubagentAttemptTracker();
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 1, "第一次"));
        tracker.Reduce(Evt(SubagentEventKind.Finished, "a", "att-1", 2));

        var decision = tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-2", 3, "第二次"));
        Assert.Equal("att-1", decision.RetiredAttempt);
        Assert.Equal(SubagentAttemptPhase.Finished, tracker.PhaseOf("a", "att-1"));
    }

    [Fact]
    public void TypedAttemptRetiresLegacyRow()
    {
        var tracker = new SubagentAttemptTracker();
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", null, 1, "旧格式"));

        var decision = tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 2, "新格式"));
        Assert.Equal(SubagentLifecycleEffect.ApplyNewAttempt, decision.Effect);
        Assert.Equal("", decision.RetiredAttempt);
        Assert.Equal("att-1", tracker.CurrentAttempt("a"));
    }

    [Fact]
    public void DuplicateAndOlderSpawnsAreDropped()
    {
        var tracker = new SubagentAttemptTracker();
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 4, "探索"));

        Assert.Equal(SubagentLifecycleEffect.Drop,
            tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 4, "探索")).Effect);
        Assert.Equal(SubagentLifecycleEffect.Drop,
            tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-2", 3, "旧")).Effect);
    }

    [Fact]
    public void UnsequencedFinishLandsOnCurrentTypedAttempt()
    {
        var tracker = new SubagentAttemptTracker();
        tracker.Reduce(Evt(SubagentEventKind.Spawned, "a", "att-1", 1, "探索"));

        Assert.Equal(SubagentLifecycleEffect.Apply,
            tracker.Reduce(Evt(SubagentEventKind.Finished, "a", null, null)).Effect);
        Assert.Equal(SubagentAttemptPhase.Finished, tracker.PhaseOf("a", "att-1"));
    }

    private static SubagentEvent Evt(
        SubagentEventKind kind,
        string id,
        string? attempt,
        long? seq,
        string? description = null) =>
        new(kind, id, attempt, seq, "parent", "child", "explore", description,
            "completed", null, 42_300, 1, 1, 0, []);
}
