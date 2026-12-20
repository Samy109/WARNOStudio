namespace WarnoStudio.Ndf;

/// <summary>
/// What a mod changed inside one object, learned from its compiled data: a field maps to null when its whole value
/// changed, or to a nested node when only parts of a nested object (or of same-length list items) changed.
/// </summary>
public sealed class NdfChangeNode
{
    public Dictionary<string, NdfChangeNode?> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<int, NdfChangeNode?> Items { get; } = [];
    public bool IsEmpty => Fields.Count == 0 && Items.Count == 0;
}

/// <summary>Every object a mod changed, by export name; unnamed objects by class (only when the class is unambiguous).</summary>
public sealed class NdfModChangeSet
{
    public Dictionary<string, NdfChangeNode> Named { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AddedNamed { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, NdfChangeNode> UnnamedByClass { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Classes with several unnamed objects, some changed by the mod: matched by their text instead.</summary>
    public HashSet<string> AmbiguousUnnamedClasses { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int ObjectCount => Named.Count + AddedNamed.Count + UnnamedByClass.Count;
}

public sealed record NdfTransplantResult(string Text, int ObjectsCarried, IReadOnlyList<string> Notes);

/// <summary>
/// Carries a mod's changes from its own (older) copy of a game file onto the current game's copy, touching only
/// what the change set says the mod changed. Everything else keeps the current game's text, so changes Eugen made
/// since the mod was built are not undone.
/// </summary>
public static class NdfTransplant
{
    private sealed record Edit(int Start, int End, string Text);
    private static readonly System.Text.RegularExpressions.Regex Identifier = new(@"(?<![\w.:""'])[A-Za-z_]\w*", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static NdfTransplantResult Apply(string currentText, string modText, NdfModChangeSet changes)
    {
        var current = NdfParser.Parse(currentText);
        var mod = NdfParser.Parse(modText);
        var edits = new List<Edit>();
        var notes = new List<string>();
        var appended = new List<string>();
        var carried = 0;
        var nl = currentText.Contains("\r\n") ? "\r\n" : "\n";
        var handledClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<string>(); // mod value text that reads the same as the game's: the change is in what it names

        foreach (var mObj in mod.Objects)
        {
            NdfObject? cObj;
            NdfChangeNode? node;
            if (mObj.Name.Length == 0)
            {
                if (mObj.IsAlias) continue;
                var inMod = mod.Objects.Where(o => o.Name.Length == 0 && !o.IsAlias && Same(o.TypeName, mObj.TypeName)).ToList();
                var inCur = current.Objects.Where(o => o.Name.Length == 0 && !o.IsAlias && Same(o.TypeName, mObj.TypeName)).ToList();
                if (changes.AmbiguousUnnamedClasses.Contains(mObj.TypeName))
                {
                    // Several objects of this class exist and the compiled data can't say which one this is: pair them
                    // by a key field (e.g. Identifier), else by position, and take the mod's version where its text differs.
                    if (!handledClasses.Add(mObj.TypeName)) continue;
                    var pairs = PairUnnamed(inMod, inCur, modText, currentText);
                    if (pairs is null) { notes.Add($"unnamed {mObj.TypeName}: {inMod.Count} in the mod's file, {inCur.Count} in the game's, with no key to pair them; kept the game's"); continue; }
                    foreach (var (m, c) in pairs)
                    {
                        var mText = modText[m.Start..m.End];
                        if (c is null) { appended.Add(mText); carried++; continue; }
                        if (Normalize(mText) == Normalize(currentText[c.Start..c.End])) continue;
                        edits.Add(new Edit(c.Start, c.End, mText));
                        carried++;
                    }
                    continue;
                }
                if (!changes.UnnamedByClass.TryGetValue(mObj.TypeName, out node)) continue;
                if (inMod.Count != 1 || inCur.Count != 1)
                {
                    notes.Add($"unnamed {mObj.TypeName}: {inMod.Count} in the mod's file, {inCur.Count} in the game's; kept the game's");
                    continue;
                }
                cObj = inCur[0];
            }
            else
            {
                var added = changes.AddedNamed.Contains(mObj.Name);
                if (!changes.Named.TryGetValue(mObj.Name, out node) && !added) continue;
                cObj = current.FindObject(mObj.Name);
                if (cObj is null)
                {
                    appended.Add(modText[mObj.Start..mObj.End]);
                    carried++;
                    continue;
                }
                if (added || node is null)
                {
                    edits.Add(new Edit(cObj.Start, cObj.End, modText[mObj.Start..mObj.End]));
                    carried++;
                    continue;
                }
            }

            var objEdits = new List<Edit>();
            if (mObj.IsAlias || cObj.IsAlias || !ApplyFields(currentText, modText, cObj.Properties, mObj.Properties, cObj.End - 1, node!, objEdits, nl, refs))
            {
                edits.Add(new Edit(cObj.Start, cObj.End, modText[mObj.Start..mObj.End]));
                notes.Add(mObj.IsAlias || cObj.IsAlias
                    ? $"{Label(mObj)}: a constant; took the mod's definition"
                    : $"{Label(mObj)}: a changed field comes from a template, not this object's text; took the mod's whole object");
            }
            else edits.AddRange(objEdits);
            carried++;
        }

        // Constants and templates a changed field refers to by name: carry the mod's definition when it differs.
        var queue = new Queue<string>(refs.SelectMany(r => Identifier.Matches(r).Select(m => m.Value)));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touched = new HashSet<NdfObject>(edits.Count == 0 ? [] : current.Objects.Where(o => edits.Any(e => e.Start == o.Start && e.End == o.End)));
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!seen.Add(name)) continue;
            var mDef = mod.FindObject(name);
            if (mDef is null) continue;
            var mDefText = modText[mDef.Start..mDef.End];
            var cDef = current.FindObject(name);
            if (cDef is not null && Normalize(currentText[cDef.Start..cDef.End]) == Normalize(mDefText))
            {
                foreach (var m in Identifier.Matches(mDefText).Select(m => m.Value)) queue.Enqueue(m);
                continue;
            }
            if (cDef is null) appended.Add(mDefText);
            else if (touched.Add(cDef) && !edits.Any(e => e.Start < cDef.End && cDef.Start < e.End)) edits.Add(new Edit(cDef.Start, cDef.End, mDefText));
            else continue;
            notes.Add($"{name}: changed through a field that refers to it; took the mod's definition");
            carried++;
            foreach (var m in Identifier.Matches(mDefText).Select(m => m.Value)) queue.Enqueue(m);
        }

        // One pass, front to back: rebuilding the string per edit is quadratic on the game's largest files.
        var sb = new System.Text.StringBuilder(currentText.Length + 1024);
        var pos = 0;
        foreach (var e in edits.OrderBy(e => e.Start).ThenBy(e => e.End))
        {
            if (e.Start < pos) continue; // inside an edit already applied (a whole-object replacement wins)
            sb.Append(currentText, pos, e.Start - pos).Append(e.Text);
            pos = e.End;
        }
        sb.Append(currentText, pos, currentText.Length - pos);
        var text = sb.ToString();
        if (appended.Count > 0)
            text = text.TrimEnd() + nl + nl + string.Join(nl + nl, appended) + nl;
        return new NdfTransplantResult(text, carried, notes);
    }

    private static bool ApplyFields(string cur, string mod, List<NdfProperty> cProps, List<NdfProperty> mProps,
        int insertAt, NdfChangeNode node, List<Edit> edits, string nl, List<string> refs)
    {
        foreach (var (name, sub) in node.Fields)
        {
            var mp = mProps.FirstOrDefault(p => Same(p.Name, name));
            var cp = cProps.FirstOrDefault(p => Same(p.Name, name));
            if (mp is null && cp is null) return false;
            if (mp is null)
            {
                edits.Add(new Edit(cp!.Start, cp.Value.End, ""));
                continue;
            }
            var mPropText = mod[mp.Start..mp.Value.End];
            if (cp is null)
            {
                edits.Add(new Edit(insertAt, insertAt, $"{nl}    {mPropText}{nl}"));
                continue;
            }
            ApplyValue(cur, mod, cp.Value, mp.Value, sub, edits, nl, refs);
        }
        return node.Items.Count == 0;
    }

    private static void ApplyValue(string cur, string mod, NdfValue cv, NdfValue mv, NdfChangeNode? sub, List<Edit> edits, string nl, List<string> refs)
    {
        if (sub is not null && !sub.IsEmpty)
        {
            if (cv is NdfObjectValue co && mv is NdfObjectValue mo && Same(co.Object.TypeName, mo.Object.TypeName) && sub.Items.Count == 0)
            {
                var nested = new List<Edit>();
                if (ApplyFields(cur, mod, co.Object.Properties, mo.Object.Properties, cv.End - 1, sub, nested, nl, refs))
                {
                    edits.AddRange(nested);
                    return;
                }
            }
            else if (cv is NdfListValue cl && mv is NdfListValue ml && cl.Items.Count == ml.Items.Count && sub.Fields.Count == 0 &&
                     sub.Items.Keys.All(i => i < ml.Items.Count))
            {
                foreach (var (i, itemNode) in sub.Items)
                    ApplyValue(cur, mod, cl.Items[i], ml.Items[i], itemNode, edits, nl, refs);
                return;
            }
        }
        var modValue = mod[mv.Start..mv.End];
        if (Normalize(modValue) == Normalize(cur[cv.Start..cv.End])) refs.Add(modValue);
        else edits.Add(new Edit(cv.Start, cv.End, modValue));
    }

    private static string Normalize(string text) =>
        System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text, @"//[^\n]*", ""), @"\s+", "");

    /// <summary>Pairs each of the mod's unnamed objects with the game's (null: new in the mod).</summary>
    private static List<(NdfObject Mod, NdfObject? Current)>? PairUnnamed(List<NdfObject> mods, List<NdfObject> curs, string modText, string curText)
    {
        if (mods.Count == curs.Count && mods.Count > 0 && KeyField(mods, modText) is null)
            return mods.Select((m, i) => (m, (NdfObject?)curs[i])).ToList();
        var key = KeyField(mods, modText);
        if (key is null || KeyField(curs, curText) != key) return null;
        var byKey = curs.ToDictionary(c => KeyOf(c, key, curText)!, StringComparer.Ordinal);
        return mods.Select(m => (m, byKey.GetValueOrDefault(KeyOf(m, key, modText)!))).ToList();
    }

    /// <summary>The first field whose value is present and different on every object: what tells them apart.</summary>
    private static string? KeyField(List<NdfObject> objs, string text)
    {
        if (objs.Count == 0) return null;
        foreach (var prop in objs[0].Properties.Select(p => p.Name))
        {
            var values = objs.Select(o => KeyOf(o, prop, text)).ToList();
            if (values.All(v => v is not null) && values.Distinct(StringComparer.Ordinal).Count() == values.Count) return prop;
        }
        return null;
    }

    private static string? KeyOf(NdfObject o, string prop, string text) =>
        o.FindProperty(prop) is { } p ? Normalize(text[p.Value.Start..p.Value.End]) : null;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Label(NdfObject o) => o.Name.Length > 0 ? o.Name : "unnamed " + o.TypeName;
}
