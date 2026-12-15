using Coax.Desktop.Services.Todo;
using Xunit;

namespace Coax.Desktop.Tests.Todo;

/// <summary>「需你处理」公共谓词：TODO 页与 Super 监视共用同一判定（Blocked | Failed）。</summary>
public sealed class TodoNeedsYouTests
{
    [Theory]
    [InlineData(TodoStatus.Blocked, true)]
    [InlineData(TodoStatus.Failed, true)]
    [InlineData(TodoStatus.Pending, false)]
    [InlineData(TodoStatus.Running, false)]
    [InlineData(TodoStatus.Paused, false)]
    [InlineData(TodoStatus.Done, false)]
    [InlineData(TodoStatus.Cancelled, false)]
    public void Is_Matches_NeedsYou_Section(TodoStatus status, bool expected) =>
        Assert.Equal(expected, TodoNeedsYou.IsNeedsYou(status));
}
