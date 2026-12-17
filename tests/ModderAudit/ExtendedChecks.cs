using System.Globalization;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf;
using WarnoStudio.Warno;

static class ExtendedChecks
{
    public static void Run(Action<string, Func<bool>> check, Func<Action, bool> rejects, string root, WarnoPaths? livePaths)
    {
        const string unit = "export Scout is TEntity\n(\n    DescriptorId = GUID:{11111111-1111-1111-1111-111111111111}\n    FactoryType = Factory/Recons\n    HP = 10\n    Speed = 50.5 * KilometrePerHour\n    TagSet = ['Reco', 'NATO']\n)\n";

        // 1. Rules & Numeric Math (10 checks)
        check("negative percent -50% halves value", () =>
            NdfPatcher.ApplyRule(unit, new() { PropertyPath = "HP", Operation = RuleOperation.PercentChange, Value = -50 }).Edits.Single().NewValue == "5");
        check("negative percent -100% zeroes value", () =>
            NdfPatcher.ApplyRule(unit, new() { PropertyPath = "HP", Operation = RuleOperation.PercentChange, Value = -100 }).Edits.Single().NewValue == "0");
        check("fractional multiply preserves decimal precision", () =>
            NdfPatcher.ApplyRule(unit, new() { PropertyPath = "Speed", Operation = RuleOperation.Multiply, Value = 0.5 }).Edits.Single().NewValue == "25.25 * KilometrePerHour");
        check("positive infinity operand rejected", () =>
            NdfPatcher.ApplyRule(unit, new() { PropertyPath = "HP", Operation = RuleOperation.Set, Value = double.PositiveInfinity }).Edits.Count == 0);
        check("negative infinity operand rejected", () =>
            NdfPatcher.ApplyRule(unit, new() { PropertyPath = "HP", Operation = RuleOperation.Add, Value = double.NegativeInfinity }).Edits.Count == 0);
        check("case-insensitive property matching", () =>
            NdfPatcher.ApplyRule(unit, new() { PropertyPath = "hp", Operation = RuleOperation.Add, Value = 5 }).Edits.Single().NewValue == "15");
        check("chained multiply then add composes accurately", () =>
        {
            var r1 = NdfPatcher.ApplyRule(unit, new() { PropertyPath = "HP", Operation = RuleOperation.Multiply, Value = 2 });
            var r2 = NdfPatcher.ApplyRule(r1.PatchedText, new() { PropertyPath = "HP", Operation = RuleOperation.Add, Value = 3 });
            return r2.Edits.Single().NewValue == "23";
        });
        check("Factory:Tanks excludes Factory/Recons unit", () =>
            NdfPatcher.ApplyRule(unit, new() { TargetFilter = "Factory:Tanks", PropertyPath = "HP", Operation = RuleOperation.Add, Value = 1 }).Edits.Count == 0);
        check("Factory:recons matches case-insensitively", () =>
            NdfPatcher.ApplyRule(unit, new() { TargetFilter = "Factory:recons", PropertyPath = "HP", Operation = RuleOperation.Add, Value = 1 }).Edits.Count == 1);
        check("empty property path produces no edits", () =>
            NdfPatcher.ApplyRule(unit, new() { PropertyPath = "   ", Operation = RuleOperation.Add, Value = 1 }).Edits.Count == 0);

        // 2. NDF Parser, Writer & Overrides (10 checks)
        check("empty NDF document parses cleanly", () => NdfParser.Parse("").Objects.Count == 0);
        check("comment-only NDF document parses cleanly", () => NdfParser.Parse("// comment\n/* block */").Objects.Count == 0);
        check("private visibility preserved by parser and writer", () =>
        {
            var doc = NdfParser.Parse("private Hidden is TTest(A = 1)");
            return doc.Objects.Single().Visibility == "private" && NdfWriter.Write(doc).Contains("private Hidden is TTest");
        });
        check("unnamed top-level object parses cleanly", () =>
            NdfParser.Parse("unnamed TConfig(Flag = True)").Objects.Single().Visibility == "unnamed");
        check("nested tuples inside MAP parse cleanly", () =>
        {
            var doc = NdfParser.Parse("export M is T(Table = MAP [('A', 1), ('B', 2)])");
            return doc.FindObject("M")?.FindProperty("Table")?.Value is NdfListValue { IsMap: true, Items.Count: 2 };
        });
        check("hex literal preserved in NDF parser", () =>
            NdfParser.Parse("export H is T(Mask = 0x1F)").FindObject("H")?.FindProperty("Mask")?.Value.ToCompactString() == "0x1F");
        check("escaped quotes inside string preserved", () =>
            NdfParser.Parse("export S is T(Label = 'A\\'B')").FindObject("S")?.FindProperty("Label")?.Value.ToCompactString() == "'A\\'B'");
        check("override on absent object produces zero edits", () =>
            NdfPatcher.ApplyOverride(unit, new() { ObjectName = "Missing", PropertyPath = "HP", NewValue = "99" }).Edits.Count == 0);
        check("disabled override leaves NDF untouched", () =>
            NdfPatcher.ApplyOverride(unit, new() { Enabled = false, ObjectName = "Scout", PropertyPath = "HP", NewValue = "99" }).PatchedText == unit);
        check("append to empty list avoids leading comma", () =>
        {
            var emptyList = unit.Replace("['Reco', 'NATO']", "[]");
            var patched = NdfPatcher.ApplyAdditive(emptyList, new()
            {
                Kind = AdditiveOperationKind.AppendListElement,
                TargetOrTemplateObject = "Scout",
                PropertyName = "TagSet",
                ValueOrElement = "'First'"
            }).PatchedText;
            return patched.Contains("'First'") && !patched.Contains("[,");
        });

        // 3. 3-Way NDF Merging & Additive Ops (8 checks)
        check("identical edits in both mods produce zero conflicts", () =>
        {
            var edited = unit.Replace("HP = 10", "HP = 25");
            var res = NdfThreeWayMerger.Merge(unit, "A", edited, "B", edited);
            return res.Conflicts.Count == 0 && res.MergedText.Contains("HP = 25");
        });
        check("secondary untouched returns primary edits", () =>
        {
            var pri = unit.Replace("HP = 10", "HP = 30");
            var res = NdfThreeWayMerger.Merge(unit, "A", pri, "B", unit);
            return res.Conflicts.Count == 0 && res.MergedText.Contains("HP = 30");
        });
        check("primary untouched adopts secondary edits", () =>
        {
            var sec = unit.Replace("HP = 10", "HP = 40");
            var res = NdfThreeWayMerger.Merge(unit, "A", unit, "B", sec);
            return res.Conflicts.Count == 0 && res.MergedText.Contains("HP = 40");
        });
        check("clone skips when target name already exists", () =>
            NdfPatcher.ApplyAdditive(unit, new()
            {
                Kind = AdditiveOperationKind.CloneObjectFromTemplate,
                TargetOrTemplateObject = "Scout",
                NewObjectName = "Scout"
            }).Edits.Count == 0);
        check("clone on missing template produces zero edits", () =>
            NdfPatcher.ApplyAdditive(unit, new()
            {
                Kind = AdditiveOperationKind.CloneObjectFromTemplate,
                TargetOrTemplateObject = "NonExistent",
                NewObjectName = "NewObj"
            }).Edits.Count == 0);
        check("disabled additive op leaves NDF untouched", () =>
            NdfPatcher.ApplyAdditive(unit, new()
            {
                Enabled = false,
                Kind = AdditiveOperationKind.AddPropertyToObject,
                TargetOrTemplateObject = "Scout",
                PropertyName = "Extra",
                ValueOrElement = "1"
            }).PatchedText == unit);
        check("entity creator produces distinct GUIDs per call", () =>
        {
            var b1 = EntityCreatorService.CreateCompleteUnit(new("Alpha", "NATO", 100, 10, 60, "Gun", 1500));
            var b2 = EntityCreatorService.CreateCompleteUnit(new("Alpha", "NATO", 100, 10, 60, "Gun", 1500));
            return b1.UnitGuid != b2.UnitGuid && b1.WeaponGuid != b2.WeaponGuid && b1.AmmoGuid != b2.AmmoGuid;
        });
        check("entity creator sanitizes spaces and symbols in name", () =>
        {
            var b = EntityCreatorService.CreateCompleteUnit(new("M1A2 SEP v3!", "NATO", 300, 12, 70, "120mm", 2275));
            return !b.UnitDescriptorName.Contains(' ') && !b.UnitDescriptorName.Contains('!');
        });

        // 4. Projects, Profiles & Safety (8 checks)
        check("deleting one project preserves sibling sharing 8-char ID prefix", () =>
        {
            var dir = Path.Combine(root, "del-prefix");
            var store = new ProjectStore(dir);
            var p1 = new ModProject { Id = "abcd1234000000000000000000000001", Name = "Same" };
            var p2 = new ModProject { Id = "abcd1234000000000000000000000002", Name = "Same" };
            store.Save(p1);
            store.Save(p2);
            store.Delete(p1);
            var remaining = store.LoadAll();
            return remaining.Count == 1 && remaining[0].Id == p2.Id;
        });
        check("project store roundtrips all five layers intact", () =>
        {
            var dir = Path.Combine(root, "full-roundtrip");
            var store = new ProjectStore(dir);
            var p = new ModProject { Name = "FullFive" };
            p.Sources.Entries.Add(new() { ModName = "BaseMod", WorkshopId = "111" });
            p.Data.SimpleRules.Add(new() { Name = "R1", PropertyPath = "HP", Value = 10 });
            p.Data.NdfOverrides.Add(new() { ObjectName = "Scout", PropertyPath = "HP", NewValue = "20" });
            p.Data.ManualLists.Add(new() { Name = "ML1", ObjectNames = ["Scout"] });
            p.Data.AdditiveOperations.Add(new() { TargetOrTemplateObject = "Scout", NewObjectName = "Scout2" });
            p.Scenarios.Entries.Add(new() { SourceScenarioName = "A_CONQ", NewScenarioName = "A_DEST" });
            p.AiLogic.Enabled = true;
            p.AiLogic.Graphs.Add(new() { Name = "G1" });
            store.Save(p);
            var loaded = store.LoadAll().Single();
            return loaded.Sources.Entries.Count == 1 && loaded.Data.SimpleRules.Count == 1 &&
                   loaded.Data.NdfOverrides.Count == 1 && loaded.Data.ManualLists.Count == 1 &&
                   loaded.Data.AdditiveOperations.Count == 1 && loaded.Scenarios.Entries.Count == 1 &&
                   loaded.AiLogic.Graphs.Count == 1;
        });
        check("imported project receives fresh ID without overwriting source", () =>
        {
            var dir = Path.Combine(root, "import-fresh-id");
            var store = new ProjectStore(dir);
            var orig = new ModProject { Name = "Shared" };
            store.Save(orig);
            var exp = Path.Combine(root, "shared-export.warnoproject.json");
            ProjectStore.ExportProjectToFile(orig, exp);
            var imp = store.ImportProjectFromFile(exp);
            return imp.Id != orig.Id && store.LoadAll().Count == 2;
        });
        check("integrity checker flags rule with empty property path", () =>
        {
            var p = new ModProject { Name = "BadRule" };
            p.Data.SimpleRules.Add(new() { Name = "EmptyProp", PropertyPath = "" });
            return CrossFileIntegrityChecker.Check(p).Any(i => i.Severity == IntegritySeverity.Error);
        });
        check("integrity checker warns on zero multiplier", () =>
        {
            var p = new ModProject { Name = "ZeroMult" };
            p.Data.SimpleRules.Add(new() { Name = "Zero", PropertyPath = "HP", Operation = RuleOperation.Multiply, Value = 0 });
            return CrossFileIntegrityChecker.Check(p).Any(i => i.Severity == IntegritySeverity.Warning);
        });
        check("SanitizeModName strips path traversal characters", () =>
        {
            var safe = ModBuilderService.SanitizeModName(@"..\..\Bad:Mod/Name*?");
            return !safe.Contains("..") && !safe.Contains('\\') && !safe.Contains('/') && !safe.Contains(':');
        });
        check("INI lookup is case-insensitive for section and key", () =>
            IniDocument.Parse("[PROPERTIES]\nNAME = Alpha").Get("properties", "name") == "Alpha");
        check("INI GetInt returns fallback for non-numeric values", () =>
            IniDocument.Parse("[Properties]\nModGenVersion = abc").GetInt("Properties", "ModGenVersion", -7) == -7);

        // 5. Scenarios, Runtime Graphs & Loader (8 checks)
        check("ScenarioBuilder uses invariant decimal dot formatting", () =>
        {
            var prev = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var entry = new ScenarioEntry
                {
                    SourceScenarioName = "_2x2_Test_CONQ",
                    NewScenarioName = "_2x2_Test_DEST_Audit_" + Guid.NewGuid().ToString("N")[..6],
                    LobbyDisplayName = "O'Connor's Bridge",
                    TargetMode = SkirmishGameMode.Destruction,
                    PlayerSlots = 4,
                    ZonePointScalePercent = 125.5
                };
                var dir = new ScenarioBuilder().GenerateScenarioSource(entry);
                var ndf = File.ReadAllText(Path.Combine(dir, "MapPack.ndf"));
                Directory.Delete(dir, recursive: true);
                return ndf.Contains("125.5") && !ndf.Contains("125,5");
            }
            finally { CultureInfo.CurrentCulture = prev; }
        });
        check("ScenarioBuilder escapes single quotes in lobby display name", () =>
        {
            var entry = new ScenarioEntry
            {
                SourceScenarioName = "_2x2_Test_CONQ",
                NewScenarioName = "_2x2_Quote_Audit_" + Guid.NewGuid().ToString("N")[..6],
                LobbyDisplayName = "Devil's Pass",
                TargetMode = SkirmishGameMode.Destruction
            };
            var dir = new ScenarioBuilder().GenerateScenarioSource(entry);
            var ndf = File.ReadAllText(Path.Combine(dir, "MapPack.ndf"));
            Directory.Delete(dir, recursive: true);
            return ndf.Contains(@"Devil\'s Pass");
        });
        check("SwapModeTag handles lowercase conq/dest tokens", () =>
            ScenarioScanner.SwapModeTag("_2x2_map_conq", SkirmishGameMode.Destruction) == "_2x2_map_DEST");
        check("WmlGraphSerializer rejects oversized graph payload", () =>
            rejects(() => WmlGraphSerializer.Read("wmlgraph 1\n" + new string('a', 260_000))));
        check("WmlGraphSerializer rejects file missing wmlgraph 1 header", () =>
            rejects(() => WmlGraphSerializer.Read("name \"Test\"\nnode 1 when_match_starts")));
        check("WmlGraphSerializer roundtrips quoted parameters with spaces", () =>
        {
            var g = new LogicGraph { Name = "QuoteTest" };
            g.Nodes.Add(new()
            {
                Kind = LogicNodeKind.Do,
                TypeKey = "do_log_message",
                Title = "Log",
                X = 10,
                Y = 20,
                Parameters = new() { ["message"] = "Hello \"WARNO\" World" }
            });
            var rt = WmlGraphSerializer.Read(WmlGraphSerializer.Write(g));
            return rt.Nodes.Single().Parameters["message"] == "Hello \"WARNO\" World";
        });
        check("RuntimeLoaderService refuses to overwrite foreign XINPUT9_1_0.dll", () =>
        {
            var warno = Directory.CreateDirectory(Path.Combine(root, "foreign-loader-warno")).FullName;
            var assets = Directory.CreateDirectory(Path.Combine(root, "foreign-loader-assets")).FullName;
            File.WriteAllText(Path.Combine(warno, "XINPUT9_1_0.dll"), "FOREIGN_TOOL");
            File.WriteAllText(Path.Combine(assets, "XINPUT9_1_0.dll"), "WML");
            File.WriteAllText(Path.Combine(assets, "graphs.dll"), "GRAPHS");
            var paths = new WarnoPaths(warno, Path.Combine(warno, "Mods"), "", "");
            return rejects(() => new RuntimeLoaderService(assets).InstallAndDeployGraphs(paths, new ModProject()));
        });
        check("RuntimeLoaderService ReadGameLog returns helpful text when absent", () =>
        {
            var warno = Directory.CreateDirectory(Path.Combine(root, "nolog-warno")).FullName;
            var text = new RuntimeLoaderService().ReadGameLog(new WarnoPaths(warno, "", "", ""));
            return text.Contains("No WarnoModLoader log", StringComparison.OrdinalIgnoreCase);
        });

