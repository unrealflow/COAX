using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 轻量 Markdown 渲染（对标 ChatACP 气泡里的 <c>md-body</c>）：段落、标题、列表、
/// 引用、代码围栏、表格（等宽回退）、行内 <c>code</c> 与 <b>粗体</b>。
///
/// 只做聊天正文用到的子集；颜色一律走样式类（<c>mdText</c> / <c>mdCode</c> …），
/// 因此在 XAML 里用 DynamicResource，换主题包无需重建控件。
/// </summary>
public sealed class MarkdownBlock : ContentControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<MarkdownBlock, string?>(nameof(Text));

    private static readonly FontFamily Mono = FontFamily.Parse("Cascadia Mono,Consolas,ui-monospace,monospace");

    static MarkdownBlock()
    {
        TextProperty.Changed.AddClassHandler<MarkdownBlock>((c, _) => c.Rebuild());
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
        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6 };
        var lines = (Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        string? fence = null;
        var fenceBody = new List<string>();
        var paragraph = new List<string>();
        var table = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "mdText" } };
            AppendInlines(tb.Inlines!, string.Join("\n", paragraph));
            panel.Children.Add(tb);
            paragraph.Clear();
        }

        void FlushTable()
        {
            if (table.Count == 0) return;
            var tb = new TextBlock
            {
                Text = string.Join("\n", table),
                TextWrapping = TextWrapping.Wrap,
                FontFamily = Mono,
                Classes = { "mdCodeText" },
            };
            panel.Children.Add(new Border { Classes = { "mdCode" }, Child = tb });
            table.Clear();
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();

            if (fence is not null)
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    panel.Children.Add(BuildCode(fence, fenceBody));
                    fence = null;
                    fenceBody.Clear();
                }
                else
                {
                    fenceBody.Add(raw);
                }
                continue;
            }

            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                FlushTable();
                fence = trimmed[3..].Trim();
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                FlushTable();
                continue;
            }

            if (trimmed.StartsWith('|') && trimmed.EndsWith('|') && trimmed.Length > 2)
            {
                FlushParagraph();
                table.Add(line);
                continue;
            }

            FlushTable();
            var indent = line.Length - trimmed.Length;

            if (trimmed[0] == '#')
            {
                FlushParagraph();
                var level = trimmed.TakeWhile(c => c == '#').Count();
                var body = trimmed[level..].Trim();
                var tb = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { level <= 1 ? "mdH1" : level == 2 ? "mdH2" : "mdH3" },
                };
                AppendInlines(tb.Inlines!, body);
                panel.Children.Add(tb);
                continue;
            }

            if (IsBullet(trimmed, out var bulletBody))
            {
                FlushParagraph();
                panel.Children.Add(BuildBullet("•", bulletBody, indent));
                continue;
            }

            if (IsOrdered(trimmed, out var marker, out var orderedBody))
            {
                FlushParagraph();
                panel.Children.Add(BuildBullet(marker, orderedBody, indent));
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal) || trimmed == ">")
            {
                FlushParagraph();
                var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "mdQuoteText" } };
                AppendInlines(tb.Inlines!, trimmed.Length > 2 ? trimmed[2..] : "");
                panel.Children.Add(new Border { Classes = { "mdQuote" }, Child = tb });
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                FlushParagraph();
                panel.Children.Add(new Border { Classes = { "mdRule" }, Height = 1 });
                continue;
            }

            paragraph.Add(line);
        }

        if (fence is not null) panel.Children.Add(BuildCode(fence, fenceBody));
        FlushParagraph();
        FlushTable();

        Content = panel;
    }

    private static Control BuildCode(string language, List<string> body)
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        if (language.Length > 0)
        {
            stack.Children.Add(new TextBlock { Text = language, Classes = { "mdCodeLang" } });
        }
        stack.Children.Add(new TextBlock
        {
            Text = string.Join("\n", body),
            FontFamily = Mono,
            TextWrapping = TextWrapping.NoWrap,
            Classes = { "mdCodeText" },
        });
        return new Border
        {
            Classes = { "mdCode" },
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = stack,
            },
        };
    }

    private static Control BuildBullet(string marker, string body, int indent)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(indent * 4, 0, 0, 0),
        };
        var mark = new TextBlock { Text = marker, Classes = { "mdBullet" }, MinWidth = 16 };
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "mdText" } };
        AppendInlines(text.Inlines!, body);
        Grid.SetColumn(mark, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(mark);
        grid.Children.Add(text);
        return grid;
    }

    private static bool IsBullet(string trimmed, out string body)
    {
        if (trimmed.Length > 2 && (trimmed[0] == '-' || trimmed[0] == '*' || trimmed[0] == '+') && trimmed[1] == ' ')
        {
            body = trimmed[2..];
            return true;
        }
        body = "";
        return false;
    }

    private static bool IsOrdered(string trimmed, out string marker, out string body)
    {
        marker = "";
        body = "";
        var i = 0;
        while (i < trimmed.Length && char.IsDigit(trimmed[i])) i++;
        if (i == 0 || i + 1 >= trimmed.Length || trimmed[i] != '.' || trimmed[i + 1] != ' ') return false;
        marker = trimmed[..(i + 1)];
        body = trimmed[(i + 2)..];
        return true;
    }

    /// <summary>行内语法：<c>`code`</c>、<b>**粗体**</b>、<c>[文本](链接)</c>、<c>~~删除~~</c>。</summary>
    private static void AppendInlines(InlineCollection target, string text)
    {
        var buffer = new System.Text.StringBuilder();

        void Flush()
        {
            if (buffer.Length == 0) return;
            target.Add(new Run(buffer.ToString()));
            buffer.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    target.Add(new Run(text[(i + 1)..end]) { FontFamily = Mono, Classes = { "mdInlineCode" } });
                    i = end;
                    continue;
                }
            }

            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    Flush();
                    target.Add(new Run(text[(i + 2)..end]) { FontWeight = FontWeight.SemiBold });
                    i = end + 1;
                    continue;
                }
            }

            if (text[i] == '[')
            {
                var close = text.IndexOf(']', i + 1);
                if (close > i && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var paren = text.IndexOf(')', close + 2);
                    if (paren > close)
                    {
                        Flush();
                        target.Add(new Run(text[(i + 1)..close]) { Classes = { "mdLink" } });
                        i = paren;
                        continue;
                    }
                }
            }

            buffer.Append(text[i]);
        }

        Flush();
    }
}
