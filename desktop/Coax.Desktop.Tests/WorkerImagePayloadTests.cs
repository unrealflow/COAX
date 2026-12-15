using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using Coax.Desktop.Services;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// worker 面板附图（ChatACP d91a12a）的线上形状：ACP content blocks 怎么拼、回显留什么。
/// 这两处错了会直接表现成「agent 收不到图」或「每条 snapshot 复制几十 MB base64」。
/// </summary>
public sealed class WorkerImagePayloadTests
{
    [Fact]
    public void BuildsTextThenImageBlocks()
    {
        var blocks = WorkerPool.BuildPromptBlocks("看下这张图",
        [
            new WorkerMessageImage { MimeType = "image/png", Data = "AAAA" },
            new WorkerMessageImage { MimeType = "image/jpeg", Data = "BBBB" },
        ]);

        Assert.Equal(3, blocks.Count);
        Assert.Equal("text", (string?)blocks[0]["type"]);
        Assert.Equal("看下这张图", (string?)blocks[0]["text"]);
        Assert.Equal("image", (string?)blocks[1]["type"]);
        Assert.Equal("image/png", (string?)blocks[1]["mimeType"]);
        Assert.Equal("AAAA", (string?)blocks[1]["data"]);
        Assert.Equal("image/jpeg", (string?)blocks[2]["mimeType"]);
    }

    [Fact]
    public void EmptyTextOmitsTextBlock()
    {
        // 纯图片消息：只有 image 块，不发空 text 块（有些 agent 会拒空块）。
        var blocks = WorkerPool.BuildPromptBlocks("", [new WorkerMessageImage { Data = "AAAA" }]);
        Assert.Single(blocks);
        Assert.Equal("image", (string?)blocks[0]["type"]);
    }

    [Fact]
    public void FallsBackToDataUrlBody()
    {
        // 只有 dataUrl 的图片（历史回放形态）也要能用。
        var blocks = WorkerPool.BuildPromptBlocks("x",
            [new WorkerMessageImage { MimeType = "image/png", DataUrl = "data:image/png;base64,ZZZZ" }]);
        Assert.Equal(2, blocks.Count);
        Assert.Equal("ZZZZ", (string?)blocks[1]["data"]);
    }

    [Fact]
    public void SkipsImagesWithoutBytes()
    {
        // 回显副本（Data 被丢掉、只有 MimeType）不能凭空变成空 data 块。
        var blocks = WorkerPool.BuildPromptBlocks("x",
        [
            new WorkerMessageImage { MimeType = "image/png" },
            new WorkerMessageImage { MimeType = "image/png", Data = "OK" },
        ]);
        Assert.Equal(2, blocks.Count);
        Assert.Equal("OK", (string?)blocks[1]["data"]);
    }

    [Fact]
    public void UnknownMimeFallsBackToPng()
    {
        var blocks = WorkerPool.BuildPromptBlocks("x", [new WorkerMessageImage { Data = "OK" }]);
        // blocks[0] 是文本块，图片从下标 1 开始。
        Assert.Equal("image/png", (string?)blocks[1]["mimeType"]);
    }

    [Fact]
    public void DataOfDataUrlHandlesBothShapes()
    {
        Assert.Equal("ZZZ", WorkerPool.DataOfDataUrl("data:image/png;base64,ZZZ"));
        Assert.Null(WorkerPool.DataOfDataUrl("file:///D:/x/y.png"));
        Assert.Null(WorkerPool.DataOfDataUrl(null));
    }

    [Fact]
    public void EchoDropsInlineBytesButKeepsThumbnailSource()
    {
        var echo = WorkerPool.EchoImages(
        [
            new WorkerMessageImage { MimeType = "image/png", Data = "AAAA", DataUrl = "file:///D:/x/y.png" },
        ]);

        var only = Assert.Single(echo);
        Assert.Equal("image/png", only.MimeType);
        // 全量 base64 必须丢掉：它是每条 snapshot / SSE 都要复制的部分。
        Assert.Null(only.Data);
        Assert.Equal("file:///D:/x/y.png", only.DataUrl);
    }
}
