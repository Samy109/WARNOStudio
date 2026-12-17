using WarnoStudio.Ndf;
using WarnoStudio.Ndf.Binary;
using Xunit;

namespace WarnoStudio.Tests;

/// <summary>Item-by-item (diff3) merging: both mods' changes survive, overlaps go to the higher-priority mod.</summary>
public sealed class SequenceMergeTests
{
    private static List<string>? Merge(string o, string a, string b, List<SequenceHunk<string>>? conflicts = null) =>
        SequenceMerge.Merge<string>(o.Split(' '), a.Split(' '), b.Split(' '), string.Equals, null, h => conflicts?.Add(h));

    [Fact]
    public void KeepsEditsFromBothSidesInDifferentPlaces()
    {
        Assert.Equal("A x C D y F".Split(' '), Merge("A B C D E F", "A x C D E F", "A B C D y F"));
    }

    [Fact]
    public void KeepsBothInsertionsAtTheSamePlace_PrimaryFirst()
    {
        Assert.Equal("A p s B".Split(' '), Merge("A B", "A p B", "A s B"));
    }

    [Fact]
    public void AppliesRemovalFromOneSideAndInsertionFromOther()
    {
        Assert.Equal("A C n".Split(' '), Merge("A B C", "A C", "A B C n"));
    }

    [Fact]
    public void OverlappingChangesGoToPrimaryAndAreReported()
    {
        var conflicts = new List<SequenceHunk<string>>();
        Assert.Equal("A p C".Split(' '), Merge("A B C", "A p C", "A s C", conflicts));
        var hunk = Assert.Single(conflicts);
        Assert.Equal(["s"], hunk.Secondary);
    }

    [Fact]
    public void LineMergeKeepsPrimaryLineEndings()
    {
        var merged = SequenceMerge.MergeLines("a\r\nb\r\nc", "a\r\nB\r\nc", "a\nb\nc\nd");
        Assert.NotNull(merged);
        Assert.Equal("a\r\nB\r\nc\r\nd", merged.Value.Text);
        Assert.Equal(0, merged.Value.Conflicts);
    }

    [Fact]
    public void LargeInputsAlignQuickly()
    {
        var o = Enumerable.Range(0, 200_000).Select(i => "line" + i).ToList();
        var a = o.ToList(); a[1000] = "primary"; a.Insert(50_000, "inserted");
        var b = o.ToList(); b[150_000] = "secondary"; b.RemoveAt(10);
        var merged = SequenceMerge.Merge<string>(o, a, b, string.Equals, null, null)!;
        Assert.Contains("primary", merged);
        Assert.Contains("secondary", merged);
        Assert.Contains("inserted", merged);
        Assert.DoesNotContain("line10", merged);
        Assert.Equal(200_000, merged.Count);
    }

    [Fact]
    public void NdfList_DuplicateModuleTypes_MergesItemByItem()
    {
        // Two weapon modules of the same type can't be keyed by type: falls back to item-by-item.
        const string vanilla = """
            export Unit is TEntityDescriptor
            (
                ModulesDescriptors =
                [
                    TWeaponModule ( Ammo = ~/Gun ),
                    TWeaponModule ( Ammo = ~/Rocket ),
                ]
            )
            """;
        var primary = vanilla.Replace("""
                    TWeaponModule ( Ammo = ~/Rocket ),
            """, """
                    TWeaponModule ( Ammo = ~/Rocket ),
                    TSmokeModule ( Count = 2 ),
            """);
        var secondary = vanilla.Replace("~/Gun", "~/BigGun");

        var merge = NdfThreeWayMerger.Merge(vanilla, "A", primary, "B", secondary);

        Assert.Empty(merge.Conflicts);
        Assert.Contains("~/BigGun", merge.MergedText);
        Assert.Contains("TSmokeModule", merge.MergedText);
        Assert.Equal(0, NdfParser.Parse(merge.MergedText).SkippedTokens);
    }

    [Fact]
    public void NdfList_ItemEditedByBothMods_MergesFieldsInsideTheItem()
    {
        const string vanilla = "export Unit is T ( L = [ TW ( A = 1  B = 1 ), TW ( A = 2  B = 2 ) ] )";
        var primary = "export Unit is T ( L = [ TW ( A = 9  B = 1 ), TW ( A = 2  B = 2 ), TX ( C = 1 ) ] )";
        var secondary = "export Unit is T ( L = [ TW ( A = 1  B = 7 ), TW ( A = 2  B = 2 ) ] )";

        var merge = NdfThreeWayMerger.Merge(vanilla, "A", primary, "B", secondary);

        Assert.Empty(merge.Conflicts);
        Assert.Contains("A = 9", merge.MergedText);
        Assert.Contains("B = 7", merge.MergedText);
        Assert.Contains("TX ( C = 1 )", merge.MergedText);
    }

    [Fact]
    public void NdfObjectAddedByBothMods_UnionsTheirFields()
    {
        const string vanilla = "export Other is T ( X = 1 )";
        var primary = vanilla + "\nexport New is TNew ( A = 1 )";
        var secondary = vanilla + "\nexport New is TNew ( B = 2 )";

        var merge = NdfThreeWayMerger.Merge(vanilla, "A", primary, "B", secondary);

        Assert.Empty(merge.Conflicts);
        var obj = NdfParser.Parse(merge.MergedText).FindObject("New")!;
        Assert.NotNull(obj.FindProperty("A"));
        Assert.NotNull(obj.FindProperty("B"));
    }

