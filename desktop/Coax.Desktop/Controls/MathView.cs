using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 轻量 TeX 公式渲染（无 JS 宿主）：支持上下标、\frac、\sqrt、常用希腊字母/运算符、
/// \sum/\int 的上下限，以及 \text/\mathrm。布局与绘制都在本控件内完成，
/// 不依赖 MathJax/KaTeX，也不需要 WebView。
/// </summary>
public sealed class MathView : Control
{
    public static readonly StyledProperty<string?> LatexProperty =
        AvaloniaProperty.Register<MathView, string?>(nameof(Latex));

    /// <summary>true = 行间公式（\sum 等大运算符把上下限放到符号上下）。</summary>
    public static readonly StyledProperty<bool> DisplayProperty =
        AvaloniaProperty.Register<MathView, bool>(nameof(Display));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<MathView, double>(nameof(FontSize), 16);

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<MathView, IBrush?>(nameof(Foreground));

    private static readonly FontFamily MathFont =
        FontFamily.Parse("Cambria Math, Segoe UI, sans-serif");

    private MBox? _box;

    static MathView()
    {
        LatexProperty.Changed.AddClassHandler<MathView>((c, _) => c.Relayout());
        DisplayProperty.Changed.AddClassHandler<MathView>((c, _) => c.Relayout());
        FontSizeProperty.Changed.AddClassHandler<MathView>((c, _) => c.Relayout());
    }

    public string? Latex
    {
        get => GetValue(LatexProperty);
        set => SetValue(LatexProperty, value);
    }

    public bool Display
    {
        get => GetValue(DisplayProperty);
        set => SetValue(DisplayProperty, value);
    }

    /// <summary>字号（公式按它缩放；上标 0.7×、分式 0.88×）。</summary>
    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>布局树摘要（取证断言用）：例如 <c>R(F(T(a+b)/T(2)),T(≥),Q(T(ab)))</c>。</summary>
    public string Layout => _box?.Describe() ?? "";

    /// <summary>根盒尺寸 WxH@B（取证断言用）。</summary>
    public string Metrics => _box is null
        ? ""
        : FormattableString.Invariant($"{_box.W:0.#}x{_box.H:0.#}@{_box.B:0.#}");

    private void Relayout()
    {
        var size = Math.Max(8, FontSize);
        _box = MathParser.Parse(Latex ?? "", size, Display);
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _box ??= MathParser.Parse(Latex ?? "", Math.Max(8, FontSize), Display);
        return new Size(_box.W + 2, _box.H + 2);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _box ??= MathParser.Parse(Latex ?? "", Math.Max(8, FontSize), Display);
        var brush = Foreground;
        if (brush is null && Application.Current is { } app && app.TryFindResource("CoaxFg", out var res))
            brush = res as IBrush;
        brush ??= Brushes.Gainsboro;
        var pen = new Pen(brush, 1);
        _box.Draw(context, brush, pen, 1, _box.B + 1);
    }
}

internal abstract class MBox
{
    public double W { get; protected set; }
    public double H { get; protected set; }
    public double B { get; protected set; }

    public abstract void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline);

    /// <summary>紧凑描述本节点与子节点（诊断/取证用）。</summary>
    public abstract string Describe();
}

internal sealed class MText : MBox
{
    private readonly string _raw;
    private readonly double _size;
    private readonly bool _italic;
    private readonly FontFamily _family;

    public MText(string text, double size, bool italic, FontFamily? family = null)
    {
        _raw = text;
        _size = size;
        _italic = italic;
        _family = family ?? MathParser.MathFont;
        var ft = Build(Brushes.White);
        W = ft.WidthIncludingTrailingWhitespace;
        H = ft.Height;
        B = ft.Baseline;
    }

    private FormattedText Build(IBrush brush) => new(_raw, CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight,
        new Typeface(_family, _italic ? FontStyle.Italic : FontStyle.Normal, FontWeight.Normal),
        _size, brush);

    public override void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline)
    {
        var ft = Build(brush);
        ctx.DrawText(ft, new Point(x, baseline - ft.Baseline));
    }

    public override string Describe() => "T(" + _raw + ")";
}

internal sealed class MRow : MBox
{
    private readonly List<MBox> _items;

    public MRow(List<MBox> items)
    {
        _items = items;
        var w = 0.0;
        var b = 0.0;
        var depth = 0.0;
        foreach (var item in items)
        {
            w += item.W;
            b = Math.Max(b, item.B);
            depth = Math.Max(depth, item.H - item.B);
        }
        W = w;
        B = b;
        H = b + depth;
    }

