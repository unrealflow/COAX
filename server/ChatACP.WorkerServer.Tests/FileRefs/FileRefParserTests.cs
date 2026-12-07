using Coax.Acp;
using Xunit;

namespace ChatACP.WorkerServer.Tests.FileRefs;

public class FileRefParserTests
{
    // ───────────────────────── TryParse：路径与行号 ─────────────────────────

    [Fact]
    public void Parse_WindowsAbsolutePath()
    {
        Assert.True(FileRefParser.TryParse(@"C:\x\a.ts", out var reference));
        Assert.Equal(@"C:\x\a.ts", reference.Path);
        Assert.False(reference.HasLine);
        Assert.Null(reference.EndLine);
        Assert.Null(reference.Column);
    }

    [Fact]
    public void Parse_WindowsPathWithLine()
    {
        Assert.True(FileRefParser.TryParse(@"C:\x\a.ts:12", out var reference));
        Assert.Equal(@"C:\x\a.ts", reference.Path);
        Assert.Equal(12, reference.StartLine);
        Assert.Null(reference.EndLine);
    }

    [Fact]
    public void Parse_LineRange()
    {
        Assert.True(FileRefParser.TryParse(@"C:\x\a.ts:12-20", out var reference));
        Assert.Equal(@"C:\x\a.ts", reference.Path);
        Assert.Equal(12, reference.StartLine);
        Assert.Equal(20, reference.EndLine);
    }

    [Fact]
    public void Parse_HashLineSuffix()
    {
        Assert.True(FileRefParser.TryParse("C#/foo.ts#L10", out var reference));
        Assert.Equal("C#/foo.ts", reference.Path);
        Assert.Equal(10, reference.StartLine);
        Assert.Null(reference.EndLine);
    }

    [Fact]
    public void Parse_HashLineRange()
    {
        Assert.True(FileRefParser.TryParse("src/a.ts#L10-L20", out var reference));
        Assert.Equal("src/a.ts", reference.Path);
        Assert.Equal(10, reference.StartLine);
        Assert.Equal(20, reference.EndLine);
    }

    [Fact]
    public void Parse_LineAndColumn()
    {
        Assert.True(FileRefParser.TryParse("src/a.ts:10:4", out var reference));
        Assert.Equal("src/a.ts", reference.Path);
        Assert.Equal(10, reference.StartLine);
        Assert.Equal(4, reference.Column);
    }

    [Fact]
    public void Parse_UncPath()
    {
        Assert.True(FileRefParser.TryParse(@"\\server\share\a.cs", out var reference));
        Assert.Equal(@"\\server\share\a.cs", reference.Path);
    }

    [Fact]
    public void Parse_DotFileUsesOwnExtension()
    {
        Assert.True(FileRefParser.HasKnownExtension(".env"));
        Assert.True(FileRefParser.TryParse(".env", out var reference));
        Assert.Equal(".env", reference.Path);
    }

    [Fact]
    public void Parse_TooLongIsRejected()
    {
        var path = "src/" + new string('a', 240) + ".ts";
        Assert.True(path.Length > FileRefParser.MaxReferenceLength);
        Assert.False(FileRefParser.TryParse(path, out _));
    }

    [Fact]
    public void Parse_DriveLetterIsNotALineNumber()
    {
        Assert.False(FileRefParser.TryParse("C:12", out _));
    }

    [Fact]
    public void Parse_UnknownExtensionIsRejected()
    {
        Assert.False(FileRefParser.TryParse("src/a", out _));
        Assert.False(FileRefParser.TryParse("src/a.unknownext", out _));
    }

    [Fact]
    public void Parse_UrlIsRejected()
    {
        Assert.False(FileRefParser.TryParse("https://example.com/a.ts", out _));
    }

    [Fact]
    public void Parse_WhitespaceIsRejected()
    {
        Assert.False(FileRefParser.TryParse("src/a b.ts", out _));
    }

    // ───────────────────────── 裸路径与行内判定 ─────────────────────────

    [Fact]
    public void Bare_RequiresPathSeparator()
    {
        Assert.True(FileRefParser.TryParse("a.ts", out _));
        Assert.False(FileRefParser.TryParseBare("a.ts", out _));
        Assert.True(FileRefParser.TryParseBare("src/a.ts", out _));
        Assert.True(FileRefParser.TryParseBare(@"src\a.ts", out _));
    }

    [Fact]
    public void LooksLikeFileRef_MatchesInlineCodeShapes()
    {
        Assert.True(FileRefParser.LooksLikeFileRef("CoaxPalette.cs"));
        Assert.False(FileRefParser.LooksLikeFileRef("Hello"));
    }

    // ───────────────────────── Scan：正文扫描 ─────────────────────────

    [Fact]
    public void Scan_FindsEveryReferenceInOrder()
    {
        var spans = FileRefParser.Scan("改 src/a.ts:12 和 docs/x.md，另见 README");
        Assert.Equal(2, spans.Count);
        Assert.Equal("src/a.ts", spans[0].Reference.Path);
        Assert.Equal(12, spans[0].Reference.StartLine);
        Assert.Equal("docs/x.md", spans[1].Reference.Path);
        Assert.Equal("src/a.ts:12", "改 src/a.ts:12 和 docs/x.md，另见 README".Substring(spans[0].Start, spans[0].Length));
    }

    [Fact]
    public void Scan_StopsAtChinesePunctuation()
    {
        const string text = "见 src/a.ts。";
        var spans = FileRefParser.Scan(text);
        Assert.Single(spans);
        Assert.Equal("src/a.ts", text.Substring(spans[0].Start, spans[0].Length));
    }

    [Fact]
    public void Scan_HandlesParentheses()
    {
        const string text = "(src/a.ts:5)";
        var spans = FileRefParser.Scan(text);
        Assert.Single(spans);
        Assert.Equal("src/a.ts:5", text.Substring(spans[0].Start, spans[0].Length));
        Assert.Equal(1, spans[0].Start);
    }

    [Fact]
    public void Scan_RequiresStartBoundary()
    {
        Assert.Empty(FileRefParser.Scan("(x)src/a.ts"));
    }

    [Fact]
    public void Scan_SkipsUrls()
    {
        Assert.Empty(FileRefParser.Scan("https://example.com/a.ts"));
    }

    [Fact]
    public void Scan_ReturnsNothingForLongInput()
    {
        var text = new string('a', 20_001);
        Assert.Empty(FileRefParser.Scan(text));
    }
}
