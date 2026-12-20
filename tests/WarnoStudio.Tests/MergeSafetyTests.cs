using WarnoStudio.Core.Models;
using WarnoStudio.Ndf;
using WarnoStudio.Ndf.Binary;
using Xunit;

namespace WarnoStudio.Tests;

/// <summary>Covers the v1.1.0 review follow-ups: merge safety, reference checks and multi-field rule hits.</summary>
public sealed class MergeSafetyTests
{
    private const string CatalogUnits = """
        export Descriptor_Unit_Tank_A is TEntityDescriptor
        (
            ModulesDescriptors =
            [
                TTagsModuleDescriptor( TagSet = ["AllUnits", "Char"] ),
                TProductionModuleDescriptor( FactoryType = Factory/Tanks ),
                TDamageModuleDescriptor( MaxPhysicalDamages = 10 KillWhenDamagesReachMax = True ),
                TUnitUIModuleDescriptor( UnitRole = 'armor' SpeedBonus = 1.5 )
            ]
        )
        export Descriptor_Unit_Inf_B is TEntityDescriptor
        (
            ModulesDescriptors =
            [
                TTagsModuleDescriptor( TagSet = ["AllUnits", "Infanterie"] ),
                TProductionModuleDescriptor( FactoryType = Factory/Infantry ),
                TDamageModuleDescriptor( MaxPhysicalDamages = 6 KillWhenDamagesReachMax = False ),
                TUnitUIModuleDescriptor( UnitRole = 'infantry' SpeedBonus = 1 )
            ]
        )
        """;

    [Fact]
    public void RuleCatalog_ListsFiltersAndTypedProperties()
    {
        var catalog = RuleCatalog.Build([CatalogUnits]);

        Assert.Equal(["Infantry", "Tanks"], catalog.Factories.Select(f => f.Value));
        Assert.Equal("Factory:Tanks", catalog.Factories.Single(f => f.Value == "Tanks").FilterText);
        Assert.Contains(catalog.Tags, t => t.Value == "Char" && t.Count == 1);
        Assert.Equal(2, catalog.Tags.Single(t => t.Value == "AllUnits").Count);
        Assert.Equal(2, catalog.Objects.Count);

        var hp = catalog.Properties.Single(p => p.Name == "MaxPhysicalDamages");
        Assert.Equal(RuleValueKind.Number, hp.Kind);
        Assert.True(hp.WholeNumbers);
        Assert.Equal(6m, hp.Min);
        Assert.Equal(10m, hp.Max);
        Assert.False(catalog.Properties.Single(p => p.Name == "SpeedBonus").WholeNumbers);
        Assert.Equal(RuleValueKind.Boolean, catalog.Properties.Single(p => p.Name == "KillWhenDamagesReachMax").Kind);
        var role = catalog.Properties.Single(p => p.Name == "UnitRole");
        Assert.Equal(RuleValueKind.Choice, role.Kind);
        Assert.Equal(["'armor'", "'infantry'"], role.Values);
        Assert.DoesNotContain(catalog.Properties, p => p.Name == "TagSet" || p.Name == "ModulesDescriptors");
    }

    [Fact]
    public void BalanceRule_SetsTrueFalseAndChoiceValues()
    {
        var setBool = new BalanceRule { Name = "b", RelativeNdfPath = "x.ndf", TargetFilter = "Factory:Tanks",
            PropertyPath = "KillWhenDamagesReachMax", Operation = RuleOperation.Set, SetValue = "False" };
        var result = NdfPatcher.ApplyRule(CatalogUnits, setBool);
        Assert.Single(result.Edits);
        Assert.Contains("MaxPhysicalDamages = 10 KillWhenDamagesReachMax = False", result.PatchedText);

        var setRole = new BalanceRule { Name = "r", RelativeNdfPath = "x.ndf", TargetFilter = "",
            PropertyPath = "UnitRole", Operation = RuleOperation.Set, SetValue = "'armor'" };
        var roles = NdfPatcher.ApplyRule(CatalogUnits, setRole);
        Assert.Single(roles.Edits);   // the tank already is 'armor'
        Assert.DoesNotContain("'infantry'", roles.PatchedText);

        var number = new BalanceRule { Name = "n", RelativeNdfPath = "x.ndf", TargetFilter = "Factory:Infantry",
            PropertyPath = "MaxPhysicalDamages", Operation = RuleOperation.PercentChange, Value = 50 };
        Assert.Contains("MaxPhysicalDamages = 9 ", NdfPatcher.ApplyRule(CatalogUnits, number).PatchedText);
        Assert.Equal("False", setBool.ValueText);
        Assert.Equal("50", number.ValueText);
    }

