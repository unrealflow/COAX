using System.Text.Encodings.Web;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 工具详情与 Files 查看器里的 JSON（V2.10）：按 YAML 形状展开成缩进树，键 / 字符串 / 数字 / 标点走主题 token 色。
/// 与 ChatACP 的 <c>.json-card</c> 同职责：结果是一段 JSON 时不再铺原始大括号文本。
/// </summary>
public sealed class JsonTree : ContentControl
{
    /// <summary>行预算：超大 JSON（MCP 整表输出）只展开前若干行，避免一次性生成上万 Inline。</summary>
    private const int MaxLines = 4000;

    /// <summary>解析上限：再大就直接回退纯文本（<see cref="Rebuild"/> 失败分支）。</summary>
    private const int MaxChars = 256 * 1024;

    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<JsonTree, string?>(nameof(Text));

    static JsonTree()
    {
        TextProperty.Changed.AddClassHandler<JsonTree>((c, _) => c.Rebuild());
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
        var text = Text ?? "";
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Classes = { "mono", "jsonTree" },
        };
        if (!TryBuildLines(text, out var lines))
        {
            block.Text = text;
            Content = block;
            return;
        }

        var inlines = block.Inlines!;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) inlines.Add(new Run("\n"));
            foreach (var (segment, cls) in lines[i])
            {
                var run = new Run(segment);
                if (cls is { Length: > 0 }) run.Classes.Add(cls);
                inlines.Add(run);
            }
        }

        Content = block;
    }

    internal readonly record struct Segment(string Text, string? Class);

    /// <summary>
    /// 树行（YAML 形状）的公共构造入口：<see cref="JsonTree"/> 自己用，MarkdownView 也直接按行排版，
    /// 不再为 JSON 卡生成文本子控件。
    /// </summary>
    internal static bool TryBuildLines(string text, out List<List<Segment>> lines)
    {
        lines = [];
        if (text.Length > MaxChars) return false;
        // Truncated tool bodies keep their parseable prefix; JsonText strips the inline note.
        if (!JsonText.TryParse(text, out var json, out var truncated)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json, JsonText.DocumentOptions);
            var budget = MaxLines;
            switch (doc.RootElement.ValueKind)
            {
                case JsonValueKind.Object:
                    EmitObject(doc.RootElement, 0, lines, ref budget);
                    break;
                case JsonValueKind.Array:
                    EmitArray(doc.RootElement, 0, lines, ref budget);
                    break;
                default:
                    lines.Add([Scalar(doc.RootElement)]);
                    break;
            }

            if (budget <= 0) lines.Add([new Segment("…", "tokComment")]);
            if (truncated)
                lines.Add([new Segment("(inline truncated: only the parsable prefix is rendered)", "tokComment")]);
            return lines.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void EmitObject(JsonElement element, int indent, List<List<Segment>> lines, ref int budget)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (budget-- <= 0) return;
            EmitPair(property, indent, dash: false, lines, ref budget);
        }
    }

    /// <summary>
    /// 一条 <c>key: value</c>。<paramref name="dash"/> 为真时行首是数组项标记，
    /// 子结构缩进多让两格（与 YAML 里 <c>- key:</c> 后跟四空格子项同形）。
    /// </summary>
    private static void EmitPair(JsonProperty property, int indent, bool dash,
        List<List<Segment>> lines, ref int budget)
    {
        var segments = new List<Segment>
        {
            new(new string(' ', indent), null),
        };
        if (dash) segments.Add(new("- ", "tokSymbol"));
        segments.Add(new(property.Name, "tokKeyword"));
        segments.Add(new(":", "tokSymbol"));

        var value = property.Value;
        var childIndent = dash ? indent + 4 : indent + 2;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when value.EnumerateObject().Any():
                lines.Add(segments);
                foreach (var child in value.EnumerateObject())
                {
                    if (budget-- <= 0) return;
                    EmitPair(child, childIndent, dash: false, lines, ref budget);
                }
                break;
            case JsonValueKind.Object:
                segments.Add(new(" {}", "tokSymbol"));
                lines.Add(segments);
                break;
            case JsonValueKind.Array when value.GetArrayLength() > 0:
                lines.Add(segments);
                EmitArray(value, childIndent, lines, ref budget);
                break;
            case JsonValueKind.Array:
                segments.Add(new(" []", "tokSymbol"));
                lines.Add(segments);
                break;
            default:
                segments.Add(new(" ", null));
                segments.Add(Scalar(value));
                lines.Add(segments);
                break;
        }
    }

    private static void EmitArray(JsonElement array, int indent, List<List<Segment>> lines, ref int budget)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (budget-- <= 0) return;
            if (item.ValueKind == JsonValueKind.Object)
            {
                if (!item.EnumerateObject().Any())
                {
                    lines.Add([new(new string(' ', indent), null), new("- ", "tokSymbol"),
                        new("{}", "tokSymbol")]);
                    continue;
                }

                var first = true;
                foreach (var property in item.EnumerateObject())
                {
                    if (budget-- <= 0) return;
                    EmitPair(property, indent, dash: first, lines, ref budget);
                    first = false;
                }
            }
            else if (item.ValueKind == JsonValueKind.Array)
            {
                if (item.GetArrayLength() == 0)
                {
                    lines.Add([new(new string(' ', indent), null), new("- ", "tokSymbol"),
                        new("[]", "tokSymbol")]);
                    continue;
                }
                lines.Add([new(new string(' ', indent), null), new("- ", "tokSymbol")]);
                EmitArray(item, indent + 2, lines, ref budget);
            }
            else
            {
                lines.Add([new(new string(' ', indent), null), new("- ", "tokSymbol"), Scalar(item)]);
            }
        }
    }

    private static Segment Scalar(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => new(Quote(element.GetString() ?? ""), "tokString"),
        JsonValueKind.Number => new(element.GetRawText(), "tokNumber"),
        JsonValueKind.True => new("true", "tokKeyword"),
        JsonValueKind.False => new("false", "tokKeyword"),
        JsonValueKind.Null => new("null", "tokComment"),
        _ => new(element.GetRawText(), null),
    };

    /// <summary>字符串值：单行且不含 YAML 保留标点时裸写，否则按 JSON 规则加引号转义。</summary>
    private static string Quote(string value) =>
        value.Contains('\n') || value.Contains('\r') || value.Length == 0
            ? "\"" + JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\""
            : value;
}
