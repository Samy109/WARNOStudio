using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using WarnoStudio.Core.Models;

namespace WarnoStudio.App.Views;

/// <summary>
/// Interactive 2D visual node-graph canvas with drag-and-drop node positioning,
/// interactive port-to-port bezier wire creation, right-click unwiring, and click selection.
/// </summary>
public sealed class NodeCanvasControl : Control
{
    private const double NodeWidth = 196;
    private const double NodeHeight = 76;
    private const double PortHitRadius = 13;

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
    private LogicNode? _wiringFromNode;
    private Point _wireCursorPos;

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

        var gridPen = new Pen(new SolidColorBrush(Color.Parse("#1A222D")), 1);
        for (double x = 0; x < bounds.Width; x += 28)
            context.DrawLine(gridPen, new Point(x, 0), new Point(x, bounds.Height));
        for (double y = 0; y < bounds.Height; y += 28)
            context.DrawLine(gridPen, new Point(0, y), new Point(bounds.Width, y));

        var graph = Graph;
        if (graph is null || graph.Nodes.Count == 0)
        {
            var hint = new FormattedText(
                "Use Easy Builder or '+ Wire' from the catalog. Drag nodes to move; drag from a right port dot to wire; right-click a node to unwire.",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                Typeface.Default,
                12,
                new SolidColorBrush(Color.Parse("#8B949E")))
            {
                MaxTextWidth = Math.Max(100, bounds.Width - 48)
            };
            context.DrawText(hint, new Point(20, 20));
            return;
        }

        var nodeById = graph.Nodes.ToDictionary(n => n.Id);

        // Draw committed bezier wires
        var wirePen = new Pen(new SolidColorBrush(Color.Parse("#E5A93B")), 2.2);
        foreach (var edge in graph.Edges)
        {
            if (!nodeById.TryGetValue(edge.FromNodeId, out var from) ||
                !nodeById.TryGetValue(edge.ToNodeId, out var to))
            {
                continue;
            }

            DrawBezierWire(context, wirePen, GetOutputPort(from), GetInputPort(to));
        }

        // Draw live drag-in-progress preview wire
        if (_wiringFromNode is not null)
        {
            var previewPen = new Pen(new SolidColorBrush(Color.Parse("#58A6FF")), 2.4, DashStyle.Dash);
            DrawBezierWire(context, previewPen, GetOutputPort(_wiringFromNode), _wireCursorPos);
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

            // Input (left) and Output (right) port circles
            var portStroke = new Pen(Brushes.White, 1.2);
            context.DrawEllipse(new SolidColorBrush(accent), portStroke, GetInputPort(node), 5.5, 5.5);
            context.DrawEllipse(new SolidColorBrush(accent), portStroke, GetOutputPort(node), 5.5, 5.5);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var graph = Graph;
        if (graph is null) return;

        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        // Right-click a node to clear its outgoing wires
        if (props.IsRightButtonPressed)
        {
            for (var i = graph.Nodes.Count - 1; i >= 0; i--)
            {
                var node = graph.Nodes[i];
                if (new Rect(node.X, node.Y, NodeWidth, NodeHeight).Contains(pt))
                {
                    graph.Edges.RemoveAll(edge => edge.FromNodeId == node.Id);
                    InvalidateVisual();
                    return;
                }
            }
            return;
        }

        // 1. Check output ports first so dragging from a right port starts interactive wire creation!
        for (var i = graph.Nodes.Count - 1; i >= 0; i--)
        {
            var node = graph.Nodes[i];
            if (Distance(pt, GetOutputPort(node)) <= PortHitRadius)
            {
                SelectedNode = node;
                _wiringFromNode = node;
                _wireCursorPos = pt;
                e.Pointer.Capture(this);
                InvalidateVisual();
                return;
            }
        }

        // 2. Otherwise drag the node card itself
        for (var i = graph.Nodes.Count - 1; i >= 0; i--)
        {
            var node = graph.Nodes[i];
            if (new Rect(node.X, node.Y, NodeWidth, NodeHeight).Contains(pt))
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
        var pt = e.GetPosition(this);

        if (_wiringFromNode is not null)
        {
            _wireCursorPos = pt;
            InvalidateVisual();
            return;
        }

        if (_draggingNode is not null)
        {
            _draggingNode.X = Math.Max(8, pt.X - _dragOffset.X);
            _draggingNode.Y = Math.Max(8, pt.Y - _dragOffset.Y);
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var pt = e.GetPosition(this);

        if (_wiringFromNode is not null && Graph is not null)
        {
            var source = _wiringFromNode;
            _wiringFromNode = null;
            e.Pointer.Capture(null);

            // Connect to any target node whose body or input port contains the drop point
            for (var i = Graph.Nodes.Count - 1; i >= 0; i--)
            {
                var target = Graph.Nodes[i];
                if (target.Id == source.Id) continue;

                var hitInput = Distance(pt, GetInputPort(target)) <= PortHitRadius + 6 ||
                               new Rect(target.X, target.Y, NodeWidth, NodeHeight).Contains(pt);
                if (!hitInput) continue;

                var exists = Graph.Edges.Any(edge => edge.FromNodeId == source.Id && edge.ToNodeId == target.Id);
                if (!exists)
                {
                    Graph.Edges.Add(new LogicEdge
                    {
                        FromNodeId = source.Id,
                        FromPort = "then",
                        ToNodeId = target.Id,
                        ToPort = "exec"
                    });
                }
                break;
            }

            InvalidateVisual();
            return;
        }

        if (_draggingNode is not null)
        {
            _draggingNode = null;
            e.Pointer.Capture(null);
        }
    }

    private static Point GetInputPort(LogicNode n) => new(n.X, n.Y + NodeHeight / 2);
    private static Point GetOutputPort(LogicNode n) => new(n.X + NodeWidth, n.Y + NodeHeight / 2);

    private static double Distance(Point a, Point b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    private static void DrawBezierWire(DrawingContext context, Pen pen, Point start, Point end)
    {
        var dx = Math.Max(48, Math.Abs(end.X - start.X) * 0.5);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(start, false);
            ctx.CubicBezierTo(new Point(start.X + dx, start.Y), new Point(end.X - dx, end.Y), end);
        }
        context.DrawGeometry(null, pen, geo);
    }

    private static Color GetKindColor(LogicNodeKind kind) => kind switch
    {
        LogicNodeKind.When => Color.Parse("#E5A93B"),
        LogicNodeKind.If => Color.Parse("#58A6FF"),
        LogicNodeKind.Do => Color.Parse("#3FB950"),
        _ => Color.Parse("#BC8CFF")
    };
}
