using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WarnoStudio.Core.Models;

namespace WarnoStudio.Ndf;

public sealed record NdfPatchResult(
    string PatchedText,
    IReadOnlyList<RuleEditPreview> Edits);

/// <summary>
/// Format-preserving, line-based patcher that applies BalanceRules and NdfOverrides directly
/// to real WARNO NDF source text without disturbing surrounding formatting or comments.
/// </summary>
public static partial class NdfPatcher
{
    [GeneratedRegex(@"^\s*(?:(?:export|private)\s+)?([A-Za-z0-9_]+)\s+is\s+([A-Za-z0-9_]+)", RegexOptions.Compiled)]
    private static partial Regex TopLevelObjectHeaderRegex();

    [GeneratedRegex(@"^(\s*)([A-Za-z0-9_]+)(\s*=\s*)(.+?)(\s*(?://.*)?)$", RegexOptions.Compiled)]
    private static partial Regex PropertyAssignmentRegex();

    [GeneratedRegex(@"^(-?\d+(?:\.\d+)?)(.*)$", RegexOptions.Compiled)]
    private static partial Regex LeadingNumberRegex();

    public static NdfPatchResult ApplyRule(
        string ndfText,
        BalanceRule rule,
        IReadOnlyList<ManualObjectList>? manualLists = null)
    {
        if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.PropertyPath))
        {
            return new NdfPatchResult(ndfText, []);
        }

        // Support dotted paths like ModulesDescriptors[*].MaxSpeed -> leaf property name "MaxSpeed"
        var targetProp = rule.PropertyPath.Split('.').Last().Trim();
        var filter = rule.TargetFilter.Trim();
        HashSet<string>? explicitObjectNames = null;

        if (filter.StartsWith("List:", StringComparison.OrdinalIgnoreCase) && manualLists is not null)
        {
            var listName = filter[5..].Trim();
            var matchList = manualLists.FirstOrDefault(l => l.Name.Equals(listName, StringComparison.OrdinalIgnoreCase));
            explicitObjectNames = matchList is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(matchList.ObjectNames, StringComparer.OrdinalIgnoreCase);
        }
        else if (filter.StartsWith("Tag:", StringComparison.OrdinalIgnoreCase))
        {
            filter = filter[4..].Trim();
        }

        var lines = SplitLines(ndfText, out var newline);
        var edits = new List<RuleEditPreview>();

        var blocks = FindTopLevelBlocks(lines);
        foreach (var block in blocks)
        {
            if (explicitObjectNames is not null)
            {
                if (!explicitObjectNames.Contains(block.ObjectName)) continue;
            }
            else if (!MatchesFilter(lines, block, filter))
            {
                continue;
            }

            for (var i = block.StartLine; i <= block.EndLine; i++)
            {
                var match = PropertyAssignmentRegex().Match(lines[i]);
                if (!match.Success) continue;

                var propName = match.Groups[2].Value;
                if (!propName.Equals(targetProp, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rawValue = match.Groups[4].Value.Trim();
                var trailingComma = rawValue.EndsWith(',');
                var cleanValue = trailingComma ? rawValue[..^1].TrimEnd() : rawValue;

                if (!TryComputeNumericUpdate(cleanValue, rule.Operation, rule.Value, out var updatedValue))
                {
                    continue;
                }

                if (string.Equals(cleanValue, updatedValue, StringComparison.Ordinal))
                {
                    continue;
                }

                var suffixComma = trailingComma ? "," : string.Empty;
                lines[i] = $"{match.Groups[1].Value}{propName}{match.Groups[3].Value}{updatedValue}{suffixComma}{match.Groups[5].Value}";
                edits.Add(new RuleEditPreview(
                    rule.Name,
                    rule.RelativeNdfPath,
                    block.ObjectName,
                    propName,
                    cleanValue,
                    updatedValue,
                    i + 1));
            }
        }

        return new NdfPatchResult(string.Join(newline, lines), edits);
    }

    public static NdfPatchResult ApplyOverride(string ndfText, NdfOverride ov)
    {
        if (!ov.Enabled ||
            string.IsNullOrWhiteSpace(ov.ObjectName) ||
            string.IsNullOrWhiteSpace(ov.PropertyPath) ||
            string.IsNullOrWhiteSpace(ov.NewValue))
        {
            return new NdfPatchResult(ndfText, []);
        }

        var targetProp = ov.PropertyPath.Split('.').Last().Trim();
        var lines = SplitLines(ndfText, out var newline);
        var edits = new List<RuleEditPreview>();

        var blocks = FindTopLevelBlocks(lines);
        foreach (var block in blocks)
        {
            if (!block.ObjectName.Equals(ov.ObjectName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            for (var i = block.StartLine; i <= block.EndLine; i++)
            {
                var match = PropertyAssignmentRegex().Match(lines[i]);
                if (!match.Success) continue;

                var propName = match.Groups[2].Value;
                if (!propName.Equals(targetProp, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rawValue = match.Groups[4].Value.Trim();
                var trailingComma = rawValue.EndsWith(',');
                var cleanValue = trailingComma ? rawValue[..^1].TrimEnd() : rawValue;
                var newVal = ov.NewValue.Trim();

                var suffixComma = trailingComma ? "," : string.Empty;
                lines[i] = $"{match.Groups[1].Value}{propName}{match.Groups[3].Value}{newVal}{suffixComma}{match.Groups[5].Value}";
                edits.Add(new RuleEditPreview(
                    $"Override: {ov.ObjectName}",
                    ov.RelativeNdfPath,
                    block.ObjectName,
                    propName,
                    cleanValue,
                    newVal,
                    i + 1));
            }
        }

        return new NdfPatchResult(string.Join(newline, lines), edits);
    }

    /// <summary>
    /// Applies a declarative AdditiveOperation (CloneObjectFromTemplate, AddPropertyToObject, or AppendListElement)
    /// directly onto WARNO NDF source text while preserving original formatting.
    /// </summary>
    public static NdfPatchResult ApplyAdditive(string ndfText, AdditiveOperation op)
    {
        if (!op.Enabled) return new NdfPatchResult(ndfText, []);

        var lines = SplitLines(ndfText, out var newline).ToList();
        var blocks = FindTopLevelBlocks(lines.ToArray());
        var edits = new List<RuleEditPreview>();

        switch (op.Kind)
        {
            case AdditiveOperationKind.CloneObjectFromTemplate:
            {
                if (string.IsNullOrWhiteSpace(op.TargetOrTemplateObject) || string.IsNullOrWhiteSpace(op.NewObjectName))
                    return new NdfPatchResult(ndfText, []);

                if (blocks.Any(b => b.ObjectName.Equals(op.NewObjectName.Trim(), StringComparison.OrdinalIgnoreCase)))
                    return new NdfPatchResult(ndfText, []); // Avoid duplicate name collision

                var srcBlock = blocks.FirstOrDefault(b =>
                    b.ObjectName.Equals(op.TargetOrTemplateObject.Trim(), StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(srcBlock.ObjectName))
                    return new NdfPatchResult(ndfText, []);

                var cloned = new List<string>();
                var newGuid = string.IsNullOrWhiteSpace(op.GeneratedGuid) ? Guid.NewGuid().ToString("D") : op.GeneratedGuid;

                for (var i = srcBlock.StartLine; i <= srcBlock.EndLine; i++)
                {
                    var line = lines[i];
                    if (i == srcBlock.StartLine)
                    {
                        line = line.Replace(srcBlock.ObjectName, op.NewObjectName.Trim(), StringComparison.OrdinalIgnoreCase);
                    }
                    else if (line.Contains("DescriptorId", StringComparison.OrdinalIgnoreCase) && line.Contains("GUID:{", StringComparison.OrdinalIgnoreCase))
                    {
                        line = Regex.Replace(line, @"GUID:\{[0-9a-fA-F\-]{36}\}", $"GUID:{{{newGuid}}}");
                    }
                    cloned.Add(line);
                }

                lines.Add(string.Empty);
                lines.AddRange(cloned);
                edits.Add(new RuleEditPreview(
                    $"Clone {op.NewObjectName}",
                    op.RelativeNdfPath,
                    op.NewObjectName.Trim(),
                    "Object",
                    $"Template: {srcBlock.ObjectName}",
                    $"Cloned (+GUID:{{{newGuid}}})",
                    lines.Count));
                break;
            }

            case AdditiveOperationKind.AddPropertyToObject:
            {
                if (string.IsNullOrWhiteSpace(op.TargetOrTemplateObject) ||
                    string.IsNullOrWhiteSpace(op.PropertyName) ||
                    string.IsNullOrWhiteSpace(op.ValueOrElement))
                    return new NdfPatchResult(ndfText, []);

                var targetBlock = blocks.FirstOrDefault(b =>
                    b.ObjectName.Equals(op.TargetOrTemplateObject.Trim(), StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(targetBlock.ObjectName))
                    return new NdfPatchResult(ndfText, []);

                var insertLine = $"    {op.PropertyName.Trim()} = {op.ValueOrElement.Trim()}";
                lines.Insert(targetBlock.EndLine, insertLine);
                edits.Add(new RuleEditPreview(
                    $"Add Property: {op.PropertyName}",
                    op.RelativeNdfPath,
                    targetBlock.ObjectName,
                    op.PropertyName.Trim(),
                    "(none)",
                    op.ValueOrElement.Trim(),
                    targetBlock.EndLine + 1));
                break;
            }

            case AdditiveOperationKind.AppendListElement:
            {
                if (string.IsNullOrWhiteSpace(op.TargetOrTemplateObject) ||
                    string.IsNullOrWhiteSpace(op.PropertyName) ||
                    string.IsNullOrWhiteSpace(op.ValueOrElement))
                    return new NdfPatchResult(ndfText, []);

                var targetBlock = blocks.FirstOrDefault(b =>
                    b.ObjectName.Equals(op.TargetOrTemplateObject.Trim(), StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(targetBlock.ObjectName))
                    return new NdfPatchResult(ndfText, []);

                for (var i = targetBlock.StartLine; i <= targetBlock.EndLine; i++)
                {
                    if (!lines[i].Contains(op.PropertyName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                        !lines[i].Contains('='))
                        continue;

                    // Locate closing ']' of this list property
                    for (var j = i; j <= targetBlock.EndLine; j++)
                    {
                        var closeIdx = lines[j].IndexOf(']');
                        if (closeIdx < 0) continue;

                        if (j == i)
                        {
                            // Single-line list e.g. TagSet = [ 'Tank', 'NATO' ]
                            var before = lines[j][..closeIdx].TrimEnd();
                            var sep = before.EndsWith('[') ? " " : ", ";
                            lines[j] = $"{before}{sep}{op.ValueOrElement.Trim()} {lines[j][closeIdx..]}";
                        }
                        else
                        {
                            // Multi-line list: ensure previous non-empty item has trailing comma, then insert before ']'
                            var prev = j - 1;
                            while (prev > i && string.IsNullOrWhiteSpace(lines[prev])) prev--;
                            if (prev > i && !lines[prev].TrimEnd().EndsWith(',') && !lines[prev].TrimEnd().EndsWith('['))
                            {
                                lines[prev] = lines[prev].TrimEnd() + ",";
                            }
                            var indent = new string(' ', Math.Max(4, lines[j].TakeWhile(char.IsWhiteSpace).Count() + 4));
                            lines.Insert(j, $"{indent}{op.ValueOrElement.Trim()}");
                        }

                        edits.Add(new RuleEditPreview(
                            $"Append to {op.PropertyName}",
                            op.RelativeNdfPath,
                            targetBlock.ObjectName,
                            op.PropertyName.Trim(),
                            "[...]",
                            $"+ {op.ValueOrElement.Trim()}",
                            j + 1));
                        return new NdfPatchResult(string.Join(newline, lines), edits);
                    }
                }
                break;
            }
        }

        return new NdfPatchResult(string.Join(newline, lines), edits);
    }

    private static bool TryComputeNumericUpdate(
        string valueText,
        RuleOperation operation,
        double operand,
        out string updated)
    {
        updated = valueText;

        var numMatch = LeadingNumberRegex().Match(valueText);
        if (!numMatch.Success)
        {
            return false;
        }

        var numPart = numMatch.Groups[1].Value;
        var unitSuffix = numMatch.Groups[2].Value; // e.g. " * Metre" or ""
        if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var current))
        {
            return false;
        }

        var isInteger = !numPart.Contains('.');
        var next = operation switch
        {
            RuleOperation.Multiply => current * operand,
            RuleOperation.Add => current + operand,
            RuleOperation.PercentChange => current * (1.0 + operand / 100.0),
            RuleOperation.Set => operand,
            _ => current
        };

        var formatted = isInteger
            ? Math.Round(next).ToString("0", CultureInfo.InvariantCulture)
            : Math.Round(next, 3).ToString("0.###", CultureInfo.InvariantCulture);

        updated = formatted + unitSuffix;
        return true;
    }

    private readonly record struct ObjectBlock(string ObjectName, int StartLine, int EndLine);

    private static List<ObjectBlock> FindTopLevelBlocks(string[] lines)
    {
        var blocks = new List<ObjectBlock>();
        string? currentName = null;
        var startLine = -1;
        var depth = 0;
        var seenOpenParen = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (currentName is null)
            {
                var header = TopLevelObjectHeaderRegex().Match(line);
                if (!header.Success) continue;

                currentName = header.Groups[1].Value;
                startLine = i;
                depth = 0;
                seenOpenParen = false;
            }

            foreach (var ch in line)
            {
                if (ch == '(')
                {
                    depth++;
                    seenOpenParen = true;
                }
                else if (ch == ')')
                {
                    depth--;
                }
            }

            if (seenOpenParen && depth <= 0)
            {
                blocks.Add(new ObjectBlock(currentName, startLine, i));
                currentName = null;
            }
        }

        if (currentName is not null)
        {
            blocks.Add(new ObjectBlock(currentName, startLine, lines.Length - 1));
        }

        return blocks;
    }

    private static bool MatchesFilter(string[] lines, ObjectBlock block, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter) ||
            filter.Equals("All", StringComparison.OrdinalIgnoreCase) ||
            filter.Equals("All Units", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (block.ObjectName.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        for (var i = block.StartLine; i <= block.EndLine; i++)
        {
            if (lines[i].Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] SplitLines(string text, out string newline)
    {
        newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return text.Split(["\r\n", "\n"], StringSplitOptions.None);
    }
}