    public override void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline)
    {
        foreach (var item in _items)
        {
            item.Draw(ctx, brush, pen, x, baseline);
            x += item.W;
        }
    }

    public override string Describe() => "R(" + string.Join(",", _items.Select(i => i.Describe())) + ")";
}

internal sealed class MScript : MBox
{
    private readonly MBox _base;
    private readonly MBox? _sup;
    private readonly MBox? _sub;

    public MScript(MBox b, MBox? sup, MBox? sub)
    {
        _base = b;
        _sup = sup;
        _sub = sub;
        var right = Math.Max(sup?.W ?? 0, sub?.W ?? 0) + 2;
        W = b.W + right;
        B = Math.Max(b.B, (sup?.H ?? 0) * 0.9 + b.B);
        H = Math.Max(b.H, b.B + (sub?.H ?? 0) * 0.8);
        if (sup is not null) H = Math.Max(H, b.B + sup.H * 0.9);
    }

    public override void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline)
    {
        _base.Draw(ctx, brush, pen, x, baseline);
        var sx = x + _base.W + 1;
        _sup?.Draw(ctx, brush, pen, sx, baseline - _base.H * 0.45);
        _sub?.Draw(ctx, brush, pen, sx, baseline + _base.H * 0.18);
    }

    public override string Describe() =>
        "S(" + _base.Describe() + (_sup is null ? "" : ",^" + _sup.Describe()) +
        (_sub is null ? "" : ",_" + _sub.Describe()) + ")";
}

internal sealed class MFraction : MBox
{
    private readonly MBox _num;
    private readonly MBox _den;
    private readonly double _gap;

    public MFraction(MBox num, MBox den, double size)
    {
        _num = num;
        _den = den;
        _gap = Math.Max(2, size * 0.14);
        W = Math.Max(num.W, den.W) + size * 0.4;
        B = num.H + _gap;
        H = num.H + den.H + _gap * 2;
    }

    public override void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline)
    {
        var cx = x + (W - _num.W) / 2;
        // 分子要整体落在分数线之上：基线 = 分数线 - 间距 - 分子下伸部。
        _num.Draw(ctx, brush, pen, cx, baseline - _gap - (_num.H - _num.B));
        var dx = x + (W - _den.W) / 2;
        _den.Draw(ctx, brush, pen, dx, baseline + _gap + _den.B);
        ctx.DrawLine(pen, new Point(x + 1, baseline), new Point(x + W - 1, baseline));
    }

    public override string Describe() => "F(" + _num.Describe() + "/" + _den.Describe() + ")";
}

internal sealed class MSqrt : MBox
{
    private readonly MBox _inner;

    public MSqrt(MBox inner)
    {
        _inner = inner;
        W = inner.W + 14;
        // 根号横线落在被开方内容上方 2px：上伸部按 inner.B 计算，
        // 下伸部沿用 inner 的深度，盒子高度与绘制范围严格一致（否则会被裁掉）。
        B = inner.B + 3;
        H = B + (inner.H - inner.B) + 4;
    }

    public override void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline)
    {
        _inner.Draw(ctx, brush, pen, x + 11, baseline);
        var top = baseline - _inner.B - 2;
        var mid = baseline - _inner.B * 0.35;
        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            g.BeginFigure(new Point(x, mid), false);
            g.LineTo(new Point(x + 4, baseline));
            g.LineTo(new Point(x + 8, top));
            g.LineTo(new Point(x + W, top));
        }
        ctx.DrawGeometry(null, pen, path);
    }

    public override string Describe() => "Q(" + _inner.Describe() + ")";
}

internal sealed class MBigOp : MBox
{
    private readonly MBox _op;
    private readonly MBox? _above;
    private readonly MBox? _below;
    private readonly bool _display;

    public MBigOp(MBox op, MBox? above, MBox? below, bool display)
    {
        _op = op;
        _above = above;
        _below = below;
        _display = display;
        if (display)
        {
            W = Math.Max(op.W, Math.Max(above?.W ?? 0, below?.W ?? 0));
            B = (above?.H ?? 0) + op.B + 2;
            H = B + (op.H - op.B) + 2 + (below?.H ?? 0);
        }
        else
        {
            W = op.W + Math.Max(above?.W ?? 0, below?.W ?? 0) + 2;
            B = op.B;
            H = op.H;
        }
    }

