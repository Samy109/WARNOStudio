using System.Text.RegularExpressions;
using WarnoStudio.Core.Models;

namespace WarnoStudio.Ndf;

public enum IntegritySeverity
{
    Ok,
    Warning,
    Error
}

public sealed record IntegrityIssue(
    IntegritySeverity Severity,
    string Scope,
    string Message);

/// <summary>
/// Cross-system integrity checker for a ModProject's NDF overrides, rules, and GUID references.
/// </summary>
public static partial class CrossFileIntegrityChecker
{
    [GeneratedRegex(@"GUID:\{([0-9a-fA-F\-]{36})\}", RegexOptions.Compiled)]
    private static partial Regex GuidTokenRegex();

    public static IReadOnlyList<IntegrityIssue> Check(ModProject project)
    {
        var issues = new List<IntegrityIssue>();
        var seenGuids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in project.Data.SimpleRules.Where(r => r.Enabled))
        {
            if (string.IsNullOrWhiteSpace(rule.RelativeNdfPath))
                issues.Add(new IntegrityIssue(IntegritySeverity.Error, rule.Name, "Rule has no target NDF file path."));

            if (string.IsNullOrWhiteSpace(rule.PropertyPath))
                issues.Add(new IntegrityIssue(IntegritySeverity.Error, rule.Name, "Rule has no target Property Name."));

            if (rule.Operation == RuleOperation.Multiply && rule.Value <= 0)
                issues.Add(new IntegrityIssue(IntegritySeverity.Warning, rule.Name, $"Multiply by {rule.Value} will zero or invert values."));
        }

        foreach (var ov in project.Data.NdfOverrides.Where(o => o.Enabled))
        {
            if (string.IsNullOrWhiteSpace(ov.ObjectName) || string.IsNullOrWhiteSpace(ov.PropertyPath))
            {
                issues.Add(new IntegrityIssue(IntegritySeverity.Error, ov.RelativeNdfPath, "Override is missing ObjectName or PropertyPath."));
                continue;
            }

            foreach (Match m in GuidTokenRegex().Matches(ov.NewValue))
            {
                var guid = m.Groups[1].Value;
                if (seenGuids.TryGetValue(guid, out var firstOwner))
                {
                    issues.Add(new IntegrityIssue(
                        IntegritySeverity.Error,
                        ov.ObjectName,
                        $"Duplicate GUID {{{guid}}} shared with '{firstOwner}'."));
                }
                else
                {
                    seenGuids[guid] = $"{ov.ObjectName}.{ov.PropertyPath}";
                }
            }
        }

        if (issues.Count == 0)
        {
            issues.Add(new IntegrityIssue(
                IntegritySeverity.Ok,
                project.Name,
                "All enabled balance rules, NDF overrides, and GUID references passed integrity checks."));
        }

        return issues;
    }
}
