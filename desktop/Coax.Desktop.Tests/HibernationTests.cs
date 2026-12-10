using Coax.Desktop.Services.Ui;
using Coax.Desktop.ViewModels;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>F7: hibernation releases the transcript rows and the wake call marks it restored.</summary>
public sealed class HibernationTests
{
    [Fact]
    public void Release_DropsRows_AndWakeMarksRestored()
    {
        var runtime = new SessionRuntime(new SynchronousUiDispatcher())
        {
            LocalId = "hib-1",
            Session = null!,
        };
        runtime.Rows.Add(new UserRow("问题"));
        runtime.Rows.Add(new AssistantRow("回答"));

        runtime.ReleaseTranscriptForHibernation();

        Assert.True(runtime.HibernationReleased);
        Assert.Equal(2, runtime.HibernationReleasedRows);
        Assert.Empty(runtime.Rows);

        runtime.MarkTranscriptRestored();
        Assert.False(runtime.HibernationReleased);
    }
}