    private static NdfBinaryValue Int(int v) => new NdfBinaryValue.Raw(0x02, BitConverter.GetBytes(v));
    private static NdfBinaryValue.Obj Obj(string cls, params (string, NdfBinaryValue)[] fields) =>
        new(cls, fields.Select(f => new KeyValuePair<string, NdfBinaryValue>(f.Item1, f.Item2)).ToList(), null);
    private static NdfBinaryDatabase Db(params NdfBinaryTopLevel[] top) => new(top, new Dictionary<NdfBinaryPropKey, string>());

    [Fact]
    public void Binary_ModuleListsKeyedByClass_KeepBothModsChanges()
    {
        NdfBinaryDatabase Unit(params NdfBinaryValue[] modules) =>
            Db(new NdfBinaryTopLevel("$/GFX/Unit/U", Obj("TEntityDescriptor", ("ModulesDescriptors", new NdfBinaryValue.ListV(modules)))));
        var van = Unit(Obj("TArmor", ("Front", Int(10))), Obj("TMove", ("Speed", Int(60))));
        var pri = Unit(Obj("TArmor", ("Front", Int(10))), Obj("TMove", ("Speed", Int(60))), Obj("TSmoke", ("Count", Int(2))));
        var sec = Unit(Obj("TArmor", ("Front", Int(14))), Obj("TMove", ("Speed", Int(60))));

        var result = NdfBinarySemanticMerger.Merge(van, [new("A", pri), new("B", sec)]);

        Assert.Empty(result.Conflicts);
        var modules = (NdfBinaryValue.ListV)result.Database.TopLevel.Single().Value.Get("ModulesDescriptors")!;
        Assert.Equal(["TArmor", "TMove", "TSmoke"], modules.Items.Cast<NdfBinaryValue.Obj>().Select(o => o.ClassName));
        Assert.Equal(Int(14), ((NdfBinaryValue.Obj)modules.Items[0]).Get("Front"));
    }

    [Fact]
    public void Binary_UnkeyableList_MergesItemByItem()
    {
        NdfBinaryDatabase Values(params int[] v) =>
            Db(new NdfBinaryTopLevel("$/X", Obj("T", ("Values", new NdfBinaryValue.ListV(v.Select(Int).ToList())))));
        var result = NdfBinarySemanticMerger.Merge(Values(1, 2, 2, 3), [new("A", Values(1, 2, 2, 3, 4)), new("B", Values(0, 1, 2, 2, 3))]);

        Assert.Empty(result.Conflicts);
        var list = (NdfBinaryValue.ListV)result.Database.TopLevel.Single().Value.Get("Values")!;
        Assert.Equal(new[] { 0, 1, 2, 2, 3, 4 }.Select(Int), list.Items);
    }

    [Fact]
    public void Binary_UnnamedObjects_AlignedSoAnInsertionDoesNotShiftLaterObjects()
    {
        var a = Obj("TA", ("V", Int(1)));
        var b = Obj("TB", ("V", Int(2)));
        var van = Db(new(null, a), new(null, b));
        var inserted = Obj("TA", ("V", Int(99)));
        var pri = Db(new(null, inserted), new(null, a), new(null, b)); // primary inserts at the front
        var sec = Db(new(null, a), new(null, Obj("TB", ("V", Int(5))))); // secondary edits b

        var result = NdfBinarySemanticMerger.Merge(van, [new("A", pri), new("B", sec)]);

        Assert.Empty(result.Conflicts);
        var objs = result.Database.TopLevel.Select(t => t.Value).ToList();
        Assert.Equal(3, objs.Count);
        Assert.Equal(Int(99), objs[0].Get("V"));
        Assert.Equal(Int(1), objs[1].Get("V"));
        Assert.Equal(Int(5), objs[2].Get("V"));
    }

    [Fact]
    public void Export_deleted_by_patch_but_used_by_mod_is_kept_and_saves()
    {
        var carriage = Obj("TMissileCarriage", ("Count", Int(2)));
        var unit = Obj("TEntityDescriptor", ("Carriage", new NdfBinaryValue.ExportRef("$/GFX/Carriage_Old")), ("Speed", Int(50)));
        var old = Db(new("$/GFX/Carriage_Old", carriage), new("$/GFX/Unit", unit));
        // The mod changes the unit (still using the old carriage); the patch deletes the carriage and edits the unit elsewhere.
        var mod = Db(new("$/GFX/Carriage_Old", carriage),
            new("$/GFX/Unit", Obj("TEntityDescriptor", ("Carriage", new NdfBinaryValue.ExportRef("$/GFX/Carriage_Old")), ("Speed", Int(80)))));
        var patch = Db(new NdfBinaryTopLevel("$/GFX/Unit", unit));

        var merged = NdfBinarySemanticMerger.Merge(old, [new BinaryNdfVariant("Mod", mod), new BinaryNdfVariant("WARNO", patch)]);

        Assert.Contains(merged.Database.TopLevel, t => t.ExportPath == "$/GFX/Carriage_Old");
        Assert.Contains(merged.Conflicts, c => c.Path == "$/GFX/Carriage_Old");
        var reloaded = NdfBinaryDatabase.Load(merged.Database.SaveWithDebugInfo().Database);
        Assert.Equal(2, reloaded.TopLevel.Count);
    }
}
