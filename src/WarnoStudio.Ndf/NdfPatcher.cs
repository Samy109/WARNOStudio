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

    public static NdfPatchResult ApplyRule(string ndfText, BalanceRule rule)
    {
        if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.PropertyPath))
        {
            return new NdfPatchResult(ndfText, []);
        }

        // Support dotted paths like ModulesDescriptors[*].MaxSpeed -> leaf property name "MaxSpeed"
        var targetProp = rule.PropertyPath.Split('.').Last().Trim();
        var filter = rule.TargetFilter.Trim();
        if (filter.StartsWith("Tag:", StringComparison.OrdinalIgnoreCase))
        {
            filter = filter[4..].Trim();
        }

        var lines = SplitLines(ndfText, out var newline);
        var edits = new List<RuleEditPreview>();

        var blocks = FindTopLevelBlocks(lines);
        foreach (var block in blocks)
        {
            if (!MatchesFilter(lines, block, filter))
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
