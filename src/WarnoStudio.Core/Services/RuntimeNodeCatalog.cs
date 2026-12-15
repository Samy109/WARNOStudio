using WarnoStudio.Core.Models;

namespace WarnoStudio.Core.Services;

public sealed record RuntimeNodeDefinition(
    string TypeKey,
    string Title,
    string Category,
    LogicNodeKind Kind,
    string HelpText,
    bool IsPlainMode,
    string DefaultParamKey,
    string DefaultParamValue);

/// <summary>
/// Full plain-English node catalog for the WarnoModLoader runtime framework:
/// combines ready-made When / If / Do / Game Rule nodes with all 84 game hooks from events.tsv.
/// </summary>
public sealed class RuntimeNodeCatalog
{
    public IReadOnlyList<RuntimeNodeDefinition> AllNodes { get; }
    public IReadOnlyList<RuntimeNodeDefinition> PlainNodes => AllNodes.Where(n => n.IsPlainMode).ToList();
    public IReadOnlyList<string> Categories { get; }

    public RuntimeNodeCatalog(string? eventsTsvPath = null)
    {
        var nodes = new List<RuntimeNodeDefinition>();
        AddPlainNodes(nodes);

        var resolvedTsv = eventsTsvPath ?? Path.Combine(AppContext.BaseDirectory, "Assets", "wml", "events.tsv");
        if (File.Exists(resolvedTsv))
        {
            LoadEventHooksFromTsv(resolvedTsv, nodes);
        }

        AllNodes = nodes;
        Categories = nodes.Select(n => n.Category).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<LogicGraph> CreateStarterTemplates()
    {
        return
        [
            CreateTemplate(
                "No Early Air Strikes (Game Rule)",
                "Block air strike generators during the first 10 minutes of a match.",
                [
                    (LogicNodeKind.When, "hook:Brain_ProcessGenerator", "When a mission generator runs", 16, 26, "hook", "Brain_ProcessGenerator"),
                    (LogicNodeKind.If, "if_before_minute", "If match is before minute 10", 248, 26, "value", "10"),
                    (LogicNodeKind.Do, "do_block_decision", "Block this game decision", 248, 134, "return", "0")
                ]),
            CreateTemplate(
                "Abandon Broken Attacks (Mission Logic)",
                "Pull remaining units back to rally when average mission health drops below 40%.",
                [
                    (LogicNodeKind.When, "when_mission_running", "When a mission is running", 40, 80, "mission", "An attack"),
                    (LogicNodeKind.If, "if_health_below", "If units are badly hurt (< 40%)", 300, 80, "value", "40"),
                    (LogicNodeKind.Do, "do_retreat_rally", "Pull back and regroup", 560, 80, "order", "Reverse")
                ]),
            CreateTemplate(
                "Match Event Logger (Diagnostics)",
                "Log every simulation tick or unit event to WarnoModLoader's game log.",
                [
                    (LogicNodeKind.When, "hook:Engine_Init", "When match initializes", 40, 80, "hook", "Engine_Init"),
                    (LogicNodeKind.Do, "do_log_message", "Write message to game log", 320, 80, "message", "Match started with WARNO Studio runtime graph")
                ])
        ];
    }

    private static LogicGraph CreateTemplate(
        string name,
        string summary,
        (LogicNodeKind Kind, string TypeKey, string Title, double X, double Y, string ParamKey, string ParamVal)[] specs)
    {
        var graph = new LogicGraph { Name = name, Summary = summary, Enabled = true };
        string? prevId = null;
        foreach (var spec in specs)
        {
            var node = new LogicNode
            {
                Kind = spec.Kind,
                TypeKey = spec.TypeKey,
                Title = spec.Title,
                X = spec.X,
                Y = spec.Y,
                Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [spec.ParamKey] = spec.ParamVal
                }
            };
            graph.Nodes.Add(node);
            if (prevId is not null)
            {
                graph.Edges.Add(new LogicEdge { FromNodeId = prevId, FromPort = "out", ToNodeId = node.Id, ToPort = "in" });
            }
            prevId = node.Id;
        }
        return graph;
    }

