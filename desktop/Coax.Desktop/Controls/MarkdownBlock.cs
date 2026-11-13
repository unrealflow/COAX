using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Coax.Desktop.Controls;

/// <summary>
/// 轻量 Markdown 渲染（对标 ChatACP 气泡里的 <c>md-body</c>）：段落、标题、列表（含任务列表）、
/// 引用、代码围栏、真实表格、图片，行内 <c>code</c> / <b>粗体</b> / <i>斜体</i> / <s>删除线</s> / 链接。
///
/// 颜色一律走样式类（<c>mdText</c> / <c>mdCode</c> …），因此换主题包无需重建控件。
/// 相对图片路径按 <see cref="BasePath"/> 解析（文件查看器传 Markdown 所在目录；聊天正文留空，解析失败只显示 alt）。
/// </summary>
public sealed class MarkdownBlock : ContentControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<MarkdownBlock, string?>(nameof(Text));

    /// <summary>相对路径基准目录（图片等）。为空时按进程工作目录解析。</summary>
    public static readonly StyledProperty<string?> BasePathProperty =
        AvaloniaProperty.Register<MarkdownBlock, string?>(nameof(BasePath));

    private static readonly FontFamily Mono = FontFamily.Parse("Cascadia Mono,Consolas,ui-monospace,monospace");

    static MarkdownBlock()
    {
        TextProperty.Changed.AddClassHandler<MarkdownBlock>((c, _) => c.Rebuild());
        BasePathProperty.Changed.AddClassHandler<MarkdownBlock>((c, _) => c.Rebuild());
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string? BasePath
    {
        get => GetValue(BasePathProperty);
        set => SetValue(BasePathProperty, value);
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
        List<string>? math = null;

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            // 整段只有一张图片时按块级图片渲染（`![alt](path)`）。
            if (paragraph.Count == 1 && TryParseImage(paragraph[0].Trim(), out var alt, out var src))
            {
                panel.Children.Add(BuildImage(alt, src));
                paragraph.Clear();
                return;
            }
            var joined = string.Join("\n", paragraph);
            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "mdText" } };
            AppendInlines(tb.Inlines!, joined);
            AttachLinkHandler(tb, joined);
            panel.Children.Add(tb);
            paragraph.Clear();
        }

        void FlushTable()
        {
            if (table.Count == 0) return;
            panel.Children.Add(BuildTable(table));
            table.Clear();
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();

            if (fence is not null)
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    panel.Children.Add(BuildFence(fence, fenceBody));
                    fence = null;
                    fenceBody.Clear();
                }
                else
                {
                    fenceBody.Add(raw);
                }
                continue;
            }

            if (math is not null)
            {
                var trimmedMath = line.Trim();
                if (trimmedMath.EndsWith("$$", StringComparison.Ordinal))
                {
                    var tail = trimmedMath[..^2];
                    if (tail.Trim().Length > 0) math.Add(tail);
                    panel.Children.Add(BuildMathBlock(string.Join("\n", math)));
                    math = null;
                }
                else
                {
                    math.Add(raw);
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

            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                FlushParagraph();
                FlushTable();
                var rest = trimmed[2..];
                if (rest.Length >= 2 && rest.EndsWith("$$", StringComparison.Ordinal))
                {
                    panel.Children.Add(BuildMathBlock(rest[..^2].Trim()));
                }
                else
                {
                    math = [];
                    if (rest.Trim().Length > 0) math.Add(rest);
                }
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
                // 允许 `#标题`（无空格）之外的常见写法；6 级标题归入第三档样式。
                var body = trimmed[level..].Trim();
                if (body.Length == 0) body = trimmed;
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
                var quote = trimmed.Length > 2 ? trimmed[2..] : "";
                var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "mdQuoteText" } };
                AppendInlines(tb.Inlines!, quote);
                AttachLinkHandler(tb, quote);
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

        if (fence is not null) panel.Children.Add(BuildFence(fence, fenceBody));
        if (math is not null) panel.Children.Add(BuildMathBlock(string.Join("\n", math)));
        FlushParagraph();
        FlushTable();

        Content = panel;
    }

    /// <summary>围栏分发：mermaid 画图、math/latex/tex 公式，其余按代码块渲染。</summary>
    private Control BuildFence(string language, List<string> body)
    {
        var lang = language.Trim().ToLowerInvariant();
        if (lang is "mermaid") return BuildMermaid(body);
        if (lang is "math" or "latex" or "tex") return BuildMathBlock(string.Join("\n", body));
        return BuildCode(language, body);
    }

    private static Control BuildMermaid(List<string> body)
    {
        var view = new MermaidView
        {
            Source = string.Join("\n", body),
            FontSize = 12,
            Margin = new Thickness(12, 10),
        };
        return new Border
        {
            Classes = { "mdMermaid" },
            // 不做横向滚动：MermaidView 自己在 MeasureOverride 里等比缩到可用宽度，
            // 否则 ScrollViewer 会用无限宽测量，图右侧的节点被裁掉。
            Child = view,
        };
    }

    private static Control BuildMathBlock(string latex)
    {
        var view = new MathView
        {
            Latex = latex,
            Display = true,
            FontSize = 17,
            Margin = new Thickness(14, 8),
        };
        return new Border
        {
            Classes = { "mdMathBlock" },
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = view,
            },
        };
    }

    /// <summary>代码围栏：头部条（语言 + 复制）+ 横向可滚动的 mono 正文。</summary>
    private Control BuildCode(string language, List<string> body)
    {
        var code = string.Join("\n", body);
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        // nx `.code-header{padding:5px 10px;background:fg 8%;border-bottom:1px line 70%}`：
        // 头部条在横向滚动区之外（只有 `pre` 是 overflow-x），语言名由 CSS 转大写。
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = language.Length > 0 ? language.ToUpperInvariant() : "CODE",
            Classes = { "mdCodeLang" },
            VerticalAlignment = VerticalAlignment.Center,
        });
        var copy = new Button { Content = "复制", Classes = { "miniBtn" }, Margin = new Thickness(8, 0, 0, 0) };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clip)
                {
                    await clip.SetTextAsync(code);
                    copy.Content = "已复制";
                }
            }
            catch
            {
                copy.Content = "复制失败";
            }
        };
        Grid.SetColumn(copy, 1);
        header.Children.Add(copy);
        stack.Children.Add(new Border { Classes = { "mdCodeHead" }, Child = header });
        stack.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = code,
                FontFamily = Mono,
                TextWrapping = TextWrapping.NoWrap,
                Classes = { "mdCodeText" },
            },
        });
        return new Border { Classes = { "mdCode" }, Child = stack };
    }

    /// <summary>
    /// 段落含 `[文本](链接)` 时整行可点：点开第一个链接。Avalonia 的 Inline 不接收指针事件，
    /// 所以点击落点是承载 Inline 的 TextBlock（单段多链接的精确命中留作后续增强）。
    /// </summary>
    private void AttachLinkHandler(TextBlock tb, string text)
    {
        var url = FirstLinkOf(text);
        if (url is null) return;
        tb.Cursor = new Cursor(StandardCursorType.Hand);
        tb.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            OpenLink(url);
        };
    }

    private static string? FirstLinkOf(string text)
    {
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] != '[' || (i > 0 && text[i - 1] == '!')) continue;
            var close = text.IndexOf(']', i + 1);
            if (close < 0 || close + 1 >= text.Length || text[close + 1] != '(') continue;
            var paren = text.IndexOf(')', close + 2);
            if (paren > close) return text[(close + 2)..paren].Trim();
        }
        return null;
    }

    private async void OpenLink(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ||
                 uri.Scheme == Uri.UriSchemeMailto))
            {
                if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(uri);
                return;
            }

            var path = Path.IsPathRooted(url)
                ? url
                : Path.GetFullPath(Path.Combine(BasePath ?? Environment.CurrentDirectory, url));
            if (File.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // 打不开链接时静默（不让查看器崩）。
        }
    }

    private Control BuildBullet(string marker, string body, int indent)
    {
        // 任务列表：`- [ ]` / `- [x]`（marker 之后先出现方括号）。GitHub 语义，勾选态只读展示。
        var glyph = marker;
        var text = body;
        if (body.Length >= 3 && body[0] == '[' && body[2] == ']')
        {
            var done = body.Length > 1 && (body[1] == 'x' || body[1] == 'X');
            glyph = done ? "☑" : "☐";
            text = body[3..].TrimStart();
        }

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(indent * 4, 0, 0, 0),
        };
        var mark = new TextBlock
        {
            Text = glyph,
            Classes = { glyph is "☐" or "☑" ? "mdTask" : "mdBullet" },
            MinWidth = 16,
        };
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "mdText" } };
        AppendInlines(tb.Inlines!, text);
        AttachLinkHandler(tb, text);
        Grid.SetColumn(mark, 0);
        Grid.SetColumn(tb, 1);
        grid.Children.Add(mark);
        grid.Children.Add(tb);
        return grid;
    }

    /// <summary>
    /// 真实表格：首行表头（随后紧跟的 `|---|:--:|` 分隔行丢弃），逐格加右侧/下侧 1px 分隔线。
    /// 旧实现把整张表投进等宽代码块，窄列与中文都无法对齐。
    /// </summary>
    private static Control BuildTable(List<string> rows)
    {
        var parsed = rows.Select(SplitCells).Where(c => c.Count > 0).ToList();
        if (parsed.Count == 0) return new Border();

        var hasSeparator = parsed.Count > 1 && parsed[1].All(IsSeparatorCell);
        var header = parsed[0];
        var bodyRows = hasSeparator ? parsed.Skip(2).ToList() : parsed.Skip(1).ToList();
        var columns = parsed.Max(c => c.Count);
        if (columns == 0) return new Border();

        var grid = new Grid();
        for (var c = 0; c < columns; c++)
        {
            // 等分列宽：表格在查看器与聊天正文里都能按容器宽度折行，不产生横向溢出。
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        }

        var row = 0;
        void AddRow(IReadOnlyList<string> cells, bool isHeader)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < columns; c++)
            {
                var value = c < cells.Count ? cells[c] : "";
                var tb = new TextBlock { TextWrapping = TextWrapping.Wrap };
                AppendInlines(tb.Inlines!, value);
                tb.Classes.Add(isHeader ? "mdTableHead" : "mdTableCell");
                var cell = new Border { Classes = { "mdTableCellBox" }, Child = tb };
                if (isHeader) cell.Classes.Add("mdTableHeadBox");
                Grid.SetColumn(cell, c);
                Grid.SetRow(cell, row);
                grid.Children.Add(cell);
            }
            row++;
        }

        AddRow(header, true);
        foreach (var cells in bodyRows) AddRow(cells, false);
        return new Border { Classes = { "mdTable" }, Child = grid };
    }

    private static List<string> SplitCells(string line)
    {
        var body = line.Trim();
        if (body.StartsWith('|')) body = body[1..];
        if (body.EndsWith('|') && !body.EndsWith("\\|", StringComparison.Ordinal)) body = body[..^1];

        var cells = new List<string>();
        var buffer = new System.Text.StringBuilder();
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '\\' && i + 1 < body.Length && body[i + 1] == '|')
            {
                buffer.Append('|');
                i++;
                continue;
            }
            if (body[i] == '|')
            {
                cells.Add(buffer.ToString().Trim());
                buffer.Clear();
                continue;
            }
            buffer.Append(body[i]);
        }
        cells.Add(buffer.ToString().Trim());
        return cells;
    }

    private static bool IsSeparatorCell(string cell)
    {
        var t = cell.Trim();
        if (t.Length < 3) return false;
        t = t.TrimStart(':').TrimEnd(':');
        return t.Length >= 3 && t.All(c => c == '-');
    }

    /// <summary>块级图片：仅接受本地存在的文件（http/https 不联网加载，退化为 alt 文案）。</summary>
    private Control BuildImage(string alt, string source)
    {
        var path = ResolveLocalPath(source);
        if (path is not null && File.Exists(path))
        {
            try
            {
                var image = new Image
                {
                    Source = new Bitmap(path),
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    MaxHeight = 420,
                    Classes = { "mdImage" },
                };
                // R2：点开大图（OverlayLayer 全窗浮层，点背景或 Esc 关闭）。
                image.Cursor = new Cursor(StandardCursorType.Hand);
                image.PointerPressed += (_, e) =>
                {
                    e.Handled = true;
                    ShowLightbox(image.Source!);
                };
                return image;
            }
            catch (Exception)
            {
                // 图片格式不支持：落到 alt 文案，不打断整篇渲染。
            }
        }
        return new TextBlock { Text = alt, TextWrapping = TextWrapping.Wrap, Classes = { "mdImageAlt" } };
    }

    /// <summary>灯箱：交给共享的 ImageLightbox（Markdown 图片与附件缩略图同一条路径）。</summary>
    private void ShowLightbox(IImage source) => ImageLightbox.Show(TopLevel.GetTopLevel(this), source);

    private string? ResolveLocalPath(string source)
    {        var src = source.Trim();
        if (src.Length == 0) return null;
        if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        src = Uri.UnescapeDataString(src);
        if (Path.IsPathRooted(src)) return src;
        var baseDir = string.IsNullOrWhiteSpace(BasePath) ? Environment.CurrentDirectory : BasePath!;
        return Path.GetFullPath(Path.Combine(baseDir, src));
    }

    private static bool TryParseImage(string line, out string alt, out string source)
    {
        alt = "";
        source = "";
        if (!line.StartsWith("![", StringComparison.Ordinal)) return false;
        var close = line.IndexOf(']', 2);
        if (close < 0 || close + 1 >= line.Length || line[close + 1] != '(') return false;
        var paren = line.LastIndexOf(')');
        if (paren <= close + 2) return false;
        alt = line[2..close];
        source = line[(close + 2)..paren].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return source.Length > 0;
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

    /// <summary>行内语法：`code`、**粗体**、*斜体* / _斜体_、~~删除线~~、[文本](链接)、![alt](src)（行内降级为 alt）、$…$（MathView）。</summary>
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
            // 行内公式：嵌入真实 MathView。Unicode 上下标靠字体字形，缺字会渲染成点。
            if (text[i] == '$')
            {
                var mathEnd = FindInlineMathEnd(text, i);
                if (mathEnd > i)
                {
                    Flush();
                    target.Add(new InlineUIContainer
                    {
                        Child = new MathView
                        {
                            Latex = text[(i + 1)..mathEnd],
                            Display = false,
                            FontSize = 14,
                            Margin = new Thickness(1, 0, 1, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        BaselineAlignment = BaselineAlignment.Center,
                    });
                    i = mathEnd;
                    continue;
                }
            }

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

            if (text[i] == '!' && i + 1 < text.Length && text[i + 1] == '[' && TryParseImage(text[i..], out var alt, out _))
            {
                // 行内图片没有块级布局：显示 alt（对齐 GitHub 的降级行为）。
                var close = text.IndexOf(']', i + 2);
                var paren = text.IndexOf(')', close + 2);
                if (close > i && paren > close)
                {
                    Flush();
                    target.Add(new Run(alt) { Classes = { "mdImageAlt" } });
                    i = paren;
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

            if (text[i] == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    Flush();
                    target.Add(new Run(text[(i + 2)..end]) { TextDecorations = TextDecorations.Strikethrough });
                    i = end + 1;
                    continue;
                }
            }

            if ((text[i] == '*' || text[i] == '_') && i + 1 < text.Length && text[i + 1] != ' ')
            {
                var end = text.IndexOf(text[i], i + 1);
                if (end > i + 1)
                {
                    Flush();
                    target.Add(new Run(text[(i + 1)..end]) { FontStyle = FontStyle.Italic });
                    i = end;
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
                        target.Add(new Run(text[(i + 1)..close])
                        {
                            Classes = { "mdLink" },
                            TextDecorations = TextDecorations.Underline,
                        });
                        i = paren;
                        continue;
                    }
                }
            }

            buffer.Append(text[i]);
        }

        Flush();
    }

    /// <summary>
    /// 行内 <c>$…$</c> 的收尾定位：按 GitHub 规则要求开符号后非空白、收符号前非空白且后面不是数字，
    /// 避免把价格写法（<c>$5 and $6</c>）误判为公式。找不到返回 -1。
    /// </summary>
    private static int FindInlineMathEnd(string text, int open)
    {
        if (open + 1 >= text.Length) return -1;
        if (char.IsWhiteSpace(text[open + 1]) || text[open + 1] == '$') return -1;
        for (var i = open + 2; i < text.Length; i++)
        {
            if (text[i] != '$') continue;
            if (char.IsWhiteSpace(text[i - 1])) continue;
            if (i + 1 < text.Length && char.IsDigit(text[i + 1])) continue;
            return i;
        }
        return -1;
    }
}
