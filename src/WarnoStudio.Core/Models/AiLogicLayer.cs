namespace WarnoStudio.Core.Models;

/// <summary>
/// Layer 4: Optional single-player runtime node graphs (When / If / Do) executed via WarnoModLoader.
/// </summary>
public sealed class AiLogicLayer
{
    public bool Enabled { get; set; }
    public List<LogicGraph> Graphs { get; set; } = [];
}

public sealed class LogicGraph
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New AI Rule";
    public string Summary { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public List<LogicNode> Nodes { get; set; } = [];
    public List<LogicEdge> Edges { get; set; } = [];
}

public enum LogicNodeKind
{
    When,
    If,
    Do,
    Value
}

public sealed class LogicNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public LogicNodeKind Kind { get; set; }
    public string TypeKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LogicEdge
{
    public string FromNodeId { get; set; } = string.Empty;
    public string FromPort { get; set; } = "out";
    public string ToNodeId { get; set; } = string.Empty;
    public string ToPort { get; set; } = "in";
}