        // 6. Live WARNO Install Deep Checks (6 checks when live path is supplied)
        if (livePaths is not null)
        {
            var vanilla = new VanillaArchive();
            check("live base.zip contains over 4000 NDF files", () => vanilla.ListNdfFiles(livePaths).Count > 4000);
            check("live Ammunition.ndf parses with over 100 descriptors", () =>
                NdfParser.Parse(vanilla.ReadText(livePaths, "GameData/Generated/Gameplay/Gfx/Ammunition.ndf")).Objects.Count > 100);
            check("live WeaponDescriptor.ndf parses with over 100 descriptors", () =>
                NdfParser.Parse(vanilla.ReadText(livePaths, "GameData/Generated/Gameplay/Gfx/WeaponDescriptor.ndf")).Objects.Count > 100);
            check("live BuildingDescriptors.ndf parses cleanly", () =>
                NdfParser.Parse(vanilla.ReadText(livePaths, "GameData/Generated/Gameplay/Gfx/BuildingDescriptors.ndf")).Objects.Count > 0);
            check("live ScenarioScanner returns unique scenario names", () =>
            {
                var maps = new ScenarioScanner().Scan(livePaths);
                return maps.Count > 0 && maps.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == maps.Count;
            });
            check("live ModRebaser locates installed vanilla NDF archive", () =>
            {
                var rev = MergePlannerService.DetectInstalledRevision(livePaths.WarnoRoot);
                return rev is not null && ModRebaserService.FindVanillaNdfArchive(livePaths.WarnoRoot, rev.Value) is not null;
            });
        }
    }
}