    public override void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline)
    {
        if (_display)
        {
            var opX = x + (W - _op.W) / 2;
            _above?.Draw(ctx, brush, pen, x + (W - _above.W) / 2,
                baseline - _op.B - 2 - (_above.H - _above.B));
            _op.Draw(ctx, brush, pen, opX, baseline);
            _below?.Draw(ctx, brush, pen, x + (W - _below.W) / 2,
                baseline + (_op.H - _op.B) + 2 + _below.B);
        }
        else
        {
            _op.Draw(ctx, brush, pen, x, baseline);
            var sx = x + _op.W + 1;
            _above?.Draw(ctx, brush, pen, sx, baseline - _op.H * 0.45);
            _below?.Draw(ctx, brush, pen, sx, baseline + _op.H * 0.18);
        }
    }

    public override string Describe() =>
        "B(" + _op.Describe() + (_above is null ? "" : ",^" + _above.Describe()) +
        (_below is null ? "" : ",_" + _below.Describe()) + ")";
}

internal static class MathParser
{
    public static readonly FontFamily MathFont = FontFamily.Parse("Cambria Math, Segoe UI, sans-serif");

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["epsilon"] = "ε",
        ["zeta"] = "ζ", ["eta"] = "η", ["theta"] = "θ", ["lambda"] = "λ", ["mu"] = "μ",
        ["nu"] = "ν", ["xi"] = "ξ", ["pi"] = "π", ["rho"] = "ρ", ["sigma"] = "σ",
        ["tau"] = "τ", ["phi"] = "φ", ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω",
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ",
        ["Pi"] = "Π", ["Sigma"] = "Σ", ["Phi"] = "Φ", ["Omega"] = "Ω",
        ["times"] = "×", ["cdot"] = "·", ["pm"] = "±", ["mp"] = "∓",
        ["le"] = "≤", ["leq"] = "≤", ["ge"] = "≥", ["geq"] = "≥", ["ne"] = "≠", ["neq"] = "≠",
        ["approx"] = "≈", ["equiv"] = "≡", ["to"] = "→", ["rightarrow"] = "→",
        ["leftarrow"] = "←", ["Rightarrow"] = "⇒", ["infty"] = "∞",
        ["partial"] = "∂", ["nabla"] = "∇", ["in"] = "∈", ["notin"] = "∉",
        ["subset"] = "⊂", ["cup"] = "∪", ["cap"] = "∩", ["forall"] = "∀", ["exists"] = "∃",
        ["sum"] = "Σ", ["prod"] = "∏", ["int"] = "∫", ["oint"] = "∮",
        ["ldots"] = "…", ["cdots"] = "⋯", ["quad"] = " ", ["qquad"] = "  ",
        ["{"] = "{", ["}"] = "}", ["%"] = "%", ["_"] = "_", ["&"] = "&", ["#"] = "#",
    };

    public static MBox Parse(string tex, double size, bool display) =>
        new Parser(tex ?? "", size, display).ParseRow('\0');


    private sealed class Parser
    {
        private readonly string _s;
        private readonly double _size;
        private readonly bool _display;
        private int _i;

        public Parser(string s, double size, bool display)
        {
            _s = s;
            _size = size;
            _display = display;
        }

        public MBox ParseRow(char stop)
        {
            var items = new List<MBox>();
            while (_i < _s.Length)
            {
                var c = _s[_i];
                if (stop != '\0' && c == stop) break;
                if (c == '}') break;
                if (char.IsWhiteSpace(c)) { _i++; continue; }

                if (c == '^' || c == '_')
                {
                    var baseBox = items.Count > 0 ? items[^1] : new MRow([]);
                    if (items.Count > 0) items.RemoveAt(items.Count - 1);
                    MBox? sup = null;
                    MBox? sub = null;
                    while (_i < _s.Length && (_s[_i] == '^' || _s[_i] == '_'))
                    {
                        var kind = _s[_i];
                        _i++;
                        var arg = ParseScriptArg();
                        if (kind == '^') sup = arg; else sub = arg;
                    }
                    items.Add(new MScript(baseBox, sup, sub));
                    continue;
                }

                if (c == '{')
                {
                    _i++;
                    var inner = ParseRow('}');
                    if (_i < _s.Length && _s[_i] == '}') _i++;
                    items.Add(inner);
                    continue;
                }

                if (c == '\\')
                {
                    items.Add(ParseCommand());
                    continue;
                }

                if (char.IsLetter(c))
                {
                    var start = _i;
                    while (_i < _s.Length && char.IsLetter(_s[_i])) _i++;
                    var word = _s[start.._i];
                    items.Add(Text(word, italic: true));
                    continue;
                }

                if (char.IsDigit(c) || c == '.')
                {
                    var start = _i;
                    while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
                    items.Add(Text(_s[start.._i], italic: false));
                    continue;
                }

                items.Add(Text(c.ToString(), italic: false));
                _i++;
            }
            return new MRow(items);
        }

        private MBox ParseCommand()
        {
            _i++; // '\'
            var start = _i;
            while (_i < _s.Length && char.IsLetter(_s[_i])) _i++;
            var name = _s[start.._i];
            if (name.Length == 0 && _i < _s.Length)
            {
                // \ 后跟符号（\, \; \{ \} 等）
                var ch = _s[_i++].ToString();
                return Text(ch, italic: false);
            }

            switch (name)
            {
                case "frac":
                case "dfrac":
                {
                    var num = ParseScriptArg(sizeScale: 0.88);
                    var den = ParseScriptArg(sizeScale: 0.88);
                    return new MFraction(num, den, _size);
                }
                case "sqrt":
                {
                    if (_i < _s.Length && _s[_i] == '[')
                    {
                        while (_i < _s.Length && _s[_i] != ']') _i++;
                        if (_i < _s.Length) _i++;
                    }
                    return new MSqrt(ParseScriptArg(sizeScale: 1.0));
                }
                case "text":
                case "mathrm":
                case "operatorname":
                {
                    var raw = ReadRawGroup();
                    return Text(raw, italic: false);
                }
                case "sum":
                case "prod":
                case "int":
                case "oint":
                {
                    var op = new MText(Symbols[name], _size * 1.35, italic: false, MathFont);
                    MBox? above = null;
                    MBox? below = null;
                    while (_i < _s.Length && (_s[_i] == '^' || _s[_i] == '_'))
                    {
                        var kind = _s[_i];
                        _i++;
                        var arg = ParseScriptArg();
                        if (kind == '^') above = arg; else below = arg;
                    }
                    return new MBigOp(op, above, below, _display);
                }
                case "left":
                case "right":
                    if (_i < _s.Length)
                    {
                        var d = _s[_i];
                        _i++;
                        if (d == '\\')
                        {
                            _i--;
                            return ParseCommand();
                        }
                        if (d == '.') return new MRow([]);
                        return Text(d.ToString(), italic: false);
                    }
                    return new MRow([]);
            }

            if (Symbols.TryGetValue(name, out var symbol))
                return Text(symbol, italic: false);

            // 未知命令：按正体显示命令名（保持可见，不丢内容）。
            return Text(name, italic: false);
        }

        private string ReadRawGroup()
        {
            if (_i >= _s.Length || _s[_i] != '{') return "";
            var depth = 0;
            var start = _i + 1;
            while (_i < _s.Length)
            {
                if (_s[_i] == '{') depth++;
                else if (_s[_i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        var text = _s[start.._i];
                        _i++;
                        return text;
                    }
                }
                _i++;
            }
            return _s[start..];
        }

        private MBox ParseScriptArg(double sizeScale = 0.7)
        {
            if (_i >= _s.Length) return new MRow([]);
            if (_s[_i] == '{')
            {
                _i++;
                var inner = ParseRow('}');
                if (_i < _s.Length && _s[_i] == '}') _i++;
                return Scale(inner, sizeScale);
            }
            if (_s[_i] == '\\') return Scale(ParseCommand(), sizeScale);
            if (char.IsLetter(_s[_i]))
            {
                var start = _i;
                while (_i < _s.Length && char.IsLetter(_s[_i])) _i++;
                return Scale(Text(_s[start.._i], italic: true), sizeScale);
            }
            var ch = _s[_i++].ToString();
            return Scale(Text(ch, italic: false), sizeScale);
        }

        private MText Text(string text, bool italic) => new(text, _size, italic, MathFont);

        /// <summary>脚本层字号缩放到 0.7，用嵌套控制的方式重建（保持布局正确）。</summary>
        private MBox Scale(MBox box, double scale)
        {
            // 简单实现：把文本盒按字号重建；复合盒只做视觉缩放（包一层变换盒）。
            return new MScaled(box, scale);
        }
    }

    private sealed class MScaled : MBox
    {
        private readonly MBox _inner;
        private readonly double _scale;

        public MScaled(MBox inner, double scale)
        {
            _inner = inner;
            _scale = scale;
            W = inner.W * scale;
            H = inner.H * scale;
            B = inner.B * scale;
        }

        public override void Draw(DrawingContext ctx, IBrush brush, Pen pen, double x, double baseline)
        {
            // 先按缩放绘制到本地原点，再平移到目标位置：
            // 平移量必须是 x/baseline 本身（矩阵为 p*scale + t），不能再除以 scale。
            using (ctx.PushTransform(Matrix.CreateScale(_scale, _scale) *
                                     Matrix.CreateTranslation(x, baseline)))
            {
                _inner.Draw(ctx, brush, pen, 0, 0);
            }
        }

        public override string Describe() =>
            "K" + _scale.ToString("0.##", CultureInfo.InvariantCulture) + "(" + _inner.Describe() + ")";
    }
}
