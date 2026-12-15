using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using WarnoStudio.Core.Models;

namespace WarnoStudio.App.Views;

/// <summary>
/// Interactive 2D visual node-graph canvas with drag-and-drop node positioning,
/// smooth bezier wires, color-coded node headers (When / If / Do / Rule), and click selection.
/// </summary>
public sealed class NodeCanvasControl : Control
{
    private const double NodeWidth = 196;
    private const double NodeHeight = 76;

    public static readonly StyledProperty<LogicGraph?> GraphProperty =
        AvaloniaProperty.Register<NodeCanvasControl, LogicGraph?>(nameof(Graph));

    public static readonly StyledProperty<LogicNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<NodeCanvasControl, LogicNode?>(
            nameof(SelectedNode),
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<int> RevisionProperty =
        AvaloniaProperty.Register<NodeCanvasControl, int>(nameof(Revision));

    private LogicNode? _draggingNode;
    private Point _dragOffset;

    static NodeCanvasControl()
    {
        AffectsRender<NodeCanvasControl>(GraphProperty, SelectedNodeProperty, RevisionProperty);
    }

    public LogicGraph? Graph
    {
        get => GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    public LogicNode? SelectedNode
    {
        get => GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public int Revision
    {
        get => GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(new SolidColorBrush(Color.Parse("#0B0F14")), bounds);

        // Subtle tactical dot/grid background
        var gridPen = new Pen(new SolidColorBrush(Color.Parse("#1A222D")), 1);
        for (double x = 0; x < bounds.Width; x += 28)
            context.DrawLine(gridPen, new Point(x, 0), new Point(x, bounds.Height));
        for (double y = 0; y < bounds.Height; y += 28)
            context.DrawLine(gridPen, new Point(0, y), new Point(bounds.Width, y));

        var graph = Graph;
        if (graph is null || graph.Nodes.Count == 0)
        {
            var hint = new FormattedText(
                "Click '+ Wire' on any node in the catalog to place it on this canvas. Drag nodes to arrange.",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                13,
                new SolidColorBrush(Color.Parse("#8B949E")));
            context.DrawText(hint, new Point(24, 24));
            return;
        }

        var nodeById = graph.Nodes.ToDictionary(n => n.Id);

        // Draw smooth bezier wires first
        var wirePen = new Pen(new SolidColorBrush(Color.Parse("#E5A93B")), 2.2);
        foreach (var edge in graph.Edges)
        {
            if (!nodeById.TryGetValue(edge.FromNodeId, out var from) ||
                !nodeById.TryGetValue(edge.ToNodeId, out var to))
            {
                continue;
            }

            var start = new Point(from.X + NodeWidth, from.Y + NodeHeight / 2);
            var end = new Point(to.X, to.Y + NodeHeight / 2);
            var dx = Math.Max(48, Math.Abs(end.X - start.X) * 0.5);

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(start, false);
                ctx.CubicBezierTo(new Point(start.X + dx, start.Y), new Point(end.X - dx, end.Y), end);
            }
            context.DrawGeometry(null, wirePen, geo);
        }

        // Draw nodes
        foreach (var node in graph.Nodes)
        {
            var rect = new Rect(node.X, node.Y, NodeWidth, NodeHeight);
            var isSelected = SelectedNode?.Id == node.Id;
            var accent = GetKindColor(node.Kind);

            var bg = new SolidColorBrush(Color.Parse("#161B22"));
            var border = new Pen(new SolidColorBrush(isSelected ? Color.Parse("#FFFFFF") : accent), isSelected ? 2.2 : 1.4);
            context.DrawRectangle(bg, border, rect, 8, 8);

            // Header bar
            var headerRect = new Rect(node.X + 1, node.Y + 1, NodeWidth - 2, 22);
            context.FillRectangle(new SolidColorBrush(Color.FromArgb(55, accent.R, accent.G, accent.B)), headerRect);

            var kindText = new FormattedText(
                node.Kind.ToString().ToUpperInvariant(),
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
                10,
                new SolidColorBrush(accent));
            context.DrawText(kindText, new Point(node.X + 10, node.Y + 5));

            var titleText = new FormattedText(
                node.Title,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold),
                12,
                Brushes.White)
            {
                MaxTextWidth = NodeWidth - 20,
                MaxLineCount = 1
            };
            context.DrawText(titleText, new Point(node.X + 10, node.Y + 28));

            var paramSummary = node.Parameters.Count == 0
                ? node.TypeKey
                : string.Join(", ", node.Parameters.Select(kv => $"{kv.Key}={kv.Value}"));
            var subText = new FormattedText(
                paramSummary,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                11,
                new SolidColorBrush(Color.Parse("#8B949E")))
            {
                MaxTextWidth = NodeWidth - 20,
                MaxLineCount = 1
            };
            context.DrawText(subText, new Point(node.X + 10, node.Y + 49));

            // Input/output port dots
            context.DrawEllipse(new SolidColorBrush(accent), null, new Point(node.X, node.Y + NodeHeight / 2), 4.5, 4.5);
            context.DrawEllipse(new SolidColorBrush(accent), null, new Point(node.X + NodeWidth, node.Y + NodeHeight / 2), 4.5, 4.5);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var graph = Graph;
        if (graph is null) return;

        var pt = e.GetPosition(this);
        for (var i = graph.Nodes.Count - 1; i >= 0; i--)
        {
            var node = graph.Nodes[i];
            var rect = new Rect(node.X, node.Y, NodeWidth, NodeHeight);
            if (rect.Contains(pt))
            {
                SelectedNode = node;
                _draggingNode = node;
                _dragOffset = new Point(pt.X - node.X, pt.Y - node.Y);
                e.Pointer.Capture(this);
                InvalidateVisual();
                return;
            }
        }

        SelectedNode = null;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_draggingNode is null) return;

        var pt = e.GetPosition(this);
        _draggingNode.X = Math.Max(8, pt.X - _dragOffset.X);
        _draggingNode.Y = Math.Max(8, pt.Y - _dragOffset.Y);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_draggingNode is not null)
        {
            _draggingNode = null;
            e.Pointer.Capture(null);
        }
    }

    private static Color GetKindColor(LogicNodeKind kind) => kind switch
    {
        LogicNodeKind.When => Color.Parse("#E5A93B"),
        LogicNodeKind.If => Color.Parse("#58A6FF"),
        LogicNodeKind.Do => Color.Parse("#3FB950"),
        _ => Color.Parse("#BC8CFF")
    };
}
