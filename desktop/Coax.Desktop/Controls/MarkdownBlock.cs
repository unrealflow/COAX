using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ChatACP.WorkerServer.Core.Text;
using Coax.Acp;
using Coax.Desktop.Services;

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

    /// <summary>
    /// Run 本身没有 Tag：文件引用的原文挂在弱表上，控件释放后自动回收。
    /// 行内代码、正文裸路径与工具链接共用这张表；行号后缀由 <see cref="FileRefParser"/> 统一解析。
    /// </summary>
    private static readonly ConditionalWeakTable<Run, string> FileRefs = new();

    /// <summary>Markdown 链接 <c>[文本](目标)</c> 的目标：点击时按字符命中这一段，而不是整段首个链接。</summary>
    private static readonly ConditionalWeakTable<Run, string> LinkTargets = new();

    public static readonly RoutedEvent<FileRefEventArgs> FileRefInvokedEvent =
        RoutedEvent.Register<MarkdownBlock, FileRefEventArgs>(nameof(FileRefInvoked), RoutingStrategies.Bubble);

    /// <summary>超过这个行数就分块构建：整篇同步解析会把 UI 线程按在长文档上。</summary>
    private const int ProgressiveLineLimit = 400;

    /// <summary>
    /// 首次装载（新建控件、内容一次性到位）走到这个行数仍同步解析。
    /// 分块构建每添一批行就触发一次整篇重排，长历史一次重建二十来行时，
    /// 反复布局会把原生文本对象堆到几百 MB；首次装载只排一次更省。
    /// </summary>
    private const int FullParseLineLimit = 2000;

    /// <summary>分块构建的推进粒度：一次 ProcessLines 只添二十来行，单片内可以多次让出。</summary>
    private const int ProgressiveSubChunkLines = 20;

    /// <summary>分块构建的单片上限（毫秒）：单块（代码围栏 / 表格）再大也不吃掉整帧余量。</summary>
    private const int ProgressiveSliceMs = 5;

    // 分块构建期间跨块保留的解析状态（围栏 / 公式 / 段落 / 表格）；同一时刻只有最新一代在写。
    private StackPanel panel = new() { Orientation = Orientation.Vertical, Spacing = 6 };
    private string? fence;
    private readonly List<string> fenceBody = [];
    private readonly List<string> paragraph = [];
    private readonly List<string> table = [];
    private List<string>? math;
    private int _rebuildGeneration;
    private CancellationTokenSource? _parseCts;

    /// <summary>正文图片解码的代际：整篇重建会丢弃旧图片控件，旧一代解码随即取消。</summary>
    private CancellationTokenSource _imageCts = new();
    private string _builtText = "";
    private bool _parseComplete;

    // 流式尾部复用：上一拍解析出的「末尾未封口段落」控件与其起始行。新文本以旧文本为前缀
    // 且旧文本没有以空行收尾时，只重解析这一段，控件实例不重建（PF4：减少每次落盘的控件/布局分配）。
    private SelectableTextBlock? _tailParagraph;
    private int _tailParagraphStartLine = -1;
    private int _paragraphStartLine = -1;
    private SelectableTextBlock? _reuseParagraph;
    private SelectableTextBlock? _lastFlushedParagraph;
    private int _lastFlushedParagraphStartLine = -1;
    private int _segmentStartLine;

    /// <summary>整篇重解析次数（G3）——增量追加不增加这个数。</summary>
    public int FullParses { get; private set; }

    /// <summary>流式追加只解析新增块的次数（G3）。</summary>
    public int AppendedParses { get; private set; }

    static MarkdownBlock()
    {
        TextProperty.Changed.AddClassHandler<MarkdownBlock>((c, _) => c.Rebuild());
        // 基准目录只影响图片解析；Text 与 BasePath 常成对赋值，正文里没有图片时跳过整篇重解析。
        BasePathProperty.Changed.AddClassHandler<MarkdownBlock>((c, _) =>
        {
            if (c.HasBlockImage()) c.Rebuild();
        });
    }

    public MarkdownBlock()
    {
        // 文件引用的命中只能落在整块上：Run 没有自己的指针事件，
        // 所以按点击位置做文本命中测试，再回查该 Run 是不是文件引用。
        AddHandler(PointerPressedEvent, OnFileRefPressed, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public event EventHandler<FileRefEventArgs>? FileRefInvoked
    {
        add => AddHandler(FileRefInvokedEvent, value);
        remove => RemoveHandler(FileRefInvokedEvent, value);
    }

    private void OnFileRefPressed(object? sender, PointerPressedEventArgs e)
    {
        if (TranscriptSelection.PointerSelecting) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is not TextBlock { Inlines: { } inlines, TextLayout: { } layout } tb) return;
        var point = e.GetPosition(tb) - new Point(tb.Padding.Left, tb.Padding.Top);
        var hit = layout.HitTestPoint(point);
        if (!hit.IsInside) return;
        if (FindInlineAt(inlines, hit.TextPosition) is not { } target) return;

        if (target.Link is { Length: > 0 } link)
        {
            e.Handled = true;
            OpenLinkTarget(link);
            return;
        }

        if (target.Reference is { Length: > 0 } reference)
        {
            RaiseEvent(new FileRefEventArgs(FileRefInvokedEvent) { Reference = reference });
            e.Handled = true;
        }
    }

    private readonly record struct InlineTarget(string? Reference, string? Link);

    /// <summary>按字符位置顺序回查行内元素；行内公式/图片占一个位置，与 TextLayout 的文本位置对齐。</summary>
    private static InlineTarget? FindInlineAt(InlineCollection inlines, int position)
    {
        var offset = 0;
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Run run:
                    var length = run.Text?.Length ?? 0;
                    if (position >= offset && position < offset + length)
                    {
                        if (FileRefs.TryGetValue(run, out var reference))
                            return new InlineTarget(reference, null);
                        if (LinkTargets.TryGetValue(run, out var link))
                            return new InlineTarget(null, link);
                        return null;
                    }

                    offset += length;
                    break;
                case InlineUIContainer:
                    offset += 1;
                    break;
            }
        }

        return null;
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
        _rebuildGeneration++;
        var generation = _rebuildGeneration;
        _parseCts?.Cancel();
        _parseCts?.Dispose();
        _parseCts = new CancellationTokenSource();
        var parseToken = _parseCts.Token;
        var text = AnsiText.Strip(Text).Replace("\r\n", "\n").Replace('\r', '\n');

        // PF4：流式尾部（未封口段落）增量更新。旧文本是新文本的前缀、旧文本没有以空行收尾时，
        // 从上一拍尾部段落的起始行重解析，并复用同一个 TextBlock——每次落盘不再新建控件树。
        if (_parseComplete && _tailParagraph is not null && _tailParagraphStartLine >= 0 &&
            text.Length > _builtText.Length &&
            text.StartsWith(_builtText, StringComparison.Ordinal) &&
            !_builtText.EndsWith("\n\n", StringComparison.Ordinal) &&
            Content is StackPanel current && ReferenceEquals(current, panel) &&
            panel.Children.Count > 0 && ReferenceEquals(panel.Children[^1], _tailParagraph))
        {
            var startChar = LineStartOffset(_builtText, _tailParagraphStartLine);
            if (startChar >= 0)
            {
                panel.Children.RemoveAt(panel.Children.Count - 1);
                _reuseParagraph = _tailParagraph;
                _parseComplete = false;
                _builtText = text;
                AppendedParses++;
                ResetBuffers();
                _segmentStartLine = _tailParagraphStartLine;
                var restLines = text[startChar..].Split('\n');
                ProcessLines(restLines, 0, restLines.Length);
                Finish();
                return;
            }
        }

        // G3：流式正文只会在块封口后追加（旧文本是新文本的前缀、且旧文本以空行收尾）。
        // 这时复用已建好的面板，只解析新增的行；否则整篇重解析。
        if (_parseComplete && _builtText.Length > 0 &&
            text.Length > _builtText.Length &&
            text.StartsWith(_builtText, StringComparison.Ordinal) &&
            _builtText.EndsWith("\n\n", StringComparison.Ordinal) &&
            Content is StackPanel existing && ReferenceEquals(existing, panel))
        {
            _parseComplete = false;
            var previousLength = _builtText.Length;
            _builtText = text;
            AppendedParses++;
            ResetBuffers();
            _segmentStartLine = 0;
            var added = text[previousLength..];
            var addedLines = added.Split('\n');
            if (addedLines.Length <= ProgressiveLineLimit)
            {
                ProcessLines(addedLines, 0, addedLines.Length);
                Finish();
            }
            else
            {
                BuildProgressive(addedLines, generation, parseToken);
            }
            return;
        }

        FullParses++;
        _parseComplete = false;
        _segmentStartLine = 0;
        _tailParagraph = null;
        _tailParagraphStartLine = -1;
        _reuseParagraph = null;
        // 整篇重建会丢弃旧面板里的图片控件：取消上一代解码，把并发额度让给新出现的图。
        _imageCts.Cancel();
        _imageCts.Dispose();
        _imageCts = new CancellationTokenSource();
        panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6 };
        var lines = text.Split('\n');
        ResetBuffers();

        if (lines.Length <= FullParseLineLimit)
        {
            ProcessLines(lines, 0, lines.Length);
            Finish();
            Content = panel;
            return;
        }

        // 大文档：先挂空面板，再按块填充，让首帧与滚动先跑起来。
        Content = panel;
        BuildProgressive(lines, generation, parseToken);
    }

    private void ResetBuffers()
    {
        fence = null;
        fenceBody.Clear();
        paragraph.Clear();
        table.Clear();
        math = null;
    }

    private void FlushParagraph()
    {
            if (paragraph.Count == 0) return;
            // 整段只有一张图片时按块级图片渲染（`![alt](path)`）。
            if (paragraph.Count == 1 && TryParseImage(paragraph[0].Trim(), out var alt, out var src))
            {
                _reuseParagraph = null;
                panel.Children.Add(BuildImage(alt, src));
                paragraph.Clear();
                return;
            }
            var joined = string.Join("\n", paragraph);
            // 裸 JSON 段落（整段就是一份对象 / 数组）按卡渲染；其余段落保持原排版。
            if (JsonCard.CanRender(joined))
            {
                _reuseParagraph = null;
                panel.Children.Add(new JsonCard { Text = joined });
                _lastFlushedParagraph = null;
                paragraph.Clear();
                return;
            }
            var reuse = _reuseParagraph;
            _reuseParagraph = null;
            var tb = reuse ?? new SelectableTextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Classes = { "mdText" },
                Focusable = false,
            };
            if (reuse is not null) tb.Inlines!.Clear();
            AppendInlines(tb.Inlines!, joined);
            MarkInteractive(tb);
            panel.Children.Add(tb);
            _lastFlushedParagraph = tb;
            _lastFlushedParagraphStartLine = _paragraphStartLine;
            paragraph.Clear();
        }

    private void FlushTable()
        {
            if (table.Count == 0) return;
            panel.Children.Add(BuildTable(table));
            table.Clear();
        }

    private void ProcessLines(IReadOnlyList<string> lines, int start, int end)
    {
        for (var lineIndex = start; lineIndex < end; lineIndex++)
        {
            var raw = lines[lineIndex];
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
                    var tail = MarkdownSyntax.ClosingLineTail(line);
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
                else if (MarkdownSyntax.FindMathFenceClose(lines, lineIndex + 1, end) >= 0 || end < lines.Count)
                {
                    // 有封口行（或这一片只是分块边界，封口行落在下一片）：进入公式态，由下一轮收尾。
                    math = [];
                    if (rest.Trim().Length > 0) math.Add(rest);
                }
                else
                {
                    // 未闭合的 `$$`：整段不渲染成公式，按普通正文逐行处理。
                    // dsh 0.2.3-alpha.4 修的就是这一类「未闭合 `$$` 让后续正文显示异常」；
                    // 此前这里会进入公式态并把后面全部正文吞进 MathView。
                    if (paragraph.Count == 0) _paragraphStartLine = lineIndex;
                    paragraph.Add(line);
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
                var tb = new SelectableTextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { level switch { 1 => "mdH1", 2 => "mdH2", 3 => "mdH3", 4 => "mdH4", 5 => "mdH5", _ => "mdH6" } },
                    Focusable = false,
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
                var tb = new SelectableTextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "mdQuoteText" },
                    Focusable = false,
                };
                AppendInlines(tb.Inlines!, quote);
                MarkInteractive(tb);
                panel.Children.Add(new Border { Classes = { "mdQuote" }, Child = tb });
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                FlushParagraph();
                panel.Children.Add(new Border { Classes = { "mdRule" }, Height = 1 });
                continue;
            }

            if (paragraph.Count == 0) _paragraphStartLine = lineIndex;
            paragraph.Add(line);
        }
    }

    /// <summary>行号 → 字符偏移（0 基）；行号越界返回 -1。</summary>
    private static int LineStartOffset(string text, int line)
    {
        if (line <= 0) return 0;
        var offset = 0;
        for (var i = 0; i < line; i++)
        {
            var nl = text.IndexOf('\n', offset);
            if (nl < 0) return -1;
            offset = nl + 1;
        }
        return offset;
    }

    /// <summary>收尾：把最后一段围栏 / 公式 / 段落 / 表格落到面板（分块时只在最后一块后调用）。</summary>
    private void Finish()
    {
        if (fence is not null) panel.Children.Add(BuildFence(fence, fenceBody));
        // 走到收尾仍未封口的 `$$`：正文原样落成段落，不再当成公式（否则后续正文整段错排）。
        if (math is not null)
        {
            if (paragraph.Count == 0) _paragraphStartLine = System.Math.Max(0, _segmentStartLine);
            paragraph.Add("$$");
            foreach (var line in math) paragraph.Add(line);
            math = null;
        }
        FlushParagraph();
        FlushTable();
        _reuseParagraph = null;
        _parseComplete = true;
        _builtText = (Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        // 末尾未封口段落（面板最后一项就是它）记下绝对起始行，供下一拍前缀追加时原位重解析。
        _tailParagraph = panel.Children.Count > 0 &&
                        ReferenceEquals(panel.Children[^1], _lastFlushedParagraph)
            ? _lastFlushedParagraph
            : null;
        _tailParagraphStartLine = _tailParagraph is null
            ? -1
            : _segmentStartLine + _lastFlushedParagraphStartLine;
    }

    /// <summary>
    /// G1 / G2：长文档解析进 UI 工作调度器的 background 档，每片最多 8 ms，片间让给输入与渲染；
    /// 文本重建时取消上一代（<see cref="_parseCts"/>），过期分块不再占用时间片。
    /// </summary>
    private void BuildProgressive(IReadOnlyList<string> lines, int generation, CancellationToken ct)
    {
        var index = 0;
        UiWorkScheduler.Ui.Post(UiWorkTier.Background, () =>
        {
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return true;
            // 按时间而不是固定块数推进：遇到超大围栏 / 表格时提前让出，不把一帧按在一段文本上。
            var started = Stopwatch.GetTimestamp();
            do
            {
                var end = Math.Min(lines.Count, index + ProgressiveSubChunkLines);
                ProcessLines(lines, index, end);
                index = end;
            }
            while (index < lines.Count &&
                   Stopwatch.GetElapsedTime(started).TotalMilliseconds < ProgressiveSliceMs);
            if (index < lines.Count) return false;
            Finish();
            return true;
        }, ct, null, "MarkdownBlock.progressive");
    }

    /// <summary>围栏分发：mermaid 画图、math/latex/tex 公式、JSON 卡，其余按代码块渲染。</summary>
    private Control BuildFence(string language, List<string> body)
    {
        var lang = language.Trim().ToLowerInvariant();
        if (lang is "mermaid") return BuildMermaid(body);
        if (lang is "math" or "latex" or "tex") return BuildMathBlock(string.Join("\n", body));
        // ```json 或语言留空的围栏，只要整段能解析就按 JSON 卡渲染（对齐 ChatACP 的围栏段）。
        var fenced = string.Join("\n", body);
        if (lang is "json" or "" && JsonCard.CanRender(fenced)) return new JsonCard { Text = fenced };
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
            Content = BuildCodeBody(code, language),
        });
        return new Border { Classes = { "mdCode" }, Child = stack };
    }

    /// <summary>
    /// 代码围栏正文：短围栏沿用轻量 TextBlock（少两层控件，逐行着色的成本本来就在微秒级）；
    /// 长围栏交给 <see cref="CodeText"/>，由它分片着色、超上限退回纯文本。
    /// </summary>
    private static Control BuildCodeBody(string code, string language)
    {
        var lang = TokenLang(language);
        if (code.Length < CodeText.DeferredRebuildChars)
        {
            var block = new SelectableTextBlock
            {
                FontFamily = Mono,
                TextWrapping = TextWrapping.NoWrap,
                Classes = { "mdCodeText" },
                Focusable = false,
            };
            if (lang is null) block.Text = code;
            else AppendTokens(block.Inlines!, code, lang);
            return block;
        }

        return new CodeText
        {
            Text = code,
            Language = lang,
            Wrap = false,
            TextClass = "mdCodeText",
        };
    }

    /// <summary>按语言分词着色（短围栏的同步路径）。</summary>
    private static void AppendTokens(InlineCollection target, string code, string language)
    {
        var lines = code.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) target.Add(new Run("\n"));
            foreach (var token in ViewModels.FileViewerViewModel.Scan(lines[i], language))
            {
                var run = new Run(token.Text);
                var tokenClass = token.Kind switch
                {
                    ViewModels.TokenKind.Keyword => "tokKeyword",
                    ViewModels.TokenKind.String => "tokString",
                    ViewModels.TokenKind.Comment => "tokComment",
                    ViewModels.TokenKind.Number => "tokNumber",
                    ViewModels.TokenKind.Symbol => "tokSymbol",
                    _ => null,
                };
                if (tokenClass is not null) run.Classes.Add(tokenClass);
                target.Add(run);
            }
        }
    }

    /// <summary>围栏语言标签 → 查看器高亮器的语言键；不支持的语言返回 null（单色）。</summary>
    private static string? TokenLang(string language) => language.Trim().ToLowerInvariant() switch
    {
        "cs" or "csharp" or "c#" or "dotnet" => "cs",
        "ts" or "tsx" or "typescript" or "js" or "jsx" or "mjs" or "javascript" => "ts",
        "json" or "jsonc" => "json",
        "py" or "python" => "py",
        "sh" or "bash" or "zsh" or "shell" or "console" or "ps1" or "powershell" or "pwsh" => "sh",
        "xml" or "html" or "htm" or "axaml" or "xaml" or "csproj" or "svg" => "xml",
        _ => null,
    };

    /// <summary>
    /// 链接目标分派：<c>http(s)</c> / <c>mailto</c> 交给系统浏览器；文件路径（含行号）抛
    /// <see cref="FileRefInvokedEvent"/>，由窗口按工作区解析。点击命中已由 <see cref="FindInlineAt"/>
    /// 精确到单个 Run，同一段落里的多个链接互不抢占。
    /// </summary>
    private void OpenLinkTarget(string target)
    {
        var value = target.Trim();
        if (value.Length == 0) return;

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ||
             uri.Scheme == Uri.UriSchemeMailto))
        {
            OpenExternal(uri);
            return;
        }

        if (uri is { IsFile: true })
        {
            RaiseEvent(new FileRefEventArgs(FileRefInvokedEvent) { Reference = uri.LocalPath });
            return;
        }

        // 文件引用（可带 #L10 / :42）或明显的相对路径：交给宿主解析并做工作区回退。
        if (FileRefParser.LooksLikeFileRef(value) || value.Contains('/') || value.Contains('\\'))
        {
            RaiseEvent(new FileRefEventArgs(FileRefInvokedEvent) { Reference = value });
            return;
        }

        OpenExternal(value);
    }

    private void OpenExternal(string value)
    {
        try
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ||
                 uri.Scheme == Uri.UriSchemeMailto))
            {
                OpenExternal(uri);
            }
        }
        catch
        {
            // 外部链接失败不影响正文。
        }
    }

    private async void OpenExternal(Uri uri)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(uri);
        }
        catch
        {
            // 启动器不可用时静默。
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
        MarkInteractive(tb);
        Grid.SetColumn(mark, 0);
        Grid.SetColumn(tb, 1);
        grid.Children.Add(mark);
        grid.Children.Add(tb);
        return grid;
    }

    /// <summary>达到这个列数的表格改用「固定列宽 + 表内横向滚动」。</summary>
    private const int WideTableColumns = 5;

    /// <summary>宽表每列的最小宽度（像素）：再窄中文单元格只剩逐字折行。</summary>
    private const double WideTableCellMinWidth = 168;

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

        // 宽表（5 列以上）先按固定最小列宽排版，再套一层横向滚动：等分星列在窄窗口里会把每列
        // 压到 56px 以下，单元格只能逐字符折行，右侧还会被 ClipToBounds 裁掉。
        // dsh 0.3.0-rc.1 的口径是「优先在正文内换行，仍放不下时表格内横向滚动」，这里是后半段。
        var scrollable = columns >= WideTableColumns;

        var grid = new Grid();
        for (var c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(scrollable
                ? new ColumnDefinition(WideTableCellMinWidth, GridUnitType.Pixel)
                : new ColumnDefinition(1, GridUnitType.Star));
        }

        var row = 0;
        void AddRow(IReadOnlyList<string> cells, bool isHeader)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < columns; c++)
            {
                var value = c < cells.Count ? cells[c] : "";
                var tb = new SelectableTextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Focusable = false,
                };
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
        if (scrollable)
        {
            var scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = grid,
            };
            return new Border { Classes = { "mdTable" }, Child = scroll };
        }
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
        var why = "";
        if (path is not null && Coax.Desktop.Services.AgentContentPolicy.AllowImagePath(path, BasePath, out why))
        {
            // 占位尺寸按源图宽高比算（AspectImage）：解码在后台线程，固定 200 px 的盒子
            // 会让宽图换入时把下面整段正文顶下去，滚动位置跟着跳。
            var (pixelWidth, pixelHeight) = ProbePixelSize(path);
            var image = new AspectImage(pixelWidth, pixelHeight)
            {
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left,
                Classes = { "mdImage" },
            };
            // R2：点开大图（OverlayLayer 全窗浮层，点背景或 Esc 关闭）。
            image.Cursor = new Cursor(StandardCursorType.Hand);
            image.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                if (image.Source is { } loaded) ShowLightbox(loaded, image.SourcePath);
            };
            // 包一层 Panel 只为解码失败时能换回 alt 文案：只留空 Image 会塌成 0 高，
            // 这段内容等于凭空消失。单个子元素时 Panel 的测量结果就等于图片本身。
            var frame = new Panel { HorizontalAlignment = HorizontalAlignment.Left };
            frame.Children.Add(image);
            image.Remember(frame, alt, path, _imageCts.Token);
            image.BeginLoad(_imageCts.Token);
            return frame;
        }
        if (path is not null && File.Exists(path))
        {
            Coax.Desktop.Services.StartTrace.Mark($"image.reject '{why}'");
        }
        return new TextBlock { Text = alt, TextWrapping = TextWrapping.Wrap, Classes = { "mdImageAlt" } };
    }

    /// <summary>
    /// 从文件头读像素尺寸（PNG / JPEG / GIF / BMP）。只读固定上限的头部，代价与文件大小无关；
    /// 读不出（WebP 等需要解容器的格式）返回 0，由 <see cref="AspectImage"/> 用默认比例占位。
    /// </summary>
    private static (int Width, int Height) ProbePixelSize(string path)
    {
        try
        {
            var head = new byte[32 * 1024];
            using var stream = File.OpenRead(path);
            var read = 0;
            while (read < head.Length)
            {
                var n = stream.Read(head, read, head.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return Coax.Desktop.Services.AgentContentPolicy.TryReadPixelSize(
                new ReadOnlySpan<byte>(head, 0, read), out var w, out var h)
                ? (w, h) : (0, 0);
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// 按源图宽高比撑高的图片：宽度交给布局（正文列宽），高度 = 宽度 × 高/宽，上下限 96 / 420 px。
    /// 占位阶段用文件头读到的像素尺寸，解码完成换成位图的真实尺寸，两次算出的盒子一致，
    /// 所以位图换入不会顶动下面的内容；窄图仍按自身宽度排，不会被拉满整列。
    /// </summary>
    private sealed class AspectImage(int pixelWidth, int pixelHeight) : Image
    {
        private const double MinBoxHeight = 96;
        private const double MaxBoxHeight = 420;

        private double _pixelWidth = pixelWidth;
        private double _pixelHeight = pixelHeight;

        /// <summary>解码完成后用位图尺寸校正比例。</summary>
        public void SetPixelSize(int width, int height)
        {
            if (width <= 0 || height <= 0) return;
            _pixelWidth = width;
            _pixelHeight = height;
            InvalidateMeasure();
        }

        private Panel? _frame;
        private string _alt = "";
        private string? _path;
        private bool _loading;
        private int _loadGen;
        private CancellationTokenSource? _loadCts;
        private CancellationToken _outerToken;
        private Coax.Desktop.Services.ImageDecoder.ImageLease? _lease;

        /// <summary>记住解码来源：离视口清 <c>Source</c> 后，重新进入视口可以从缓存重取。</summary>
        public void Remember(Panel frame, string alt, string path, CancellationToken outer)
        {
            _frame = frame;
            _alt = alt;
            _path = path;
            _outerToken = outer;
        }

        /// <summary>记住的源路径；灯箱按图持有缓存位图时用。</summary>
        public string? SourcePath => _path;

        /// <summary>开始 / 重启本控件的解码。离视口时取消，重新入视口再起一代。</summary>
        public void BeginLoad(CancellationToken outer)
        {
            _outerToken = outer;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            _loading = true;
            var gen = ++_loadGen;
            _ = ReloadAsync(gen, _loadCts.Token);
        }

        /// <summary>换入位图与租约；旧租约先归还。</summary>
        public void Attach(Avalonia.Media.Imaging.Bitmap bitmap,
            Coax.Desktop.Services.ImageDecoder.ImageLease? lease)
        {
            _lease?.Dispose();
            _lease = lease;
            SetPixelSize(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
            Source = bitmap;
        }

        private void ReleaseLease()
        {
            _lease?.Dispose();
            _lease = null;
        }

        /// <summary>离视口取消本代解码并归还租约；缓存与灯箱各自持有引用。</summary>
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _loadGen++;
            _loadCts?.Cancel();
            ReleaseLease();
            Source = null;
            _loading = false;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (_path is null || _frame is null || Source is not null || _loading) return;
            BeginLoad(_outerToken);
        }

        private async Task ReloadAsync(int gen, CancellationToken ct)
        {
            try
            {
                if (_frame is null || _path is null) return;
                await LoadBlockImageAsync(_frame, this, _alt, _path, ct).ConfigureAwait(true);
            }
            finally
            {
                if (gen == _loadGen) _loading = false;
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var natural = _pixelWidth > 0 ? _pixelWidth : Coax.Desktop.Services.AgentContentPolicy.DecodeWidth;
            var aspect = _pixelWidth > 0 && _pixelHeight > 0 ? _pixelHeight / _pixelWidth : 0.6;
            var width = double.IsInfinity(availableSize.Width) ? natural : Math.Min(availableSize.Width, natural);
            width = Math.Max(width, 1);
            var height = Math.Max(width * aspect, MinBoxHeight);
            if (height > MaxBoxHeight)
            {
                height = MaxBoxHeight;
                width = Math.Min(width, MaxBoxHeight / aspect);
            }
            return new Size(width, height);
        }
    }

    /// <summary>
    /// 占位 → 异步解码：解码成功才换入位图；失败时换成 alt 文案。
    /// 走共享缓存：同一张图在正文重渲染、会话切回、文件查看器里只解一次（返回位图只读，不 Dispose）。
    /// </summary>
    private static async Task LoadBlockImageAsync(
        Panel frame, AspectImage image, string alt, string path, CancellationToken ct)
    {
        var (bitmap, lease) = await Coax.Desktop.Services.ImageDecoder
            .AcquireSharedToWidthAsync(path, Coax.Desktop.Services.AgentContentPolicy.DecodeWidth, ct)
            .ConfigureAwait(true);
        if (ct.IsCancellationRequested)
        {
            lease?.Dispose();
            return;
        }
        if (bitmap is null)
        {
            if (image.Parent is null) return;
            frame.Children.Clear();
            frame.Children.Add(new TextBlock { Text = alt, TextWrapping = TextWrapping.Wrap, Classes = { "mdImageAlt" } });
            return;
        }
        if (image.Parent is null || TopLevel.GetTopLevel(image) is null)
        {
            // 解码完成时控件已经离屏：归还租约，计一次离屏解码（缓存仍持有引用）。
            lease?.Dispose();
            Coax.Desktop.Services.ImageDecoder.NoteOffscreenDecode();
            return;
        }
        image.Attach(bitmap, lease);
    }

    /// <summary>正文里是否有块级图片（BasePath 变化只有这时才需要重解析）。</summary>
    private bool HasBlockImage() => Text is { } text && text.Contains("![", StringComparison.Ordinal);

    /// <summary>灯箱：交给共享的 ImageLightbox（Markdown 图片与附件缩略图同一条路径）。</summary>
    private void ShowLightbox(IImage source, string? path) =>
        ImageLightbox.Show(TopLevel.GetTopLevel(this), source, path);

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
            AddTextWithFileRefs(target, buffer.ToString());
            buffer.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            // 行内公式：嵌入真实 MathView。Unicode 上下标靠字体字形，缺字会渲染成点。
            if (text[i] == '$')
            {
                var mathEnd = MarkdownSyntax.FindInlineMathEnd(text, i);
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
                    var code = text[(i + 1)..end];
                    var run = new Run(code) { FontFamily = Mono, Classes = { "mdInlineCode" } };
                    if (FileRefParser.LooksLikeFileRef(code))
                    {
                        run.Classes.Add("mdFileRef");
                        FileRefs.AddOrUpdate(run, code);
                    }

                    target.Add(run);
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
                        var run = new Run(text[(i + 1)..close])
                        {
                            Classes = { "mdLink" },
                            TextDecorations = TextDecorations.Underline,
                        };
                        // 目标挂在这一段 Run 上：同一段落里的多个链接各点各的。
                        var linkTarget = text[(close + 2)..paren].Trim();
                        if (linkTarget.Length > 0) LinkTargets.AddOrUpdate(run, linkTarget);
                        target.Add(run);
                        i = paren;
                        continue;
                    }
                }
            }

            buffer.Append(text[i]);
        }

        Flush();
    }

    /// <summary>纯文本段按 <see cref="FileRefParser.Scan"/> 切开：命中段挂 <c>mdFileRef</c> 并记住原文。</summary>
    private static void AddTextWithFileRefs(InlineCollection target, string text)
    {
        var spans = FileRefParser.Scan(text);
        if (spans.Count == 0)
        {
            target.Add(new Run(text));
            return;
        }

        var cursor = 0;
        foreach (var span in spans)
        {
            if (span.Start > cursor) target.Add(new Run(text[cursor..span.Start]));
            var value = text.Substring(span.Start, span.Length);
            var run = new Run(value) { Classes = { "mdFileRef" } };
            FileRefs.AddOrUpdate(run, value);
            target.Add(run);
            cursor = span.Start + span.Length;
        }
        if (cursor < text.Length) target.Add(new Run(text[cursor..]));
    }

    /// <summary>块里有可点目标时给整块手型光标；命中仍按字符回查，不接管整块点击。</summary>
    private static void MarkInteractive(TextBlock tb)
    {
        if (tb.Inlines is not { } inlines) return;
        foreach (var inline in inlines)
        {
            if (inline is not Run run) continue;
            if (FileRefs.TryGetValue(run, out _) || LinkTargets.TryGetValue(run, out _))
            {
                tb.Cursor = new Cursor(StandardCursorType.Hand);
                return;
            }
        }
    }

}

/// <summary>正文里点中文件引用时抛出：<see cref="Reference"/> 是 `path:line[-line]` 原文。</summary>
public sealed class FileRefEventArgs : RoutedEventArgs
{
    public FileRefEventArgs(RoutedEvent routedEvent) : base(routedEvent)
    {
    }

    public string Reference { get; init; } = "";
}
