using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Coax.Desktop.Controls;

/// <summary>
/// 离线 Mermaid 渲染（无 JS 宿主）：支持 <c>flowchart/graph TD|TB|LR|RL</c> 的节点/边/边标签，
/// 以及 <c>sequenceDiagram</c> 的参与者/消息/Note。图在控件内布局并用 DrawingContext 绘制，
/// 不引入 WebView 或 Node 依赖。
/// </summary>
public sealed class MermaidView : Control
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<MermaidView, string?>(nameof(Source));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<MermaidView, double>(nameof(FontSize), 12);

    private Diagram? _diagram;

    /// <summary>解析结果的只读摘要（取证断言用，不参与渲染）。</summary>
    public int NodeCount { get; private set; }
    public int EdgeCount { get; private set; }
    public string NodeLabels { get; private set; } = "";
    public string EdgeLabels { get; private set; } = "";
    public int ParticipantCount { get; private set; }
    public string ParticipantLabels { get; private set; } = "";
    public int MessageCount { get; private set; }
    public string MessageLabels { get; private set; } = "";

    static MermaidView()
    {
        SourceProperty.Changed.AddClassHandler<MermaidView>((c, _) => c.Rebuild());
        FontSizeProperty.Changed.AddClassHandler<MermaidView>((c, _) => c.Rebuild());
    }

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    private void Rebuild()
    {
        _diagram = MermaidParser.Parse(Source ?? "", Math.Max(9, FontSize));
        NodeCount = _diagram.Nodes.Count;
        EdgeCount = _diagram.Edges.Count;
        NodeLabels = string.Join("|", _diagram.Nodes.Select(n => n.Label));
        EdgeLabels = string.Join("|", _diagram.Edges.Select(e => e.Label));
        ParticipantCount = _diagram.Participants.Count;
        ParticipantLabels = string.Join("|", _diagram.Participants.Select(p => p.Label));
        MessageCount = _diagram.Messages.Count;
        MessageLabels = string.Join("|", _diagram.Messages.Select(m => m.Text));
        InvalidateMeasure();
        InvalidateVisual();
    }

    private double _scale = 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        _diagram ??= MermaidParser.Parse(Source ?? "", Math.Max(9, FontSize));
        var w = _diagram.W + 4;
        var h = _diagram.H + 4;
        // 图比查看器宽时整体等比缩小（与 mermaid 的 fit-width 一致），避免右侧节点被裁掉。
        if (double.IsFinite(availableSize.Width) && availableSize.Width > 80 && w > availableSize.Width)
        {
            _scale = availableSize.Width / w;
            return new Size(availableSize.Width, h * _scale);
        }
        _scale = 1;
        return new Size(w, h);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _diagram ??= MermaidParser.Parse(Source ?? "", Math.Max(9, FontSize));
        var fg = Res("CoaxFg", Brushes.Gainsboro);
        var line = Res("CoaxLine", Brushes.DimGray);
        var fill = Res("CoaxFg05", Brushes.Transparent);
        var muted = Res("CoaxMuted", Brushes.Gray);
        using (context.PushTransform(Matrix.CreateScale(_scale, _scale)))
        {
            _diagram.Draw(context, fg, line, fill, muted);
        }
    }

    private static IBrush Res(string key, IBrush fallback)
    {
        if (Application.Current is { } app && app.TryFindResource(key, out var value) && value is IBrush brush)
            return brush;
        return fallback;
    }
}

internal sealed class Diagram
{
    public double W;
    public double H;
    public readonly List<Node> Nodes = [];
    public readonly List<Edge> Edges = [];
    public readonly List<Participant> Participants = [];
    public readonly List<Message> Messages = [];
    public bool IsSequence;