    private static void AddPlainNodes(List<RuntimeNodeDefinition> nodes)
    {
        // 1. When (Triggers across the whole game)
        nodes.Add(new("when_match_starts", "When a match starts", "1. When", LogicNodeKind.When,
            "Fires once when a skirmish or single-player match begins.", true, "scope", "Match"));
        nodes.Add(new("when_every_tick", "Every game simulation tick", "1. When", LogicNodeKind.When,
            "Runs continuously during battle. Pair with a timing condition to throttle.", true, "intervalSec", "5"));
        nodes.Add(new("when_unit_spawns", "When a unit enters the field", "1. When", LogicNodeKind.When,
            "Runs whenever a unit is deployed or spawned in the match.", true, "filter", "Any"));
        nodes.Add(new("when_effect_applied", "When a combat effect applies", "1. When", LogicNodeKind.When,
            "Runs when buffs, suppression, damage modifiers, or tags apply to a unit.", true, "effect", "Any"));
        nodes.Add(new("when_mission_running", "When an AI mission is running", "1. When", LogicNodeKind.When,
            "Runs for active computer-player missions (attack, defence, recon, artillery).", true, "mission", "An attack"));

        // 2. If (Plain-English conditions)
        nodes.Add(new("if_after_minute", "If match is past minute", "2. If: Conditions", LogicNodeKind.If,
            "True once the match clock has passed the chosen minute.", true, "value", "10"));
        nodes.Add(new("if_before_minute", "If match is before minute", "2. If: Conditions", LogicNodeKind.If,
            "True while the match clock is still before the chosen minute.", true, "value", "10"));
        nodes.Add(new("if_health_below", "If unit/mission health is under %", "2. If: Conditions", LogicNodeKind.If,
            "True when average health drops below your threshold.", true, "value", "40"));
        nodes.Add(new("if_enemies_near", "If more than # enemies are nearby", "2. If: Conditions", LogicNodeKind.If,
            "True when visible enemy units nearby exceed your number.", true, "value", "5"));
        nodes.Add(new("if_chance", "If a random % chance succeeds", "2. If: Conditions", LogicNodeKind.If,
            "Rolls a 1–100 chance so behavior stays varied.", true, "value", "50"));
        nodes.Add(new("if_variable_compare", "If saved memory variable compares", "2. If: Conditions", LogicNodeKind.If,
            "Compare a stored graph variable against a number.", true, "variable", "counter > 0"));

        // 3. Do (Actions across the loader framework)
        nodes.Add(new("do_block_decision", "Block / skip this game decision", "3. Do: Actions", LogicNodeKind.Do,
            "Prevents the hooked game action from running (e.g. gate a generator or event).", true, "return", "0"));
        nodes.Add(new("do_modify_number", "Change the hooked value", "3. Do: Actions", LogicNodeKind.Do,
            "Override or scale a numeric decision output in the hook.", true, "multiplier", "1.25"));
        nodes.Add(new("do_issue_order", "Give units a tactical order", "3. Do: Actions", LogicNodeKind.Do,
            "Orders matched units: MoveAndAttack, Reverse, SmartMove, ShootDefensiveSmoke, Stop.", true, "order", "SmartMoveAndAttack"));
        nodes.Add(new("do_retreat_rally", "Pull back and regroup", "3. Do: Actions", LogicNodeKind.Do,
            "Abandons a failing push and pulls surviving units back.", true, "order", "Reverse"));
        nodes.Add(new("do_set_variable", "Save value to memory variable", "3. Do: Actions", LogicNodeKind.Do,
            "Store a number or flag across ticks in this match.", true, "variable", "counter = 1"));
        nodes.Add(new("do_log_message", "Write message to game log", "3. Do: Actions", LogicNodeKind.Do,
            "Writes a line to WARNO's WarnoModLoader log for debugging.", true, "message", "Rule triggered"));

        // 4. Game Rules
        nodes.Add(new("rule_mission_count", "Change how many missions are spawned", "4. Game Rules", LogicNodeKind.Value,
            "Scale or cap the number of active missions per generator.", true, "delta", "+1"));
        nodes.Add(new("rule_unit_effect", "Modify unit combat effect strength", "4. Game Rules", LogicNodeKind.Value,
            "Adjust suppression, speed, armor, vision, or experience bonus effects.", true, "effect", "BonusExperienceLevel"));
    }

    private static void LoadEventHooksFromTsv(string path, List<RuntimeNodeDefinition> nodes)
    {
        foreach (var rawLine in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(rawLine) || rawLine.StartsWith('#')) continue;
            var cols = rawLine.Split('\t');
            if (cols.Length < 2) continue;

            var hookName = cols[0].Trim();
            var group = cols[1].Trim();
            var help = cols.Length >= 8 ? cols[7].Trim() : $"Fires when game hook '{hookName}' executes.";
            var category = $"Hook: {(string.IsNullOrEmpty(group) ? "General" : group)}";

            nodes.Add(new RuntimeNodeDefinition(
                TypeKey: $"hook:{hookName}",
                Title: hookName.Replace('_', ' '),
                Category: category,
                Kind: LogicNodeKind.When,
                HelpText: help,
                IsPlainMode: false,
                DefaultParamKey: "hook",
                DefaultParamValue: hookName));
        }
    }
}
