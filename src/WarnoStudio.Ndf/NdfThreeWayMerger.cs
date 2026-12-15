namespace WarnoStudio.Ndf;

public sealed record NdfMergeConflict(
    string ObjectName,
    string PropertyName,
    string WinningMod,
    string WinningValue,
    string LosingMod,
    string LosingValue);

public sealed record NdfThreeWayMergeResult(
    string MergedText,
    int MergedPropertyCount,
    IReadOnlyList<NdfMergeConflict> Conflicts);

/// <summary>
/// Property-level 3-way merger for WARNO NDF text files:
/// given a vanilla baseline and two modified versions (primary wins conflicts),
/// keeps all non-overlapping changes from both mods and reports exact property conflicts.
/// </summary>
public static class NdfThreeWayMerger
{
    public static NdfThreeWayMergeResult Merge(
        string vanillaText,
        string primaryModName,
        string primaryText,
        string secondaryModName,
        string secondaryText)
    {
        var baseDoc = NdfParser.Parse(vanillaText);
        var primaryDoc = NdfParser.Parse(primaryText);
        var secondaryDoc = NdfParser.Parse(secondaryText);

        var primaryChanges = ExtractScalarChanges(baseDoc, primaryDoc);
        var secondaryChanges = ExtractScalarChanges(baseDoc, secondaryDoc);

        var conflicts = new List<NdfMergeConflict>();
        var mergedText = primaryText;
        var appliedFromSecondary = 0;

        foreach (var ((objName, propName), secVal) in secondaryChanges)
        {
            if (primaryChanges.TryGetValue((objName, propName), out var priVal))
            {
                if (!string.Equals(priVal, secVal, StringComparison.Ordinal))
                {
                    conflicts.Add(new NdfMergeConflict(
                        objName,
                        propName,
                        primaryModName,
                        priVal,
                        secondaryModName,
                        secVal));
                }
                continue;
            }

            // Secondary changed a property that Primary left untouched -> apply cleanly onto Primary!
            var patch = NdfPatcher.ApplyOverride(mergedText, new Core.Models.NdfOverride
            {
                ObjectName = objName,
                PropertyPath = propName,
                NewValue = secVal,
                Enabled = true
            });

            if (patch.Edits.Count > 0)
            {
                mergedText = patch.PatchedText;
                appliedFromSecondary++;
            }
        }

        return new NdfThreeWayMergeResult(mergedText, primaryChanges.Count + appliedFromSecondary, conflicts);
    }

    private static Dictionary<(string ObjectName, string PropName), string> ExtractScalarChanges(
        NdfDocument baseline,
        NdfDocument modified)
    {
        var baseMap = IndexScalarProperties(baseline);
        var modMap = IndexScalarProperties(modified);
        var changes = new Dictionary<(string, string), string>();

        foreach (var (key, val) in modMap)
        {
            if (!baseMap.TryGetValue(key, out var orig) || !string.Equals(orig, val, StringComparison.Ordinal))
            {
                changes[key] = val;
            }
        }

        return changes;
    }

    private static Dictionary<(string ObjectName, string PropName), string> IndexScalarProperties(NdfDocument doc)
    {
        var map = new Dictionary<(string, string), string>();
        foreach (var obj in doc.Objects)
        {
            if (string.IsNullOrEmpty(obj.Name)) continue;
            CollectScalars(obj.Name, obj, map);
        }
        return map;
    }

    private static void CollectScalars(
        string objectName,
        NdfObject obj,
        Dictionary<(string, string), string> map)
    {
        foreach (var prop in obj.Properties)
        {
            switch (prop.Value)
            {
                case NdfPrimitiveValue prim:
                    map[(objectName, prop.Name)] = prim.Raw;
                    break;
                case NdfObjectValue nested:
                    CollectScalars(objectName, nested.Object, map);
                    break;
                case NdfListValue list:
                    foreach (var item in list.Items)
                    {
                        if (item is NdfObjectValue listObj)
                        {
                            CollectScalars(objectName, listObj.Object, map);
                        }
                    }
                    break;
            }
        }
    }
}