    public void Draw(DrawingContext ctx, IBrush fg, IBrush line, IBrush fill, IBrush muted)
    {
        if (IsSequence)
        {
            DrawSequence(ctx, fg, line, muted);
            return;
        }

        var pen = new Pen(line, 1.4);
        foreach (var edge in Edges)
        {
            var a = Nodes[edge.From];
            var b = Nodes[edge.To];
            var start = EdgePoint(a, b);
            var end = EdgePoint(b, a);
            ctx.DrawLine(pen, start, end);
            DrawArrow(ctx, line, start, end);
            if (edge.Label.Length > 0)
            {
                var ft = Text(edge.Label, 10, muted);
                var mx = (start.X + end.X) / 2 - ft.Width / 2;
                var my = (start.Y + end.Y) / 2 - ft.Height - 2;
                ctx.DrawText(ft, new Point(mx, my));
            }
        }

        foreach (var node in Nodes)
        {
            var rect = new Rect(node.X, node.Y, node.W, node.H);
            if (node.Diamond)
            {
                var geo = new StreamGeometry();
                using (var g = geo.Open())
                {
                    g.BeginFigure(new Point(rect.Center.X, rect.Y), true);
                    g.LineTo(new Point(rect.Right, rect.Center.Y));
                    g.LineTo(new Point(rect.Center.X, rect.Bottom));
                    g.LineTo(new Point(rect.X, rect.Center.Y));
                    g.EndFigure(true);
                }
                ctx.DrawGeometry(fill, new Pen(line, 1.4), geo);
            }
            else
            {
                ctx.DrawRectangle(fill, new Pen(line, 1.2), rect, 8, 8);
            }
            var text = Text(node.Label, 11, fg);
            ctx.DrawText(text, new Point(rect.Center.X - text.Width / 2,
                rect.Center.Y - text.Height / 2));
        }
    }

    private void DrawSequence(DrawingContext ctx, IBrush fg, IBrush line, IBrush muted)
    {
        var pen = new Pen(line, 1.2);
        foreach (var p in Participants)
        {
            var rect = new Rect(p.X, 4, p.W, 26);
            ctx.DrawRectangle(null, new Pen(line, 1.2), rect, 5, 5);
            var ft = Text(p.Label, 11, fg);
            ctx.DrawText(ft, new Point(rect.Center.X - ft.Width / 2, rect.Center.Y - ft.Height / 2));
            if (!p.Hidden)
                ctx.DrawLine(new Pen(line, 0.8, new DashStyle([3, 3], 0)),
                    new Point(rect.Center.X, rect.Bottom), new Point(rect.Center.X, H - 4));
        }

        foreach (var m in Messages)
        {
            if (m.Note)
            {
                var ft0 = Text(m.Text, 10, muted);
                var r = new Rect(m.FromX - ft0.Width / 2 - 6, m.Y - 8, ft0.Width + 12, 18);
                ctx.DrawRectangle(null, new Pen(line, 0.9, new DashStyle([3, 3], 0)), r, 4, 4);
                ctx.DrawText(ft0, new Point(r.X + 6, r.Center.Y - ft0.Height / 2));
                continue;
            }

            var dashed = m.Dashed;
            var p = dashed ? new Pen(line, 1.1, new DashStyle([4, 3], 0)) : pen;
            ctx.DrawLine(p, new Point(m.FromX, m.Y), new Point(m.ToX, m.Y));
            DrawArrow(ctx, line, new Point(m.FromX, m.Y), new Point(m.ToX, m.Y));
            var ft = Text(m.Text, 10, fg);
            ctx.DrawText(ft, new Point((m.FromX + m.ToX) / 2 - ft.Width / 2, m.Y - ft.Height - 3));
        }
    }

    private static Point EdgePoint(Node from, Node to)
    {
        var cx = from.X + from.W / 2;
        var cy = from.Y + from.H / 2;
        var dx = to.X + to.W / 2 - cx;
        var dy = to.Y + to.H / 2 - cy;
        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001) return new Point(cx, cy);
        var sx = dx == 0 ? double.PositiveInfinity : from.W / 2 / Math.Abs(dx);
        var sy = dy == 0 ? double.PositiveInfinity : from.H / 2 / Math.Abs(dy);
        var s = Math.Min(sx, sy);
        return new Point(cx + dx * s, cy + dy * s);
    }

    private static void DrawArrow(DrawingContext ctx, IBrush brush, Point from, Point to)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1) return;
        var ux = dx / len;
        var uy = dy / len;
        var px = -uy;
        var py = ux;
        var tip = to;
        var back = new Point(to.X - ux * 9, to.Y - uy * 9);
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(tip, true);
            g.LineTo(new Point(back.X + px * 4, back.Y + py * 4));
            g.LineTo(new Point(back.X - px * 4, back.Y - py * 4));
            g.EndFigure(true);
        }
        ctx.DrawGeometry(brush, null, geo);
    }

    internal static FormattedText Text(string text, double size, IBrush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Parse("Inter, Segoe UI, sans-serif")), size, brush);
}

