using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using ChatACP.WorkerServer.Core.Text;

namespace Coax.Desktop.Controls;

/// <summary>
/// 工具详情的正文：等宽 + 按内容着色。与 ChatACP 的 tool 详情一致地保留 ANSI 语义，
/// JSON 走 token 配色，diff 按增删行染色；其余文本保持单色（仅保留排版）。
/// 颜色只在这里读一次资源，正文变化时整块重建（工具输出是有限长度的快照）。
/// </summary>
public sealed class CodeText : ContentControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<CodeText, string?>(nameof(Text));

    private static readonly Regex Sgr = new("\u001b\\[([0-9;]*)m", RegexOptions.Compiled);

    static CodeText()
    {
        TextProperty.Changed.AddClassHandler<CodeText>((c, _) => c.Rebuild());
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Content is null) Rebuild();
    }

    public void Rebuild()
    {
        // 清行 / 光标 / OSC 之类非 SGR 序列没有颜色含义，留在正文里就是乱码；
        // SGR（ESC[…m）保留给 AppendAnsi 着色。
        var text = AnsiText.StripNonSgr(Text);
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Classes = { "mono" },
        };
        if (text.Length == 0)
        {
            Content = block;
            return;
        }

        if (text.Contains('\u001b')) AppendAnsi(block.Inlines!, text);
        else if (IsJson(text))
        {
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) block.Inlines!.Add(new Run("\n"));
                foreach (var token in ViewModels.FileViewerViewModel.Scan(lines[i], "json"))
                {
                    var run = new Run(token.Text);
                    if (TokenClass(token.Kind) is { } cls) run.Classes.Add(cls);
                    block.Inlines!.Add(run);
                }
            }
        }
        else if (LooksLikeDiff(text)) AppendDiff(block.Inlines!, text);
        else block.Text = text;

        Content = block;
    }

    private static string? TokenClass(ViewModels.TokenKind kind) => kind switch
    {
        ViewModels.TokenKind.Keyword => "tokKeyword",
        ViewModels.TokenKind.String => "tokString",
        ViewModels.TokenKind.Comment => "tokComment",
        ViewModels.TokenKind.Number => "tokNumber",
        ViewModels.TokenKind.Symbol => "tokSymbol",
        _ => null,
    };

    private static bool IsJson(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[')) return false;
        if (trimmed.Length > 128 * 1024) return false;
        try
        {
            using var _ = JsonDocument.Parse(trimmed);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>unified diff / git diff 的判定：出现 diff 头或 hunk 头时按行染色。</summary>
    private static bool LooksLikeDiff(string text) =>
        text.StartsWith("diff --git", StringComparison.Ordinal) ||
        text.Contains("\n@@ ", StringComparison.Ordinal) ||
        text.StartsWith("@@ ", StringComparison.Ordinal) ||
        text.Contains("\n--- a/", StringComparison.Ordinal);

    private void AppendDiff(InlineCollection target, string text)
    {
        var normal = Brush("CoaxFg");
        var add = Brush("CoaxOk");
        var del = Brush("CoaxErr");
        var meta = Brush("CoaxTokKeyword");
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) target.Add(new Run("\n"));
            var line = lines[i];
            var brush = line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal) ? add
                : line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal) ? del
                : line.StartsWith("@@", StringComparison.Ordinal) ? meta
                : normal;
            target.Add(new Run(line) { Foreground = brush });
        }
    }

    /// <summary>ANSI SGR：只处理常用的前景 30–37/90–97 与重置；其它控制序列原样丢掉。</summary>
    private void AppendAnsi(InlineCollection target, string text)
    {
        var current = Brush("CoaxFg");
        var cursor = 0;
        foreach (Match match in Sgr.Matches(text))
        {
            if (match.Index > cursor) target.Add(new Run(text[cursor..match.Index]) { Foreground = current });
            current = ApplySgr(match.Groups[1].Value, current);
            cursor = match.Index + match.Length;
        }
        if (cursor < text.Length) target.Add(new Run(text[cursor..]) { Foreground = current });
    }

    private IBrush? ApplySgr(string codes, IBrush? current)
    {
        var brush = current;
        foreach (var part in codes.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var code)) continue;
            brush = code switch
            {
                0 => Brush("CoaxFg"),
                30 or 90 => Brush("CoaxMuted"),
                31 or 91 => Brush("CoaxErr"),
                32 or 92 => Brush("CoaxOk"),
                33 or 93 => Brush("CoaxWarn"),
                34 or 94 => Brush("CoaxRunning"),
                35 or 95 => Brush("CoaxPurple"),
                36 or 96 => Brush("CoaxTokType"),
                37 or 97 => Brush("CoaxFg"),
                _ => brush,
            };
        }
        return brush;
    }

    private IBrush? Brush(string key) =>
        this.TryFindResource(key, out var value) && value is IBrush brush
            ? brush
            : Brushes.Gray;
}
