using System.Linq;
using Coax.Desktop.Services;
using Coax.Desktop.Services.Ui;
using Xunit;

namespace Coax.Desktop.Tests;

public sealed class AttentionServiceTests
{
    [Fact]
    public void RaiseAndDismiss()
    {
        var service = new AttentionService();
        var changed = 0;
        service.Changed += () => changed++;

        service.Raise(new AttentionEntry("/ws", "s1", AttentionKind.Done, 1));
        service.Raise(new AttentionEntry("/ws", "s2", AttentionKind.Error, 2));
        Assert.Equal(2, service.Count);
        Assert.Equal(2, changed);

        // 同一来源只保留最新。
        service.Raise(new AttentionEntry("/ws", "s1", AttentionKind.Worker, 3));
        Assert.Equal(2, service.Count);
        Assert.Equal(AttentionKind.Worker, service.Entries.Single(e => e.Source == "s1").Kind);

        Assert.True(service.Dismiss("/ws", "s1"));
        Assert.False(service.Dismiss("/ws", "missing"));
        Assert.Equal(1, service.Count);
    }

    [Fact]
    public void OnScreenRaiseClearsEntry()
    {
        var service = new AttentionService();
        service.Raise(new AttentionEntry("/ws", "s1", AttentionKind.Done, 1));
        service.Raise(new AttentionEntry("/ws", "s1", AttentionKind.Done, 2, OnScreen: true));
        Assert.Equal(0, service.Count);
    }

    [Fact]
    public void DismissWorkspaceOnlyAffectsThatWorkspace()
    {
        var service = new AttentionService();
        service.Raise(new AttentionEntry("/a", "s1", AttentionKind.Done, 1));
        service.Raise(new AttentionEntry("/b", "s1", AttentionKind.Done, 1));
        service.DismissWorkspace("/a");
        Assert.Equal(1, service.Count);
        Assert.Equal("/b", service.Entries.Single().Workspace);
    }

    [Fact]
    public void FlashOnlyWhenUnfocusedAndEnabled()
    {
        var service = new AttentionService();
        var window = new FakeWindow(active: false);
        Assert.False(service.FlashIfUnfocused(window, enabled: true));
        service.Raise(new AttentionEntry("/ws", "s1", AttentionKind.Done, 1));
        Assert.True(service.FlashIfUnfocused(window, enabled: true));
        Assert.Equal(1, window.FlashCount);
        Assert.False(service.FlashIfUnfocused(window, enabled: false));
        Assert.True(service.FlashIfUnfocused(window, enabled: true));
        Assert.False(service.FlashIfUnfocused(new FakeWindow(active: true), enabled: true));
    }

    private sealed class FakeWindow(bool active) : IWindowService
    {
        public bool IsActive => active;
        public void FlashTaskbar() => FlashCount++;
        public void Activate() { }
        public nint Handle => 0;
        public int FlashCount { get; private set; }
    }
}
