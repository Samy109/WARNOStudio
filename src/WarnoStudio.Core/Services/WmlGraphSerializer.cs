using System.Globalization;
using System.Text;
using WarnoStudio.Core.Models;

namespace WarnoStudio.Core.Services;

/// <summary>
/// Reads and writes the exact 'wmlgraph 1' format consumed by WarnoModLoader's graphs.dll.
/// </summary>
public static class WmlGraphSerializer
{
    public static string Write(LogicGraph graph)
    {
        var sb = new StringBuilder();
        sb.AppendLine("wmlgraph 1");
        sb.Append("name ").AppendLine(Quote(graph.Name));

        var idMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextId = 1;

        foreach (var node in graph.Nodes)
        {
            var numId = nextId++;
            if(!idMap.TryAdd(node.Id,numId)) throw new InvalidDataException("Duplicate node ID.");

            var typeId = node.TypeKey.StartsWith("hook:", StringComparison.OrdinalIgnoreCase)
                ? "event_" + node.TypeKey[5..]
                : node.TypeKey;

            sb.Append("node ")
              .Append(numId).Append(' ')
              .Append(typeId)
              .Append(string.Format(CultureInfo.InvariantCulture, " x={0:0} y={1:0}", node.X, node.Y));

            foreach (var (k, v) in node.Parameters)
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                sb.Append(' ').Append(k).Append('=').Append(Quote(v));
            }
            sb.AppendLine();
        }

        foreach (var edge in graph.Edges)
        {
            if (!idMap.TryGetValue(edge.FromNodeId, out var fromId) ||
                !idMap.TryGetValue(edge.ToNodeId, out var toId))
            {
                throw new InvalidDataException("Dangling graph link.");
            }

            var outPort = string.IsNullOrWhiteSpace(edge.FromPort) || edge.FromPort == "out" ? "then" : edge.FromPort;
            var inPort = string.IsNullOrWhiteSpace(edge.ToPort) || edge.ToPort == "in" ? "exec" : edge.ToPort;
            sb.Append("link ")
              .Append(fromId).Append(' ')
              .Append(outPort).Append(' ')
              .Append(toId).Append(' ')
              .AppendLine(inPort);
        }

        return sb.ToString();
    }

    public static LogicGraph Read(string content)
    {
        if (content.Length > 256_000)
        {
            throw new InvalidDataException("Graph file exceeds maximum safe size (256 KB).");
        }

        var graph = new LogicGraph { Enabled = true };
        var numToNodeId = new Dictionary<int, string>();
        var sawHeader = false;
        var links=new List<(int From,string Output,int To,string Input)>();

        foreach (var rawLine in content.Replace("\uFEFF", string.Empty).Split('\n'))
        {
            var words = SplitWords(rawLine);
            if (words.Count == 0 || words[0].StartsWith('#')) continue;

            if (!sawHeader)
            {
                if (words.Count != 2 || words[0] != "wmlgraph" || words[1] != "1")
                {
                    throw new InvalidDataException("Not a valid 'wmlgraph 1' file.");
                }
                sawHeader = true;
                continue;
            }

            switch (words[0])
            {
                case "name" when words.Count >= 2:
                    graph.Name = words[1];
                    break;

                case "node" when words.Count >= 3 && int.TryParse(words[1], out var numId):
                {
                    var typeId = words[2];
                    var node = new LogicNode
                    {
                        TypeKey = typeId.StartsWith("event_", StringComparison.OrdinalIgnoreCase)
                            ? "hook:" + typeId[6..]
                            : typeId,
                        Title = typeId.Replace('_', ' '),
                        Kind = GuessKind(typeId)
                    };

                    bool layoutX=false,layoutY=false;
                    for (var i = 3; i < words.Count; i++)
                    {
                        var eq = words[i].IndexOf('=');
                        if (eq <= 0) continue;
                        var k = words[i][..eq];
                        var v = words[i][(eq + 1)..];
                        if (!layoutX && k == "x" && double.TryParse(v, CultureInfo.InvariantCulture, out var x)) { node.X = x; layoutX=true; }
                        else if (!layoutY && k == "y" && double.TryParse(v, CultureInfo.InvariantCulture, out var y)) { node.Y = y; layoutY=true; }
                        else node.Parameters[k] = v;
                    }

                    graph.Nodes.Add(node);
                    if(!numToNodeId.TryAdd(numId,node.Id)) throw new InvalidDataException("Duplicate graph node ID.");
                    break;
                }

                case "link" when words.Count >= 5 &&
                                 int.TryParse(words[1], out var fromNum) &&
                                 int.TryParse(words[3], out var toNum):
                {
                    links.Add((fromNum,words[2],toNum,words[4]));
                    break;
                }
            }
        }

        if (!sawHeader)
        {
            throw new InvalidDataException("Missing 'wmlgraph 1' header.");
        }

        foreach(var link in links)
        {
            if(!numToNodeId.TryGetValue(link.From,out var from) || !numToNodeId.TryGetValue(link.To,out var to))
                throw new InvalidDataException("Dangling graph link.");
            graph.Edges.Add(new(){FromNodeId=from,ToNodeId=to,FromPort=link.Output,ToPort=link.Input});
        }
        return graph;
    }

    private static LogicNodeKind GuessKind(string typeId)
    {
        if (typeId.StartsWith("when_", StringComparison.OrdinalIgnoreCase) ||
            typeId.StartsWith("event_", StringComparison.OrdinalIgnoreCase)) return LogicNodeKind.When;
        if (typeId.StartsWith("if_", StringComparison.OrdinalIgnoreCase)) return LogicNodeKind.If;
        if (typeId.StartsWith("do_", StringComparison.OrdinalIgnoreCase)) return LogicNodeKind.Do;
        return LogicNodeKind.Value;
    }

    private static string Quote(string value)
    {
        var clean = value.Replace('\r', ' ').Replace('\n', ' ');
        if (!string.IsNullOrEmpty(clean) && !clean.Any(c => c is ' ' or '\t' or '"' or '\\'))
        {
            return clean;
        }
        return $"\"{clean.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
    }

    private static List<string> SplitWords(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        var any = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted && c == '\\' && i + 1 < line.Length)
            {
                sb.Append(line[++i]);
            }
            else if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (any || sb.Length > 0)
                {
                    list.Add(sb.ToString());
                    sb.Clear();
                    any = false;
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        if (any || sb.Length > 0) list.Add(sb.ToString());
        return list;
    }
}
