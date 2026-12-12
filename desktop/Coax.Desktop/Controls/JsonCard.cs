using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 正文里的 JSON 卡（对标 ChatACP 的 <c>.json-card</c>）：卡头标题 + 形状元信息 + 复制原文，
/// 正文是 YAML 形状树；超预算时补一行截断提示。助手正文的围栏 / 裸 JSON 段共用。
/// </summary>
public sealed class JsonCard : ContentControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<JsonCard, string?>(nameof(Text));

    static JsonCard()
    {
        TextProperty.Changed.AddClassHandler<JsonCard>((c, _) => c.Rebuild());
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

    /// <summary>只有完整文档或可解析的截断前缀才值得成卡；其余交回调用方的原渲染。</summary>
    public static bool CanRender(string? text) =>
        text is not null && JsonText.TryParse(text, out _, out _);

    private void Rebuild()
    {
        if (!JsonText.TryParse(Text ?? "", out var json, out var truncated))
        {
            Content = null;
            return;
        }

        var stack = new StackPanel { Orientation = Orientation.Vertical };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        header.Children.Add(new TextBlock
        {
            Text = "JSON",
            Classes = { "mdJsonTitle" },
            VerticalAlignment = VerticalAlignment.Center,
        });
        var meta = new TextBlock
        {
            Text = JsonText.Describe(json),
            Classes = { "mdJsonMeta" },
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(meta, 1);
        header.Children.Add(meta);

        var copy = new Button
        {
            Content = "复制",
            Classes = { "miniBtn" },
            Margin = new Thickness(8, 0, 0, 0),
        };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(json);
                    copy.Content = "已复制";
                }
            }
            catch
            {
                copy.Content = "复制失败";
            }
        };
        Grid.SetColumn(copy, 2);
        header.Children.Add(copy);

        stack.Children.Add(new Border { Classes = { "mdJsonHead" }, Child = header });
        stack.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 340,
            Content = new JsonTree { Text = json },
        });
        if (truncated)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "已截断：只渲染能解析的前缀，完整内容见「查看全文」",
                Classes = { "mdJsonTail" },
            });
        }

        Content = new Border { Classes = { "mdJsonCard" }, Child = stack };
    }
}
