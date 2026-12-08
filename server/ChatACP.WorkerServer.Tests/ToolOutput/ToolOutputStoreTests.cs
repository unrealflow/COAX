using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.ToolOutput;

/// <summary>工具正文落盘后的预览有界性与完整回读（2026-12-08 内存对照 P4）。</summary>
public sealed class ToolOutputStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "coax-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { /* 临时目录 */ }
    }

    [Fact]
    public async Task LargeTextSpillsAndPreviewStaysBounded()
    {
        using var store = new ToolOutputStore(memoryLimit: 1024, directory: _dir);
        var text = new string('a', 200_000) + "TAIL";

        store.Set(text);

        Assert.True(store.IsSpilled);
        Assert.Equal(0, store.InMemoryText.Length);
        Assert.Equal(text.Length, store.Length);

        var preview = store.ReadPreviewSource(headChars: 1024, tailChars: 1024);
        Assert.True(preview.Length <= 1024 + 1024 + ToolOutputStore.PreviewMarker.Length);
        Assert.StartsWith(new string('a', 1024), preview, StringComparison.Ordinal);
        Assert.EndsWith("TAIL", preview, StringComparison.Ordinal);
        Assert.Equal(preview.Length, store.PreviewSourceLength);

        Assert.Equal(text, store.Read());
        Assert.Equal(text, await store.ReadAsync());
    }

    [Fact]
    public void SmallTextStaysInMemoryAndReusesTheSameString()
    {
        using var store = new ToolOutputStore(memoryLimit: 4096, directory: _dir);
        store.Set("hello");

        Assert.False(store.IsSpilled);
        Assert.Equal("hello", store.InMemoryText);
        Assert.Equal("hello", store.ReadPreviewSource());
        Assert.Same(store.InMemoryText, store.ReadPreviewSource());
        Assert.Equal("hello", store.Read());
    }

    [Fact]
    public void LaterWriteWinsWhenSizedCrossesTheSpillLimit()
    {
        using var store = new ToolOutputStore(memoryLimit: 64, directory: _dir);
        var first = new string('x', 5000);
        var second = new string('y', 7000);

        store.Set(first);
        store.Set(second);

        Assert.True(store.IsSpilled);
        Assert.Equal(second, store.Read());
    }

    [Fact]
    public async Task ShrinkingBackToMemoryDropsTheSpillFile()
    {
        using var store = new ToolOutputStore(memoryLimit: 64, directory: _dir);
        store.Set(new string('z', 5000));
        Assert.True(store.IsSpilled);

        store.Set("small");

        Assert.False(store.IsSpilled);
        Assert.Equal("small", store.Read());
        // 旧文件的删除挂在写任务之后，轮询等它落地。
        for (var i = 0; i < 40; i++)
        {
            if (!Directory.Exists(_dir) || Directory.GetFiles(_dir).Length == 0) break;
            await Task.Delay(25);
        }
        Assert.Empty(Directory.Exists(_dir) ? Directory.GetFiles(_dir) : []);
    }

    [Fact]
    public void PreviewSourceBuilderKeepsHeadAndTail()
    {
        var text = new string('h', 100) + new string('m', 1000) + new string('t', 100);
        var source = ToolOutputStore.BuildPreviewSource(text, headChars: 100, tailChars: 100);

        Assert.StartsWith(new string('h', 100), source, StringComparison.Ordinal);
        Assert.EndsWith(new string('t', 100), source, StringComparison.Ordinal);
        Assert.Contains(ToolOutputStore.PreviewMarker, source, StringComparison.Ordinal);
        Assert.True(source.Length < text.Length);
    }

    [Fact]
    public async Task RapidUpdatesCoalesceToTheLatestText()
    {
        using var store = new ToolOutputStore(memoryLimit: 64, directory: _dir);
        var latest = "";
        // 连续大正文只保留单槽待写：写线程排空后读到的是最后一份。
        for (var i = 0; i < 20; i++)
        {
            latest = new string((char)('a' + i % 26), 4000 + i);
            store.Set(latest);
        }

        await store.SetAsync(latest);
        Assert.Equal(latest, store.Read());
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task AsyncPreviewWaitsForTheSpillWrite()
    {
        using var store = new ToolOutputStore(memoryLimit: 1024, directory: _dir);
        var text = new string('a', 200_000) + "TAIL";
        store.Set(text);

        var preview = await store.ReadPreviewSourceAsync(headChars: 1024, tailChars: 1024);
        Assert.StartsWith(new string('a', 1024), preview, StringComparison.Ordinal);
        Assert.EndsWith("TAIL", preview, StringComparison.Ordinal);
        // 空省标记 + 首尾片段：预览源不会把全文拉回内存。
        Assert.True(preview.Length <= 1024 + 1024 + ToolOutputStore.PreviewMarker.Length);
    }

    [Fact]
    public async Task TryReadPreviewSourceReturnsBoundedSourceAfterDrain()
    {
        using var store = new ToolOutputStore(memoryLimit: 1024, directory: _dir);
        // SetAsync 等到写线程排空：此刻同步读能拿到有界预览源。
        await store.SetAsync(new string('q', 100_000));

        var source = store.TryReadPreviewSource(headChars: 512, tailChars: 512);
        Assert.NotNull(source);
        Assert.True(source!.Length <= 512 + 512 + ToolOutputStore.PreviewMarker.Length);
    }
}
