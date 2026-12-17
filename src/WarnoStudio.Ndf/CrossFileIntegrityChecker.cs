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
/// Integrity checks for a ModProject.
/// <see cref="Check"/> validates the project's own rules, overrides, lists and GUIDs (no game files needed).
/// <see cref="CheckReferences"/> works across NDF files: every <c>~/Name</c> and <c>$/Path/Name</c> reference that
/// a build introduces must resolve to a name defined in one of the scanned files.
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

            if (!double.IsFinite(rule.Value))
                issues.Add(new(IntegritySeverity.Error,rule.Name,"Non-finite value."));
            if(rule.TargetFilter.Trim().StartsWith("List:",StringComparison.OrdinalIgnoreCase))
            {
                var name=rule.TargetFilter.Trim()[5..].Trim();
                if(project.Data.ManualLists.Count(l=>l.Name.Equals(name,StringComparison.OrdinalIgnoreCase) &&
                    WarnoRulePresets.Canonical(l.RelativeNdfPath).Equals(WarnoRulePresets.Canonical(rule.RelativeNdfPath),StringComparison.OrdinalIgnoreCase)
                    && l.ObjectNames.Count>0)!=1)
                    issues.Add(new(IntegritySeverity.Error,rule.Name,"List is missing, empty or ambiguous."));
            }
            if (rule.Operation == RuleOperation.Multiply && rule.Value <= 0)
                issues.Add(new IntegrityIssue(IntegritySeverity.Warning, rule.Name, $"Multiply by {rule.Value} will zero or invert values."));
        }

        foreach(var op in project.Data.AdditiveOperations.Where(a=>a.Enabled && a.Kind==AdditiveOperationKind.CloneObjectFromTemplate))
        {
            if(!Guid.TryParse(op.GeneratedGuid,out var id) || !seenGuids.TryAdd(id.ToString("D"),op.NewObjectName))
                issues.Add(new(IntegritySeverity.Error,op.NewObjectName,"Invalid or duplicate clone GUID."));
        }

        foreach (var ov in project.Data.NdfOverrides.Where(o => o.Enabled))
        {
            if (string.IsNullOrWhiteSpace(ov.ObjectName) || string.IsNullOrWhiteSpace(ov.PropertyPath))
            {
                issues.Add(new IntegrityIssue(IntegritySeverity.Error, ov.RelativeNdfPath, "Override is missing ObjectName or PropertyPath."));
                continue;
            }

            if(!ov.PropertyPath.Split('.').Last().Equals("DescriptorId",StringComparison.OrdinalIgnoreCase)) continue;
            foreach (Match m in GuidTokenRegex().Matches(ov.NewValue))
            {
                var guid = m.Groups[1].Value;
                if (seenGuids.TryGetValue(guid, out var firstOwner) && firstOwner!=ov.ObjectName)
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
                "Project checks passed (rules, overrides, lists, GUIDs). References across NDF files are checked when you build."));
        }

        return issues;
    }

    /// <summary>Names an NDF file defines: <c>Name is ...</c>, <c>export Name is ...</c>, <c>template Name</c>.</summary>
    public static IEnumerable<string> DefinedNames(string ndfText)
    {
        var tokens = new NdfTokenizer(ndfText).Tokenize();
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind != NdfTokenKind.Identifier) continue;
            var next = tokens[i + 1];
            if (next.Kind == NdfTokenKind.Identifier && next.Text == "is" && IsName(t.Text))
                yield return t.Text;
            else if (t.Text == "template" && next.Kind == NdfTokenKind.Identifier && IsName(next.Text))
                yield return next.Text;
        }
    }

    /// <summary>Every <c>~/</c> and <c>$/</c> reference in an NDF file, with the name it resolves to (its last segment).</summary>
    public static IEnumerable<(string Reference, string Name, int Line)> References(string ndfText)
    {
        foreach (var t in new NdfTokenizer(ndfText).Tokenize())
        {
            if (t.Kind != NdfTokenKind.Identifier || t.Text.Length < 3 || t.Text[1] != '/' || t.Text[0] is not ('~' or '$')) continue;
            var name = t.Text[(t.Text.LastIndexOf('/') + 1)..];
            if (IsName(name)) yield return (t.Text, name, t.Line);
        }
    }

    /// <summary>
    /// Checks that references added by a build resolve. Only references that are new in a file (not already in its
    /// original version) are checked, so vanilla content never produces noise.
    /// </summary>
    /// <param name="changedFiles">Each changed file's path, original text (empty when the file is new) and final text.</param>
    /// <param name="definedNames">Every name defined in the files the game will load (vanilla and mod, after changes).</param>
    public static IReadOnlyList<IntegrityIssue> CheckReferences(
        IEnumerable<(string Path, string OriginalText, string FinalText)> changedFiles,
        IReadOnlySet<string> definedNames)
    {
        var issues = new List<IntegrityIssue>();
        foreach (var (path, original, final) in changedFiles)
        {
            var before = original.Length == 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : References(original).Select(r => r.Reference).ToHashSet(StringComparer.Ordinal);
            foreach (var group in References(final).Where(r => !before.Contains(r.Reference) && !definedNames.Contains(r.Name))
                         .GroupBy(r => r.Reference))
            {
                issues.Add(new IntegrityIssue(IntegritySeverity.Error, path,
                    $"Reference {group.Key} (line {group.First().Line}) does not resolve: nothing defines '{group.First().Name}'."));
            }
        }
        return issues;
    }

    private static bool IsName(string s) =>
        s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.All(c => char.IsLetterOrDigit(c) || c == '_');
}