internal sealed class Node
{
    public string Id = "";
    public string Label = "";
    public bool Diamond;
    public double X;
    public double Y;
    public double W;
    public double H;

    public int Rank;
    public int Order;
}

internal sealed class Edge
{
    public int From;
    public int To;
    public string Label = "";
}

internal sealed class Participant
{
    public string Id = "";
    public string Label = "";
    public double X;
    public double W;
    public bool Hidden;
}

internal sealed class Message
{
    public int From;
    public int To;
    public int FromX;
    public int ToX;
    public double Y;
    public string Text = "";
    public bool Dashed;
    public bool Note;
}

internal static class MermaidParser
{
    public static Diagram Parse(string source, double fontSize)
    {
        var lines = (source ?? "").Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return new Diagram { W = 10, H = 10 };

        var header = lines[0].ToLowerInvariant();
        if (header.StartsWith("sequencediagram")) return ParseSequence(lines.Skip(1).ToList());
        return ParseFlowchart(lines, header, fontSize);
    }

    private static Diagram ParseFlowchart(List<string> lines, string header, double fontSize)
    {
        var horizontal = header.Contains(" lr") || header.Contains(" rl") || header.EndsWith("lr") || header.EndsWith("rl");
        var diagram = new Diagram();
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = 0;

        int Node(string id, string label, bool diamond)
        {
            if (byId.TryGetValue(id, out var index))
            {
                if (label.Length > 0) diagram.Nodes[index].Label = label;
                if (diamond) diagram.Nodes[index].Diamond = true;
                return index;
            }
            var node = new Node { Id = id, Label = label.Length > 0 ? label : id, Diamond = diamond, Order = order++ };
            diagram.Nodes.Add(node);
            byId[id] = diagram.Nodes.Count - 1;
            return byId[id];
        }

        foreach (var raw in lines.Skip(1))
        {
            var line = raw;
            if (line.StartsWith("subgraph", StringComparison.OrdinalIgnoreCase) || line == "end" ||
                line.StartsWith("classDef", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("style", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("linkStyle", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("direction", StringComparison.OrdinalIgnoreCase))
                continue;

            // 链式边：A --> B --> C；连接符可带 |标签|
            var segments = SplitChain(line);
            string? previous = null;
            var pendingLabel = "";
            foreach (var segment in segments)
            {
                var (nodePart, edgeLabel, connector) = ParseSegment(segment);
                if (nodePart.Id.Length == 0)
                {
                    // 纯连接符段：把 |标签| 记到下一段节点建边时使用。
                    if (edgeLabel.Length > 0) pendingLabel = edgeLabel;
                    continue;
                }
                var nodeIndex = Node(nodePart.Id, nodePart.Label, nodePart.Diamond);
                if (previous is not null)
                {
                    diagram.Edges.Add(new Edge
                    {
                        From = byId[previous], To = nodeIndex, Label = pendingLabel,
                    });
                    pendingLabel = "";
                }
                previous = nodePart.Id;
                _ = connector;
            }
        }

        LayoutFlow(diagram, horizontal, fontSize);
        return diagram;
    }

    private static List<string> SplitChain(string line)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c is '[' or '(' or '{') depth++;
            else if (c is ']' or ')' or '}') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && c == '-' && i + 1 < line.Length && (line[i + 1] == '-' || line[i + 1] == '>'))
            {
                if (i > start) result.Add(line[start..i]);
                start = i;
                // 找到连接符结束位置（含紧随其后的 |标签|）
                while (i < line.Length && (line[i] == '-' || line[i] == '>' || line[i] == '.' || line[i] == '=')) i++;
                if (i < line.Length && line[i] == '|')
                {
                    var close = line.IndexOf('|', i + 1);
                    if (close > i) i = close + 1;
                }
                if (i > start) result.Add(line[start..i]);
                start = i;
                i--;
            }
        }
        if (start < line.Length) result.Add(line[start..]);
        return result;
    }

    private static (NodeSpec Node, string Label, string Connector) ParseSegment(string segment)
    {
        segment = segment.Trim();
        if (segment.Length == 0) return (new NodeSpec("", "", false), "", "");

        // 纯连接符（可带 |标签|）
        if (segment[0] is '-' or '>' or '<' or '.' or '=' or '|')
        {
            var edgeLabel = "";
            if (segment.Contains('|'))
            {
                var a = segment.IndexOf('|');
                var b = segment.IndexOf('|', a + 1);
                if (b > a) edgeLabel = segment[(a + 1)..b].Trim().Trim('"');
            }
            return (new NodeSpec("", "", false), edgeLabel, segment);
        }

        var i = 0;
        while (i < segment.Length && (char.IsLetterOrDigit(segment[i]) || segment[i] == '_')) i++;
        var id = segment[..i];
        if (id.Length == 0) return (new NodeSpec("", "", false), "", "");

        // 裸节点引用（`B --> C` 里的 B）不携带标签：label 留空，Node() 只在建节点时用 id 兜底，
        // 这样后出现的引用不会覆盖前面已声明的 `B{已确认?}` 标签。
        var label = "";
        var diamond = false;
        var rest = segment[i..].Trim();
        if (rest.Length > 0)
        {
            if (rest.StartsWith("((") && rest.Contains("))"))
            {
                label = rest[2..rest.IndexOf("))", StringComparison.Ordinal)];
            }
            else if (rest.StartsWith("[[") && rest.Contains("]]"))
            {
                label = rest[2..rest.IndexOf("]]", StringComparison.Ordinal)];
            }
            else if (rest[0] == '[')
            {
                var end = rest.IndexOf(']');
                if (end > 0) label = rest[1..end];
            }
            else if (rest[0] == '(')
            {
                var end = rest.IndexOf(')');
                if (end > 0) label = rest[1..end];
            }
            else if (rest[0] == '{')
            {
                var end = rest.IndexOf('}');
                if (end > 0)
                {
                    label = rest[1..end];
                    diamond = true;
                }
            }
        }

        label = label.Trim().Trim('"').Replace("<br/>", " ").Replace("<br>", " ").Replace("\\n", " ");
        return (new NodeSpec(id, label, diamond), "", "");
    }

    private sealed record NodeSpec(string Id, string Label, bool Diamond);

    private static void LayoutFlow(Diagram diagram, bool horizontal, double fontSize)
    {
        if (diagram.Nodes.Count == 0)
        {
            diagram.W = 10;
            diagram.H = 10;
            return;
        }

        // 分层：无入边的节点为第 0 层，其余取前驱层 +1（防环）。
        var incoming = new int[diagram.Nodes.Count];
        foreach (var e in diagram.Edges) incoming[e.To]++;
        var rank = new int[diagram.Nodes.Count];
        var queue = new Queue<int>();
        for (var i = 0; i < diagram.Nodes.Count; i++)
            if (incoming[i] == 0) queue.Enqueue(i);
        if (queue.Count == 0) queue.Enqueue(0);
        while (queue.Count > 0)
        {
            var i = queue.Dequeue();
            foreach (var e in diagram.Edges.Where(e => e.From == i))
            {
                if (rank[e.To] < rank[i] + 1)
                {
                    rank[e.To] = rank[i] + 1;
                    queue.Enqueue(e.To);
                }
            }
        }
        foreach (var node in diagram.Nodes) node.Rank = rank[diagram.Nodes.IndexOf(node)];

        var pad = 18.0;
        var gap = 34.0;
        var ranks = diagram.Nodes.GroupBy(n => n.Rank).OrderBy(g => g.Key).ToList();
        foreach (var group in ranks)
        {
            var nodes = group.OrderBy(n => n.Order).ToList();
            foreach (var node in nodes)
            {
                var ft = Diagram.Text(node.Label, Math.Max(10, fontSize - 1), Brushes.White);
                node.W = Math.Max(76, ft.Width + 26);
                node.H = node.Diamond ? Math.Max(46, ft.Height + 20) : 34;
            }

            var rankIndex = ranks.IndexOf(group);
            if (horizontal)
            {
                var x = pad + rankIndex * 0;
                // LR：同一层竖排，层间横向推进
                var maxW = nodes.Max(n => n.W);
                var y = pad;
                foreach (var node in nodes)
                {
                    node.X = pad + rankIndex * (maxW + gap * 1.6);
                    node.Y = y;
                    y += node.H + gap;
                }
            }
            else
            {
                var y = pad + rankIndex * (nodes.Max(n => n.H) + gap);
                var total = nodes.Sum(n => n.W) + gap * Math.Max(0, nodes.Count - 1);
                var x = pad;
                foreach (var node in nodes)
                {
                    node.X = x;
                    node.Y = y;
                    x += node.W + gap;
                }
                _ = total;
            }
        }

        if (diagram.Nodes.Count > 0)
        {
            diagram.W = diagram.Nodes.Max(n => n.X + n.W) + pad;
            diagram.H = diagram.Nodes.Max(n => n.Y + n.H) + pad;
        }
    }

    private static Diagram ParseSequence(List<string> lines)
    {
        var diagram = new Diagram { IsSequence = true };
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = 0;

        int ParticipantOf(string id, string? alias = null)
        {
            if (byId.TryGetValue(id, out var index)) return index;
            var label = string.IsNullOrWhiteSpace(alias) ? id : alias!;
            diagram.Participants.Add(new Participant { Id = id, Label = label });
            byId[id] = order++;
            return byId[id];
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("participant ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("actor ", StringComparison.OrdinalIgnoreCase))
            {
                var body = line[(line.IndexOf(' ') + 1)..].Trim();
                var asIndex = body.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                if (asIndex > 0) ParticipantOf(body[..asIndex].Trim(), body[(asIndex + 4)..].Trim());
                else ParticipantOf(body);
                continue;
            }
            if (line.StartsWith("note ", StringComparison.OrdinalIgnoreCase))
            {
                var over = line.IndexOf(" over ", StringComparison.OrdinalIgnoreCase);
                var noteColon = line.IndexOf(':');
                if (over > 0 && noteColon > over)
                {
                    var ids = line[(over + 6)..noteColon].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var p = ParticipantOf(ids[0]);
                    diagram.Messages.Add(new Message
                    {
                        From = p, To = p, Text = line[(noteColon + 1)..].Trim(), Note = true,
                    });
                }
                continue;
            }

            // 虚线 -->> 必须优先匹配：它包含子串 ->>，先查 ->> 会把 "R-" 当成发送者。
            var arrow = line.IndexOf("-->>", StringComparison.Ordinal);
            var dashed = arrow >= 0;
            if (arrow < 0) arrow = line.IndexOf("->>", StringComparison.Ordinal);
            if (arrow < 0) continue;
            var fromId = line[..arrow].Trim();
            var after = line[(arrow + (dashed ? 4 : 3))..];
            var colon = after.IndexOf(':');
            var toId = (colon >= 0 ? after[..colon] : after).Trim();
            var text = colon >= 0 ? after[(colon + 1)..].Trim() : "";
            var from = ParticipantOf(fromId);
            var to = ParticipantOf(toId);
            diagram.Messages.Add(new Message { From = from, To = to, Text = text, Dashed = dashed });
        }

        if (diagram.Participants.Count == 0) diagram.Participants.Add(new Participant { Label = "A" });

        var pad = 14.0;
        var gap = 60.0;
        var x = pad;
        foreach (var p in diagram.Participants)
        {
            var ft = Diagram.Text(p.Label, 11, Brushes.White);
            p.W = Math.Max(72, ft.Width + 22);
            p.X = x;
            x += p.W + gap;
        }
        diagram.W = Math.Max(120, x - gap + pad);

        var y = 44.0;
        foreach (var m in diagram.Messages)
        {
            m.Y = y;
            m.FromX = (int)(diagram.Participants[m.From].X + diagram.Participants[m.From].W / 2);
            m.ToX = (int)(diagram.Participants[m.To].X + diagram.Participants[m.To].W / 2);
            y += 30;
        }
        diagram.H = y + 10;
        return diagram;
    }
}
