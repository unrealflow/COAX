using System;
using System.Collections.Generic;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// 提问卡片（ElicitationCardRow）的作答 / 拒绝 / 答案回传。
/// 拒绝时也要把已填答案带回去：宿主据此把内容暂存回输入卡（dsh 0.3.0-rc.1 同类修复）。
/// </summary>
public sealed class ElicitationCardTests
{
    private static ElicitationFieldViewModel TextField(string name, string title) =>
        new(name, title, null, "string", false, Array.Empty<ElicitationOptionViewModel>(), null);

    private static ElicitationCardRow Build(
        IReadOnlyList<ElicitationFieldViewModel> fields,
        Action<string, IReadOnlyDictionary<string, object?>> respond) =>
        new("需要补充输入", "form", fields, (_, action, answers) => respond(action, answers));

    [Fact]
    public void Submit_ReturnsTypedAnswers()
    {
        var field = TextField("note", "写点东西");
        field.TextValue = "已填";
        string? action = null;
        IReadOnlyDictionary<string, object?>? answers = null;
        var row = Build([field], (a, d) => { action = a; answers = d; });

        row.SubmitCommand.Execute(null);

        Assert.Equal("accept", action);
        Assert.Equal("已填", answers!["note"]);
    }

    [Fact]
    public void Decline_KeepsTypedAnswersForDraftStash()
    {
        var filled = TextField("note", "写点东西");
        filled.TextValue = "别丢";
        var empty = TextField("other", "没填的题");
        string? action = null;
        IReadOnlyDictionary<string, object?>? answers = null;
        var row = Build([filled, empty], (a, d) => { action = a; answers = d; });

        row.DeclineCommand.Execute(null);

        Assert.Equal("decline", action);
        Assert.True(answers!.ContainsKey("note"));
        Assert.Equal("别丢", answers["note"]);
    }

    [Fact]
    public void Decline_WithoutAnswersStaysEmpty()
    {
        var field = TextField("note", "写点东西");
        IReadOnlyDictionary<string, object?>? answers = null;
        var row = Build([field], (_, d) => answers = d);

        row.DeclineCommand.Execute(null);

        Assert.NotNull(answers);
        Assert.Empty(answers!);
    }

    [Fact]
    public void Cancel_ReturnsCancelActionWithoutAnswers()
    {
        var field = TextField("note", "写点东西");
        field.TextValue = "填了但取消";
        string? action = null;
        IReadOnlyDictionary<string, object?>? answers = null;
        var row = Build([field], (a, d) => { action = a; answers = d; });

        row.CancelCommand.Execute(null);

        Assert.Equal("cancel", action);
        Assert.Empty(answers!);
    }

    [Fact]
    public void ResolvedCardIgnoresSecondAction()
    {
        var calls = 0;
        var row = Build([TextField("note", "题")], (_, _) => calls++);

        row.SubmitCommand.Execute(null);
        // 生产回包会把卡片标记为已结算；这里模拟这一步，再验证「只能结算一次」。
        row.IsResolved = true;
        row.DeclineCommand.Execute(null);

        Assert.Equal(1, calls);
    }
}
