using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Controls;

/// <summary>
/// 一行代码的高亮文本：把 <see cref="CodeToken"/> 列表铺成 <see cref="Run"/>，而不是每个 token
/// 一个 <see cref="TextBlock"/>。
/// <para>
/// 动机是内存：Avalonia 的类选择器是「动态」的，任何 <c>TextBlock.xxx</c> 样式都会给每个
/// TextBlock 实例建一条 StyleInstance + 类监听（应用级样式 200 余条，单控件约 60–100 KB）。
/// 一行代码常有 10+ 个 token，整块代码视图因此常驻数百个 TextBlock；换成 Run 后一行的外层只有
/// 一个 TextBlock，Run 只命中 5 条 <c>Run.keyword</c> 一类样式。
/// </para>
/// </summary>
public sealed class CodeLineText : TextBlock
{
    public static readonly StyledProperty<IReadOnlyList<CodeToken>?> LineTokensProperty =
        AvaloniaProperty.Register<CodeLineText, IReadOnlyList<CodeToken>?>(nameof(LineTokens));

    public IReadOnlyList<CodeToken>? LineTokens
    {
        get => GetValue(LineTokensProperty);
        set => SetValue(LineTokensProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LineTokensProperty)
            RebuildInlines();
    }

    private void RebuildInlines()
    {
        var inlines = new InlineCollection();
        if (LineTokens is { Count: > 0 } tokens)
        {
            foreach (var token in tokens)
            {
                if (string.IsNullOrEmpty(token.Text)) continue;
                var run = new Run(token.Text);
                if (KindClass(token.Kind) is { } cls) run.Classes.Add(cls);
                inlines.Add(run);
            }
        }

        Inlines = inlines;
    }

    private static string? KindClass(TokenKind kind) => kind switch
    {
        TokenKind.Keyword => "tokKeyword",
        TokenKind.String => "tokString",
        TokenKind.Comment => "tokComment",
        TokenKind.Number => "tokNumber",
        TokenKind.Symbol => "tokSymbol",
        _ => null,
    };
}

