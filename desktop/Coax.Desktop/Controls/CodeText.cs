using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using ChatACP.WorkerServer.Core.Text;
using Coax.Desktop.Services;

namespace Coax.Desktop.Controls;

/// <summary>
/// 工具详情的正文：等宽 + 按内容着色。与 ChatACP 的 tool 详情一致地保留 ANSI 语义，
/// JSON 走 token 配色，diff 按增删行染色；其余文本保持单色（仅保留排版）。
/// <para>
/// 大正文的节流分三层：超过 <see cref="DeferredRebuildChars"/> 才排队重建（旧的一代直接取消）；
/// token 着色超过 <see cref="ChunkedHighlightChars"/> 时按 <see cref="ChunkBudgetMs"/> 预算跨片构建，
/// 拼装完才换入，单片不再出现几十毫秒的停顿；超过 <see cref="HighlightMaxChars"/> 退回单块纯文本
/// （Run 数随长度线性膨胀，是长文本排版与命中测试的主要成本）。可见文字始终完整保留。
/// </para>
/// </summary>
public sealed class CodeText : ContentControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<CodeText, string?>(nameof(Text));

    /// <summary>显式语言键（markdown 围栏传入）；为空时按内容自动识别 ANSI / JSON / diff。</summary>
    public static readonly StyledProperty<string?> LanguageProperty =
        AvaloniaProperty.Register<CodeText, string?>(nameof(Language));

    /// <summary>是否按可用宽度折行。正文折行；代码块不折行，横向滚动由外层承担。</summary>
    public static readonly StyledProperty<bool> WrapProperty =
        AvaloniaProperty.Register<CodeText, bool>(nameof(Wrap), true);

    /// <summary>给内部 TextBlock 追加的样式类（代码块复用 <c>mdCodeText</c> 的字号与内边距）。</summary>
    public static readonly StyledProperty<string?> TextClassProperty =
        AvaloniaProperty.Register<CodeText, string?>(nameof(TextClass));

    /// <summary>超过这个字符数不再逐 token 着色。Run 数量是长正文排版与复制的直接成本。</summary>
    public const int HighlightMaxChars = 256 * 1024;

    /// <summary>超过这个字符数就把重建推到下一片后台预算，连续快照只落最后一代。</summary>
    public const int DeferredRebuildChars = 8 * 1024;

    /// <summary>超过这个字符数的 token 着色按时间片跨片构建（拼完才换入）。</summary>
    public const int ChunkedHighlightChars = 16 * 1024;

    /// <summary>分片着色单片预算：低于调度器 8 ms 的整片预算，给渲染与输入留出余量。</summary>
    public const double ChunkBudgetMs = 3;

    private static readonly Regex Sgr = new("\u001b\\[([0-9;]*)m", RegexOptions.Compiled);

    /// <summary>最近一次请求构建的原文（判重看它，构建完成与否由 Content 体现）。</summary>
    private string? _builtText;

    private long _buildGeneration;
    private CancellationTokenSource? _pending;
    private bool _attached;

    static CodeText()
    {
        TextProperty.Changed.AddClassHandler<CodeText>((c, _) => c.RequestRebuild());
        LanguageProperty.Changed.AddClassHandler<CodeText>((c, _) => c.RequestRebuild(force: true));
        WrapProperty.Changed.AddClassHandler<CodeText>((c, _) => c.RequestRebuild(force: true));
        TextClassProperty.Changed.AddClassHandler<CodeText>((c, _) => c.RequestRebuild(force: true));
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string? Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    public bool Wrap
    {
        get => GetValue(WrapProperty);
        set => SetValue(WrapProperty, value);
    }

    public string? TextClass
    {
        get => GetValue(TextClassProperty);
        set => SetValue(TextClassProperty, value);
    }

    /// <summary>被合并掉的重复重建次数（探针用）：高说明快照频率超过了一帧一次的刷新节奏。</summary>
    public long CoalescedBuilds { get; private set; }

    /// <summary>走分片着色的次数（探针用）。</summary>
    public long ChunkedBuilds { get; private set; }

    /// <summary>因正文过长而跳过着色的次数（探针用）。</summary>
    public long HighlightSkipped { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        RequestRebuild(force: Content is null);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        CancelPending();
    }

    /// <summary>取消并释放排队中的着色任务（C-13：取消后一并 Dispose，避免 CTS 泄漏）。</summary>
    private void CancelPending()
    {
        var pending = _pending;
        _pending = null;
        if (pending is null) return;
        pending.Cancel();
        pending.Dispose();
    }

    /// <summary>立即整块重建（探针 / 截图前强制落位用）。</summary>
    public void Rebuild()
    {
        CancelPending();
        _buildGeneration++;
        var text = Text;
        _builtText = text;
        Commit(AnsiText.StripNonSgr(text));
    }

    /// <summary>重建入口：小正文同步建；大正文排队；超大 token 正文按时间片跨片拼装。</summary>
    private void RequestRebuild(bool force = false)
    {
        var text = Text;
        if (!force && (ReferenceEquals(text, _builtText) || string.Equals(text, _builtText, StringComparison.Ordinal)))
        {
            return;
        }
        if (text is null)
        {
            Rebuild();
            return;
        }

        var body = AnsiText.StripNonSgr(text);
        if (body.Length < DeferredRebuildChars)
        {
            Rebuild();
            return;
        }

        CancelPending();
        var cts = new CancellationTokenSource();
        _pending = cts;
        var generation = ++_buildGeneration;
        _builtText = text;
        CoalescedBuilds++;
        var tokenLanguage = TokenLanguage(body);

        if (tokenLanguage is null || body.Length <= ChunkedHighlightChars || body.Length > HighlightMaxChars)
        {
            UiWorkScheduler.Ui.Post(UiWorkTier.Background, () =>
            {
                if (!CanRun(generation, cts)) return true;
                Commit(body);
                return true;
            }, cts.Token, ReportError, "CodeText.tokens");
            return;
        }

        // 大 token 正文：建一个未挂载的 TextBlock，按 ChunkBudgetMs 一片往里追加 Run，拼完再换入。
        // 期间界面保留上一份内容；新快照到达时整代取消，不会出现半份着色。
        ChunkedBuilds++;
        var block = NewBlock();
        var cursor = new TokenCursor(SplitLines(body), tokenLanguage, block.Inlines!);
        UiWorkScheduler.Ui.Post(UiWorkTier.Background, () =>
        {
            if (!CanRun(generation, cts)) return true;
            if (!cursor.Advance(ChunkBudgetMs)) return false;
            Content = block;
            return true;
        }, cts.Token, ReportError, "CodeText.tokens");
    }

    private bool CanRun(long generation, CancellationTokenSource cts) =>
        _attached && generation == _buildGeneration && !cts.IsCancellationRequested;

    private static void ReportError(Exception ex) =>
        StartTrace.Mark($"codetext.rebuild.error {ex.GetType().Name}");

    /// <summary>整块构建（同步路径与后台整块路径共用）。</summary>
    private void Commit(string body)
    {
        var block = NewBlock();
        if (body.Length == 0)
        {
            Content = block;
            return;
        }

        var language = NormalizedLanguage;
        if (body.Length > HighlightMaxChars)
        {
            // 逐 token 的 Run 数会随长度线性膨胀，排版与命中测试都会拖慢滚动；纯文本保留全部可见内容。
            HighlightSkipped++;
            block.Text = body;
        }
        else if (language is not null) AppendTokens(block.Inlines!, body, language);
        else if (body.Contains('\u001b')) AppendAnsi(block.Inlines!, body);
        else if (IsJson(body)) AppendTokens(block.Inlines!, body, "json");
        else if (LooksLikeDiff(body)) AppendDiff(block.Inlines!, body);
        else block.Text = body;

        Content = block;
    }

    private TextBlock NewBlock()
    {
        var block = new SelectableTextBlock
        {
            TextWrapping = Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Classes = { "mono" },
            Focusable = false,
        };
        if (!string.IsNullOrEmpty(TextClass)) block.Classes.Add(TextClass!);
        return block;
    }

    private string? NormalizedLanguage =>
        string.IsNullOrWhiteSpace(Language) ? null : Language!.Trim().ToLowerInvariant();

    /// <summary>能不能走 token 着色：显式语言优先，其次自动识别 JSON；ANSI / diff 有各自的路径。</summary>
    private string? TokenLanguage(string body)
    {
        if (NormalizedLanguage is { } language) return language;
        if (body.Contains('\u001b')) return null;
        return IsJson(body) ? "json" : null;
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string? TokenClass(ViewModels.TokenKind kind) => kind switch
    {
        ViewModels.TokenKind.Keyword => "tokKeyword",
        ViewModels.TokenKind.String => "tokString",
        ViewModels.TokenKind.Comment => "tokComment",
        ViewModels.TokenKind.Number => "tokNumber",
        ViewModels.TokenKind.Symbol => "tokSymbol",
        _ => null,
    };

    /// <summary>
    /// 按语言分词，相邻同类 token 合并进一个 Run（JSON 的标点、空白占多数，逐 token 建 Run 是纯浪费）。
    /// 分片构建时游标跨片保留 buffer 与当前类，换片不会切碎同一段文本。
    /// </summary>
    private sealed class TokenCursor(string[] lines, string language, InlineCollection target)
    {
        private readonly StringBuilder _buffer = new(4096);
        private string? _pendingClass;
        private int _index;

        /// <summary>推进一片；返回 true 表示这段正文已全部拼进 <paramref name="target"/>。</summary>
        public bool Advance(double budgetMs)
        {
            var started = Stopwatch.GetTimestamp();
            while (_index < lines.Length)
            {
                if (_index > 0) _buffer.Append('\n');
                foreach (var token in ViewModels.FileViewerViewModel.Scan(lines[_index], language))
                {
                    var tokenClass = TokenClass(token.Kind);
                    if (tokenClass != _pendingClass)
                    {
                        Flush();
                        _pendingClass = tokenClass;
                    }
                    _buffer.Append(token.Text);
                }
                _index++;
                // 每行都查预算：一行也可能是一大段无分隔文本，按行数取整会让单片明显超时。
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= budgetMs) break;
            }

            if (_index < lines.Length) return false;
            Flush();
            return true;
        }

        private void Flush()
        {
            if (_buffer.Length == 0) return;
            var run = new Run(_buffer.ToString());
            if (_pendingClass is not null) run.Classes.Add(_pendingClass);
            target.Add(run);
            _buffer.Clear();
        }
    }

    /// <summary>同步整块着色（小正文、纯文本、diff、ANSI 走这里）。</summary>
    private static void AppendTokens(InlineCollection target, string text, string language)
    {
        var cursor = new TokenCursor(SplitLines(text), language, target);
        cursor.Advance(double.PositiveInfinity);
    }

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

    private enum DiffTone
    {
        Normal,
        Add,
        Del,
        Meta,
    }

    /// <summary>diff 按行分类后合并同色连续行：每个 hunk 内的增/删块各占一个 Run。</summary>
    private void AppendDiff(InlineCollection target, string text)
    {
        var brushes = new Dictionary<DiffTone, IBrush?>
        {
            [DiffTone.Normal] = Brush("CoaxFg"),
            [DiffTone.Add] = Brush("CoaxOk"),
            [DiffTone.Del] = Brush("CoaxErr"),
            [DiffTone.Meta] = Brush("CoaxTokKeyword"),
        };
        var lines = SplitLines(text);
        var buffer = new StringBuilder(Math.Min(text.Length, 64 * 1024));
        var tone = DiffTone.Normal;

        void Flush()
        {
            if (buffer.Length == 0) return;
            target.Add(new Run(buffer.ToString()) { Foreground = brushes[tone] });
            buffer.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var next = line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal) ? DiffTone.Add
                : line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal) ? DiffTone.Del
                : line.StartsWith("@@", StringComparison.Ordinal) ? DiffTone.Meta
                : DiffTone.Normal;
            if (next != tone)
            {
                Flush();
                tone = next;
            }
            if (i > 0) buffer.Append('\n');
            buffer.Append(line);
        }

        Flush();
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