    [Fact]
    public void GeneratedConfigIni_TakesGameplayIdentityFromSourceMods()
    {
        var root = Path.Combine(Path.GetTempPath(), "ws-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            var a = Path.Combine(root, "A"); var b = Path.Combine(root, "B"); Directory.CreateDirectory(a); Directory.CreateDirectory(b);
            File.WriteAllText(Path.Combine(a, "Config.ini"), "[Properties]\nName = A\nTagList = Gameplay ; tags\nDeckFormatVersion = 1 ; deck\n\n[Config] ; compat\nGFX/Unit=111\n");
            File.WriteAllText(Path.Combine(b, "Config.ini"), "[Properties]\nName = B\nTagList = Interface,Sound ; tags\nDeckFormatVersion = 2 ; deck\n\n[Config] ; compat\nGFX/Unit=111\nUI/Components=222\n");
            var generated = Path.Combine(root, "Config.ini");
            File.WriteAllText(generated, "[Properties]\nName = Merged\nTagList =  ; Mod Steam Tags, do not modify\nID = 0 ; id\nDeckFormatVersion = 0 ; At least 1 for Gameplay mods\nModGenVersion = 217301 ; rev\n");
            var paths = new WarnoStudio.Warno.WarnoPaths(root, root, root, Path.Combine(root, "saved"));
            var sources = new List<SourceModEntry>
            {
                new() { ModName = "A", Kind = SourceModKind.WorkshopCompiled, LocalPath = a },
                new() { ModName = "B", Kind = SourceModKind.WorkshopCompiled, LocalPath = b },
            };
            var method = typeof(WarnoStudio.Warno.ModBuilderService).GetMethod("ApplySourceModProperties",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            method.Invoke(null, [generated, paths, sources, (Action<string>)(_ => { })]);
            var text = File.ReadAllText(generated);

            Assert.Contains("DeckFormatVersion = 2 ; At least 1 for Gameplay mods", text);
            Assert.Contains("TagList = Gameplay,Interface,Sound ; Mod Steam Tags, do not modify", text);
            Assert.Contains("[Config] ; Used for mod compatibility check, do not modify", text);
            Assert.Contains("GFX/Unit=111", text);
            Assert.Contains("UI/Components=222", text);
            Assert.Equal(1, text.Split("GFX/Unit=").Length - 1);
            Assert.Contains("Name = Merged", text);
            Assert.Contains("ModGenVersion = 217301 ; rev", text);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ThreeWayMerge_KeepsHigherPriorityNestedObjectWhole_WhenBothModsClashInsideIt()
    {
        const string vanilla = """
            export Bomb is TEntityDescriptor
            (
                Armor = TBlindageProperties
                (
                    ResistanceFront = TResistanceTypeRTTI(Family = ResistanceFamily_vehicule Index = 1)
                )
                Speed = 100
            )
            """;
        // A changes the Family only; B changes Family and Index, and the speed.
        var primary = vanilla.Replace("Family = ResistanceFamily_vehicule Index = 1", "Family = ResistanceFamily_NOT_INTERCEPTABLE Index = 1");
        var secondary = vanilla.Replace("Family = ResistanceFamily_vehicule Index = 1", "Family = ResistanceFamily_Missile Index = 2")
                               .Replace("Speed = 100", "Speed = 250");

        var merge = NdfThreeWayMerger.Merge(vanilla, "A", primary, "B", secondary);

        // A's whole pair wins; B's Index must not be grafted onto A's Family.
        Assert.Contains("Family = ResistanceFamily_NOT_INTERCEPTABLE Index = 1", merge.MergedText);
        Assert.DoesNotContain("Index = 2", merge.MergedText);
        // B's unrelated change elsewhere in the object is still merged.
        Assert.Contains("Speed = 250", merge.MergedText);
        Assert.Single(merge.Conflicts);
    }

    private const string VanillaUnit = """
        export Descriptor_Unit_Tank_US is TEntityDescriptor
        (
            ModulesDescriptors =
            [
                TTagsModuleDescriptor
                (
                    TagSet = ["AllUnits", "Tank"]
                ),
                TArmorModuleDescriptor
                (
                    Front = 10
                    Side = 4
                ),
                TMoveModuleDescriptor
                (
                    MaxSpeedInKmph = 60
                ),
            ]
        )
        """;

    [Fact]
    public void TextMerge_TagSet_UnionsTagsAddedByBothMods()
    {
        var primary = VanillaUnit.Replace("\"AllUnits\", \"Tank\"", "\"AllUnits\", \"Tank\", \"PrimaryTag\"");
        var secondary = VanillaUnit.Replace("\"AllUnits\", \"Tank\"", "\"AllUnits\", \"Tank\", \"SecondaryTag\"");

        var merge = NdfThreeWayMerger.Merge(VanillaUnit, "A", primary, "B", secondary);

        Assert.Empty(merge.Conflicts);
        Assert.Contains("\"PrimaryTag\"", merge.MergedText);
        Assert.Contains("\"SecondaryTag\"", merge.MergedText);
        Assert.Equal(0, NdfParser.Parse(merge.MergedText).SkippedTokens);
    }

    [Fact]
    public void TextMerge_TagSet_AppliesRemovalFromOneModAndAdditionFromOther()
    {
        var primary = VanillaUnit.Replace("\"AllUnits\", \"Tank\"", "\"AllUnits\", \"Tank\", \"Elite\"");
        var secondary = VanillaUnit.Replace("\"AllUnits\", \"Tank\"", "\"AllUnits\"");

        var merge = NdfThreeWayMerger.Merge(VanillaUnit, "A", primary, "B", secondary);

        Assert.Empty(merge.Conflicts);
        var tags = TagSet(merge.MergedText);
        Assert.Equal(["\"AllUnits\"", "\"Elite\""], tags);
    }

    [Fact]
    public void TextMerge_Modules_KeepsAddedModuleAndOtherModsEditsToExistingModule()
    {
        // Primary adds a module (list grows); secondary edits armor and speed in existing modules.
        var primary = VanillaUnit.Replace("""
                    MaxSpeedInKmph = 60
                ),
            ]
        """, """
                    MaxSpeedInKmph = 60
                ),
                TSmokeModuleDescriptor
                (
                    Count = 2
                ),
            ]
        """);
        var secondary = VanillaUnit.Replace("Front = 10", "Front = 14").Replace("MaxSpeedInKmph = 60", "MaxSpeedInKmph = 75");
        Assert.NotEqual(VanillaUnit, primary);

        var merge = NdfThreeWayMerger.Merge(VanillaUnit, "A", primary, "B", secondary);

        Assert.Empty(merge.Conflicts);
        Assert.Contains("TSmokeModuleDescriptor", merge.MergedText);
        Assert.Contains("Front = 14", merge.MergedText);
        Assert.Contains("MaxSpeedInKmph = 75", merge.MergedText);
        var unit = Assert.Single(NdfParser.Parse(merge.MergedText).Objects);
        var modules = Assert.IsType<NdfListValue>(unit.FindProperty("ModulesDescriptors")!.Value);
        Assert.Equal(4, modules.Items.Count);
    }

    [Fact]
    public void TextMerge_Modules_SecondaryAddsModuleWhilePrimaryEditsOne()
    {
        var primary = VanillaUnit.Replace("Side = 4", "Side = 6");
        var secondary = VanillaUnit.Replace("""
                    MaxSpeedInKmph = 60
                ),
            ]
        """, """
                    MaxSpeedInKmph = 60
                ),
                TSmokeModuleDescriptor
                (
                    Count = 2
                ),
            ]
        """);

        var merge = NdfThreeWayMerger.Merge(VanillaUnit, "A", primary, "B", secondary);

        Assert.Empty(merge.Conflicts);
        Assert.Contains("Side = 6", merge.MergedText);
        var unit = Assert.Single(NdfParser.Parse(merge.MergedText).Objects);
        var modules = Assert.IsType<NdfListValue>(unit.FindProperty("ModulesDescriptors")!.Value);
        Assert.Equal(4, modules.Items.Count);
        Assert.Equal("TSmokeModuleDescriptor", Assert.IsType<NdfObjectValue>(modules.Items[3]).Object.TypeName);
    }

    [Fact]
    public void TextMerge_Modules_BothChangeSameFieldStillConflictsAndPrimaryWins()
    {
        var primary = VanillaUnit.Replace("Front = 10", "Front = 12").Replace("""
                ),
            ]
        """, """
                ),
                TSmokeModuleDescriptor ( Count = 2 ),
            ]
        """);
        var secondary = VanillaUnit.Replace("Front = 10", "Front = 20");

        var merge = NdfThreeWayMerger.Merge(VanillaUnit, "A", primary, "B", secondary);

        var conflict = Assert.Single(merge.Conflicts);
        Assert.Contains("TArmorModuleDescriptor", conflict.PropertyName);
        Assert.Contains("Front = 12", merge.MergedText);
    }

    [Fact]
    public void TextMerge_ListsThatCannotBeKeyedStayWholeListConflicts()
    {
        const string vanilla = "export X is T ( Values = [1, 2, 3] )";
        var merge = NdfThreeWayMerger.Merge(vanilla, "A", vanilla.Replace("[1, 2, 3]", "[1, 2, 3, 4]"),
            "B", vanilla.Replace("[1, 2, 3]", "[1, 2]"));

        var conflict = Assert.Single(merge.Conflicts);
        Assert.Equal("Values", conflict.PropertyName);
        Assert.Contains("[1, 2, 3, 4]", merge.MergedText);
    }

    [Fact]
    public void BinaryMerge_WhenSemanticMergeFails_KeepsPrimaryAndReportsConflictInsteadOfSplicing()
    {
        var vanilla = NdfBinaryContainer.Compress(System.Text.Encoding.ASCII.GetBytes("TOC0\0\0\0\0VANILLA_PAYLOAD_DATA"), NdfBinaryContainer.HeaderSize);
        var primary = NdfBinaryContainer.Compress(System.Text.Encoding.ASCII.GetBytes("TOC0\0\0\0\0PRIMARY_PAYLOAD_DATA"), NdfBinaryContainer.HeaderSize);
        var secondary = NdfBinaryContainer.Compress(System.Text.Encoding.ASCII.GetBytes("TOC0\0\0\0\0SECONDARY_PAYLOAD_XX"), NdfBinaryContainer.HeaderSize);

        var merge = BinaryNdfInspector.MergeCompiledDatabases(vanilla, "Primary", primary, "Secondary", secondary);

        Assert.False(merge.WasMerged);
        Assert.Equal(primary, merge.ResultingBytes);
        Assert.Contains(merge.Notes, n => n.StartsWith("CONFLICT", StringComparison.Ordinal));
    }

    [Fact]
    public void ReferenceCheck_FlagsNewReferenceThatResolvesNowhere()
    {
        const string original = """
            export Descriptor_Unit_A is TEntityDescriptor ( WeaponManager = $/GFX/Weapon/WeaponDescriptor_A )
            """;
        var final = original + """

            export Descriptor_Unit_A_Clone is TEntityDescriptor ( WeaponManager = $/GFX/Weapon/WeaponDescriptor_Missing )
            export Descriptor_Unit_B_Clone is TEntityDescriptor ( WeaponManager = ~/WeaponDescriptor_A )
            """;
        const string weapons = "export WeaponDescriptor_A is TWeaponManagerModuleDescriptor ( Salves = [] )";
        var defined = CrossFileIntegrityChecker.DefinedNames(final)
            .Concat(CrossFileIntegrityChecker.DefinedNames(weapons)).ToHashSet();

        var issues = CrossFileIntegrityChecker.CheckReferences([("GameData/Units.ndf", original, final)], defined);

        var issue = Assert.Single(issues);
        Assert.Equal(IntegritySeverity.Error, issue.Severity);
        Assert.Contains("WeaponDescriptor_Missing", issue.Message);
    }

    [Fact]
    public void ReferenceCheck_IgnoresReferencesAlreadyInTheOriginalFile()
    {
        const string text = "export A is T ( Ref = ~/DefinedByEngineSomewhere )";
        var issues = CrossFileIntegrityChecker.CheckReferences([("x.ndf", text, text + "\nexport B is T ( N = 1 )")], new HashSet<string>());
        Assert.Empty(issues);
    }

    [Fact]
    public void RulePreview_WarnsWhenPlainNameHitsMoreThanOneFieldInAUnit()
    {
        const string ndf = """
            export Descriptor_Unit_Mi_24P_s8_AT2_DDR is TEntityDescriptor
            (
                ModulesDescriptors =
                [
                    TAirplaneModuleDescriptor ( MaxSpeedInKmph = 195 ),
                    TFlyingModuleDescriptor ( MaxSpeedInKmph = 195 ),
                ]
            )
            """;
        var plain = NdfPatcher.ApplyRule(ndf, new BalanceRule { TargetFilter = "All", PropertyPath = "MaxSpeedInKmph", Operation = RuleOperation.Add, Value = 5 });
        Assert.Equal(2, plain.Edits.Count);
        Assert.All(plain.Edits, e => Assert.True(e.HasWarning));
        Assert.Contains("matches 2 fields", plain.Edits[0].Warning);

        var exact = NdfPatcher.ApplyRule(ndf, new BalanceRule { TargetFilter = "All", PropertyPath = "ModulesDescriptors[1].MaxSpeedInKmph", Operation = RuleOperation.Add, Value = 5 });
        var edit = Assert.Single(exact.Edits);
        Assert.False(edit.HasWarning);
    }

    private static List<string> TagSet(string text)
    {
        var unit = Assert.Single(NdfParser.Parse(text).Objects);
        var modules = Assert.IsType<NdfListValue>(unit.FindProperty("ModulesDescriptors")!.Value);
        var tags = modules.Items.OfType<NdfObjectValue>().Single(m => m.Object.TypeName == "TTagsModuleDescriptor");
        return Assert.IsType<NdfListValue>(tags.Object.FindProperty("TagSet")!.Value).Items
            .OfType<NdfPrimitiveValue>().Select(p => p.Raw).ToList();
    }
    [Fact]
    public void ProjectTagsAreWrittenIntoTagSetOnlyForChosenUnitsAndNeverTwice()
    {
        const string text = """
            Descriptor_Unit_A is TEntityDescriptor
            (
                ModulesDescriptors = [
                    TTagsModuleDescriptor( TagSet = ["AllUnits", "Char"] ),
                ]
            )
            Descriptor_Unit_B is TEntityDescriptor
            (
                ModulesDescriptors = [
                    TTagsModuleDescriptor( TagSet = ["AllUnits", "HeavyTank"] ),
                ]
            )
            Descriptor_Unit_C is TEntityDescriptor
            (
                ModulesDescriptors = [
                    TTagsModuleDescriptor( TagSet = ["AllUnits"] ),
                ]
            )
            """;
        var tag = new ProjectTag { Name = "HeavyTank", ObjectNames = ["Descriptor_Unit_A", "Descriptor_Unit_B"] };
        var result = NdfPatcher.ApplyTags(text, [tag], "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf");

        Assert.Single(result.Edits);
        Assert.Contains("TagSet = [\"AllUnits\", \"Char\", \"HeavyTank\"]", result.PatchedText);
        Assert.Contains("TagSet = [\"AllUnits\", \"HeavyTank\"]", result.PatchedText);
        Assert.Contains("TagSet = [\"AllUnits\"]", result.PatchedText);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(result.PatchedText, "HeavyTank").Count - 1);
        Assert.NotNull(NdfParser.Parse(result.PatchedText));

        tag.Enabled = false;
        Assert.Empty(NdfPatcher.ApplyTags(text, [tag], "x.ndf").Edits);
    }
    [Fact]
    public void OutdatedModCarriesOnlyItsOwnChangesOntoTheCurrentGame()
    {
        // The mod's copy is from an older WARNO: Speed is the mod's change; Armor and NewField are Eugen's later changes.
        const string modText = """
            Playlist is [ "Mine.wav" ]
            Descriptor_Unit_A is TEntityDescriptor
            (
                Speed = 99
                Armor = 1
            )
            unnamed TPerpetualMusic
            (
                Songs = ~/Playlist
            )
            """;
        const string currentText = """
            Playlist is [ "Eugen.wav" ]
            Descriptor_Unit_A is TEntityDescriptor
            (
                Speed = 50
                Armor = 3
                NewField = 7
            )
            unnamed TPerpetualMusic
            (
                Songs = ~/Playlist
            )
            """;
        var changes = new NdfModChangeSet();
        var unit = new NdfChangeNode();
        unit.Fields["Speed"] = null;
        changes.Named["Descriptor_Unit_A"] = unit;
        var music = new NdfChangeNode();
        music.Fields["Songs"] = null; // compiled data inlines the constant; the text only names it
        changes.UnnamedByClass["TPerpetualMusic"] = music;

        var result = NdfTransplant.Apply(currentText, modText, changes);

        Assert.Contains("Speed = 99", result.Text);     // the mod's change
        Assert.Contains("Armor = 3", result.Text);      // Eugen's change kept
        Assert.Contains("NewField = 7", result.Text);   // Eugen's addition kept
        Assert.Contains("\"Mine.wav\"", result.Text);   // followed through the reference
        Assert.DoesNotContain("Eugen.wav", result.Text);
        Assert.Equal(0, NdfParser.Parse(result.Text).SkippedTokens);
    }
}
