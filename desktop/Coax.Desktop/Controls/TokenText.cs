using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls;

/// <summary>
/// Diff 面板的单行正文：按文件语言逐 token 着色，复用文件查看器的分词器
/// （<see cref="FileViewerViewModel.Scan"/>），避免为每个语言另写一套关键词表。
/// 直接继承 <see cref="TextBlock"/>：行模板是虚拟化的，实测只对落在视口里的
/// 几十行跑分词；每行只多一个控件（不再套一层 ContentControl）。
/// </summary>
public sealed class TokenText : TextBlock
{
    /// <summary>行正文（不含 +/- 前缀）。</summary>
    public static readonly StyledProperty<string?> LineProperty =
        AvaloniaProperty.Register<TokenText, string?>(nameof(Line));

    /// <summary>文件语言键（<see cref="FileViewerViewModel.LanguageOf"/>）；空 = 不着色。</summary>
    public static readonly StyledProperty<string?> LanguageProperty =
        AvaloniaProperty.Register<TokenText, string?>(nameof(Language));

    /// <summary>行底色语义：add / del 由行模板传入，token 色之外的正文沿用该行前景色。</summary>
    public static readonly StyledProperty<string?> ToneProperty =
        AvaloniaProperty.Register<TokenText, string?>(nameof(Tone));

    public static readonly StyledProperty<bool> WrapProperty =
        AvaloniaProperty.Register<TokenText, bool>(nameof(Wrap), true);

    static TokenText()
    {
        LineProperty.Changed.AddClassHandler<TokenText>((c, _) => c.Rebuild());
        LanguageProperty.Changed.AddClassHandler<TokenText>((c, _) => c.Rebuild());
        ToneProperty.Changed.AddClassHandler<TokenText>((c, _) => c.Rebuild());
        WrapProperty.Changed.AddClassHandler<TokenText>((c, _) => c.Rebuild());
    }

    public TokenText()
    {
        Classes.Add("diffLine");
        Focusable = false;
    }

    public string? Line
    {
        get => GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    public string? Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    public string? Tone
    {
        get => GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public bool Wrap
    {
        get => GetValue(WrapProperty);
        set => SetValue(WrapProperty, value);
    }

    private void Rebuild()
    {
        TextWrapping = Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        Classes.Set("add", Tone == "add");
        Classes.Set("del", Tone == "del");
        Inlines!.Clear();

        var text = Line ?? "";
        var language = string.IsNullOrWhiteSpace(Language) ? null : Language!.Trim().ToLowerInvariant();
        if (text.Length == 0) return;
        // 一律走 Inlines：Text / Inlines 混用会让同一行渲染两遍（Text 保留 + 追加 Run）。
        if (language is null)
        {
            Inlines!.Add(new Run(text));
            return;
        }

        // 相邻同类 token 合成一个 Run：空白与标点占多数，逐 token 建 Run 反而更贵。
        string? pending = null;
        var buffer = new System.Text.StringBuilder(text.Length);
        foreach (var token in FileViewerViewModel.Scan(text, language))
        {
            var cls = ClassOf(token.Kind);
            if (cls != pending)
            {
                Flush(buffer, pending);
                pending = cls;
            }
            buffer.Append(token.Text);
        }
        Flush(buffer, pending);
        if (Inlines!.Count == 0) Inlines!.Add(new Run(text));
    }

    private void Flush(System.Text.StringBuilder buffer, string? cls)
    {
        if (buffer.Length == 0) return;
        var run = new Run(buffer.ToString());
        if (cls is not null) run.Classes.Add(cls);
        Inlines!.Add(run);
        buffer.Clear();
    }

    private static string? ClassOf(TokenKind kind) => kind switch
    {
        TokenKind.Keyword => "tokKeyword",
        TokenKind.String => "tokString",
        TokenKind.Comment => "tokComment",
        TokenKind.Number => "tokNumber",
        TokenKind.Symbol => "tokSymbol",
        _ => null,
    };
}
