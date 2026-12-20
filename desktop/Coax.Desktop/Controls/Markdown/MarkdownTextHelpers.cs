using System.Text;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>Markdown 模型文本提取（U-06 自 MarkdownView 拆出的纯函数，行为等价）。</summary>
internal static class MarkdownTextHelpers
{
    internal static string BlockText(MdBlock block)
    {
        return block switch
        {
            MdParagraph paragraph => ModelText(paragraph.Inlines),
            MdHeading heading => ModelText(heading.Inlines),
            MdListItem list => ModelText(list.Inlines),
            MdQuote quote => ModelText(quote.Inlines),
            MdCodeFence fence => fence.Code,
            MdTable table => string.Join("\n",
                table.Rows.SelectMany(r => r.Cells).Select(ModelText)),
            MdImage image => image.Alt,
            MdMathBlock math => math.Latex,
            MdMermaidBlock mermaid => mermaid.Source,
            MdJsonBlock json => json.Json,
            _ => "",
        };
    }

    internal static string ModelText(IReadOnlyList<MdInline> inlines)
    {
        var builder = new StringBuilder();
        foreach (var inline in inlines) builder.Append(inline.Text);
        return builder.ToString();
    }

    internal static string KindOf(MdBlock block) => block switch
    {
        MdParagraph => "paragraph",
        MdHeading => "heading",
        MdListItem => "list",
        MdQuote => "quote",
        MdCodeFence => "code",
        MdTable => "table",
        MdImage => "image",
        MdRule => "rule",
        MdMathBlock => "math",
        MdMermaidBlock => "mermaid",
        MdJsonBlock => "json",
        _ => "unknown",
    };

    internal static string? TokenLang(string language) => language.Trim().ToLowerInvariant() switch
    {
        "cs" or "csharp" or "c#" or "dotnet" => "cs",
        "ts" or "tsx" or "typescript" or "js" or "jsx" or "mjs" or "javascript" => "ts",
        "json" or "jsonc" => "json",
        "py" or "python" => "py",
        "sh" or "bash" or "zsh" or "shell" or "console" or "ps1" or "powershell" or "pwsh" => "sh",
        "xml" or "html" or "htm" or "axaml" or "xaml" or "csproj" or "svg" => "xml",
        _ => null,
    };

    internal static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '/';
}
