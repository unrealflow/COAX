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

        var preview = store.TryReadPreviewSource(headChars: 1024, tailChars: 1024)!;
        Assert.True(preview.Length <= 1024 + 1024 + ToolOutputStore.PreviewMarker.Length);
        Assert.StartsWith(new string('a', 1024), preview, StringComparison.Ordinal);
        Assert.EndsWith("TAIL", preview, StringComparison.Ordinal);
        Assert.Equal(preview.Length, store.TryReadPreviewSource(headChars: 1024, tailChars: 1024)!.Length);
        Assert.Equal(
            ToolOutputStore.BuildPreviewSource(text).Length,
            store.PreviewSourceLength);

        Assert.Equal(text, await store.ReadAsync());
        Assert.Equal(text, await store.ReadAsync());
    }

    [Fact]
    public async Task SmallTextStaysInMemoryAndReusesTheSameString()
    {
        using var store = new ToolOutputStore(memoryLimit: 4096, directory: _dir);
        store.Set("hello");

        Assert.False(store.IsSpilled);
        Assert.Equal("hello", store.InMemoryText);
        Assert.Equal("hello", store.TryReadPreviewSource());
        Assert.Same(store.InMemoryText, store.TryReadPreviewSource());
        Assert.Equal("hello", await store.ReadAsync());
    }

    [Fact]
    public async Task TextWithinPreviewBudgetStaysInMemoryEvenIfLimitIsSmaller()
    {
        using var store = new ToolOutputStore(memoryLimit: 4, directory: _dir);
        // 不超过首尾预览预算：落盘省不下内存，缓存还会持有整份正文，因此强制留在内存。
        var text = new string('m',
            ToolOutputStore.PreviewSliceChars * 2 + ToolOutputStore.PreviewMarker.Length);
        store.Set(text);

        Assert.False(store.IsSpilled);
        Assert.Equal(text, store.InMemoryText);
        Assert.Equal(text, await store.ReadAsync());
    }

    [Fact]
    public async Task LaterWriteWinsWhenSizedCrossesTheSpillLimit()
    {
        using var store = new ToolOutputStore(memoryLimit: 64, directory: _dir);
        var first = new string('x', 40_000);
        var second = new string('y', 50_000);

        store.Set(first);
        store.Set(second);

        Assert.True(store.IsSpilled);
        Assert.Equal(second, await store.ReadAsync());
    }

    [Fact]
    public async Task ShrinkingBackToMemoryDropsTheSpillFile()
    {
        using var store = new ToolOutputStore(memoryLimit: 64, directory: _dir);
        store.Set(new string('z', 40_000));
        Assert.True(store.IsSpilled);

        store.Set("small");

        Assert.False(store.IsSpilled);
        Assert.Equal("small", await store.ReadAsync());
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
            latest = new string((char)('a' + i % 26), 40_000 + i);
            store.Set(latest);
        }

        await store.SetAsync(latest);
        Assert.Equal(latest, await store.ReadAsync());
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

    [Fact]
    public async Task LargeSetExposesPreviewBeforeDrain()
    {
        using var store = new ToolOutputStore(memoryLimit: 1024, directory: _dir);
        var text = new string('a', 200_000) + "TAIL";

        store.Set(text);

        // 写盘还没完成也必须能拿到预览，且与默认预算的折叠结果一致。
        Assert.Equal(ToolOutputStore.BuildPreviewSource(text), await store.ReadPreviewSourceAsync());
    }

    [Fact]
    public void ConsecutiveSetsReplacePreviewImmediately()
    {
        using var store = new ToolOutputStore(memoryLimit: 256, directory: _dir);
        var first = new string('x', 80_000) + "FIRST";
        var second = new string('y', 90_000) + "SECOND";

        store.Set(first);
        store.Set(second);

        Assert.Equal(ToolOutputStore.BuildPreviewSource(second), store.TryReadPreviewSource());
    }

    [Fact]
    public async Task PreviewStaysConsistentAcrossDrain()
    {
        using var store = new ToolOutputStore(memoryLimit: 1024, directory: _dir);
        var text = new string('z', 120_000) + "TAIL";
        store.Set(text);

        var beforeDrain = store.TryReadPreviewSource();
        Assert.NotNull(beforeDrain);

        await store.ReadAsync();

        Assert.Equal(beforeDrain, await store.ReadPreviewSourceAsync());
        Assert.Equal(ToolOutputStore.BuildPreviewSource(text), await store.ReadPreviewSourceAsync());
    }

    [Fact]
    public async Task ReadFallsBackToPreviewAfterSpillFileIsDeleted()
    {
        using var store = new ToolOutputStore(memoryLimit: 64, directory: _dir);
        var text = new string('d', 60_000) + "END";
        var expectedPreview = ToolOutputStore.BuildPreviewSource(text);

        store.Set(text);
        Assert.Equal(expectedPreview, store.TryReadPreviewSource());
        await store.ReadAsync();

        Directory.Delete(_dir, recursive: true);

        // 文件没了：完整正文 Read 退回内存段（落盘后为空串），不拿预览冒充；预览 API 仍可用。
        Assert.Equal("", await store.ReadAsync());
        Assert.Equal(expectedPreview, store.TryReadPreviewSource());
    }

    [Fact]
    public async Task ReplacingSpilledTextReusesTheSameFile()
    {
        using var store = new ToolOutputStore(memoryLimit: 4, directory: _dir);
        await store.SetAsync(new string('f', 40_000));
        var files = Directory.GetFiles(_dir);

        await store.SetAsync(new string('s', 45_000));

        Assert.Equal(files.Length, Directory.GetFiles(_dir).Length);
        Assert.Equal(new string('s', 45_000), await store.ReadAsync());
    }

    [Fact]
    public void DisposeBeforeDrainReleasesSpillFile()
    {
        var store = new ToolOutputStore(memoryLimit: 64, directory: _dir);
        store.Set(new string('q', 80_000));
        store.Dispose();

        Assert.False(store.IsSpilled);
        Assert.Empty(Directory.Exists(_dir) ? Directory.GetFiles(_dir) : []);
    }
}
