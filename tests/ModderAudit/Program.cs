using System.IO.Compression;
using System.Text.RegularExpressions;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf;
using WarnoStudio.Ndf.Binary;
using WarnoStudio.Warno;

// Standalone acceptance checks. Failures describe expected modder behavior.
// Only the optional archive checks read outside the disposable fixture.
var passed = 0;
var failed = 0;
void Check(string name, Func<bool> test)
{
    try
    {
        if (test()) { passed++; Console.WriteLine($"PASS {name}"); return; }
        Console.WriteLine($"FAIL {name}");
    }
    catch (Exception e) { Console.WriteLine($"FAIL {name} ({e.GetType().Name}: {e.Message})"); }
    failed++;
}
bool Rejects(Action action)
{
    try { action(); return false; }
    catch (InvalidDataException) { return true; }
    catch (InvalidOperationException) { return true; }
    catch (ArgumentException e) when (e is not ArgumentOutOfRangeException) { return true; }
    catch (FileNotFoundException) { return true; }
}

const string unit = "export Scout is TEntity\n(\n    HP = 10\n    TagSet = ['Reco', 'NATO']\n)\n";
BalanceRule Rule(string filter = "", string property = "HP") =>
    new() { TargetFilter = filter, PropertyPath = property, Operation = RuleOperation.Add, Value = 2 };
string With(string line) => unit.Replace("    TagSet", $"    {line}\n    TagSet");
foreach (var filter in new[] { "", "All Units", "Scout", "Tag:Reco", "nato" })
    Check($"filter '{filter}' matches Scout once", () => NdfPatcher.ApplyRule(unit, Rule(filter)).Edits.Count == 1);
foreach (var (filter, line) in new[] {
    ("Tank", "TankFlagsModuleDescriptor,"), ("Tank", "// Tank support"),
    ("Tank", "Transport = ~/Tank_Truck"), ("Reco", "RecoveryTime = 10"),
    ("Tag:Tank", "Other = 'AntiTank'"), ("Tag:Scout", "Armor = 1"),
    ("Tag:", "Armor = 1"), ("Tag:All", "Armor = 1"), ("Tank", "/* Tank */") })
    Check($"exclude Scout for '{filter}' with {line}", () => NdfPatcher.ApplyRule(With(line).Replace("'Reco'","'Transport'"), Rule(filter)).Edits.Count == 0);
Check("missing list matches nothing", () => NdfPatcher.ApplyRule(unit, Rule("List:missing"), []).Edits.Count == 0);
Check("manual list is file scoped", () => NdfPatcher.ApplyRule(unit, Rule("List:X"),
    [new() { Name = "X", RelativeNdfPath = "GameData/Other.ndf", ObjectNames = ["Scout"] }]).Edits.Count == 0);
Check("disabled rule leaves file intact", () => NdfPatcher.ApplyRule(unit, new() { Enabled = false, PropertyPath = "HP" }).PatchedText == unit);
foreach (var (op, value, expected) in new[] {
    (RuleOperation.Set, 20d, "20"), (RuleOperation.Add, -3, "7"), (RuleOperation.Multiply, 1.5, "15"),
    (RuleOperation.PercentChange, 20, "12"), (RuleOperation.PercentChange, 25, "13") })
    Check($"{op} {value} on 10 gives {expected}", () => NdfPatcher.ApplyRule(unit,
        new() { PropertyPath = "HP", Operation = op, Value = value }).Edits.Single().NewValue == expected);
foreach (var (before, after) in new[] { ("10 * Metre","12 * Metre"), ("1e2","102"), ("0.0001","2.0001"), ("-2","0") })
    Check($"numeric {before} + 2 gives {after}", () => NdfPatcher.ApplyRule(unit.Replace("10", before), Rule()).Edits.Single().NewValue == after);
Check("no-op retains precision", () => NdfPatcher.ApplyRule(unit.Replace("10", "0.00015"),
    new() { PropertyPath = "HP", Operation = RuleOperation.Multiply, Value = 1 }).Edits.Count == 0);
Check("non-finite operand cannot enter output", () => NdfPatcher.ApplyRule(unit,
    new() { PropertyPath = "HP", Operation = RuleOperation.Set, Value = double.NaN }).Edits.Count == 0);
Check("ignore block-commented assignments", () => NdfPatcher.ApplyRule(With("/*\n HP = 7\n */"), Rule()).Edits.Count == 1);
Check("quoted closing delimiter cannot truncate unit", () => NdfPatcher.ApplyRule(unit.Replace("HP =", "Name = ')'\n HP ="), Rule()).Edits.Count == 1);
Check("comment cannot extend unit into neighbor", () => NdfPatcher.ApplyRule(With("// (") + unit.Replace("Scout","Truck"),Rule("Scout")).Edits.Count == 1);
Check("inline object edit", () => NdfPatcher.ApplyRule("Scout is T(HP = 10)", Rule()).PatchedText == "Scout is T(HP = 12)");
Check("alias cannot capture next object",()=>NdfPatcher.ApplyRule("export Dummy is Alias\n"+unit,Rule("Dummy")).Edits.Count==0);
Check("alias writer roundtrip",()=>NdfWriter.Write(NdfParser.Parse("export Dummy is Alias")).Trim()=="export Dummy is Alias");
Check("nonmatch preserves mixed line endings",()=>NdfPatcher.ApplyRule(unit+"\r\n",Rule("Absent")).PatchedText==unit+"\r\n");
Check("same-value override generates no diff",()=>NdfPatcher.ApplyOverride(unit,new(){ObjectName="Scout",PropertyPath="HP",NewValue="10"}).Edits.Count==0);
Check("decimal Set retains fractional part",()=>NdfPatcher.ApplyRule(unit,new(){PropertyPath="HP",Operation=RuleOperation.Set,Value=2.25}).Edits.Single().NewValue=="2.25");
Check("decimal remains decimal across chained edits",()=>{
    var first=NdfPatcher.ApplyRule(unit.Replace("10","10.5"),new(){PropertyPath="HP",Operation=RuleOperation.Set,Value=2});
    return NdfPatcher.ApplyRule(first.PatchedText,new(){PropertyPath="HP",Operation=RuleOperation.Add,Value=0.25}).PatchedText.Contains("HP = 2.25");
});
Check("real production MAP cost", () => NdfPatcher.ApplyRule(With("ProductionRessourcesNeeded = MAP [\n ($/GFX/Resources/Resource_CommandPoints, 50),\n ]"),
    Rule("", "Resource_CommandPoints")).PatchedText.Contains(", 52)"));
const string nested = "Scout is T\n(\n Modules = [\n A(\n HP = 10\n ),\n B(\n HP = 20\n )\n ]\n)\n";
Check("rule honors indexed module", () => NdfPatcher.ApplyRule(nested,Rule("", "Modules[1].HP")).PatchedText == nested.Replace("20","22"));
Check("wildcard matches both modules", () => NdfPatcher.ApplyRule(nested,Rule("", "Modules[*].HP")).Edits.Count == 2);
Check("missing path does not fall back to leaf", () => NdfPatcher.ApplyRule(nested,Rule("", "Absent.HP")).Edits.Count == 0);
string Override(string text, string prop, string value) => NdfPatcher.ApplyOverride(text,new() { ObjectName="Scout", PropertyPath=prop, NewValue=value }).PatchedText;
Check("advanced override honors module index", () => Override(nested,"Modules[0].HP","77") == nested.Replace("10","77"));
Check("quoted // is not a comment", () => Override(With("Icon = 'a//b'"), "Icon", "'x'") == With("Icon = 'x'"));
Check("multiline override leaves no old list body", () => Override(nested,"Modules","[]") == "Scout is T\n(\n Modules = []\n)\n");
string Append(string text) => NdfPatcher.ApplyAdditive(text, new() { Kind=AdditiveOperationKind.AppendListElement,
    TargetOrTemplateObject="Scout", PropertyName="TagSet", ValueOrElement="'New'" }).PatchedText;
Check("append targets exact property", () => Append(With("OtherTagSet = []")).Contains("OtherTagSet = []"));
Check("append respects existing trailing comma", () => !Append(unit.Replace("'NATO']", "'NATO',]")).Contains(",,"));
Check("append ignores bracket in string", () => Append(unit.Replace("Reco","Re]co")).Contains("'Re]co'"));
Check("append ignores nested list close", () => Append(unit.Replace("'Reco'","['Reco']")).Contains("['Reco']"));
Check("add does not duplicate existing property", () => NdfPatcher.ApplyAdditive(unit,new() {
    Kind=AdditiveOperationKind.AddPropertyToObject, TargetOrTemplateObject="Scout", PropertyName="HP", ValueOrElement="2" }).Edits.Count == 0);
Check("clone preserves type containing object name", () => NdfPatcher.ApplyAdditive(unit.Replace("TEntity","TScout"),new() {
    TargetOrTemplateObject="Scout", NewObjectName="New" }).PatchedText.Contains("New is TScout"));
Check("truncated input handled or rejected cleanly", () => Rejects(() => NdfParser.Parse("Scout is T(HP =")) ||
    NdfParser.Parse("Scout is T(HP =").Objects.Count == 0);
Check("writer preserves nested modules", () => NdfParser.Parse(NdfWriter.Write(NdfParser.Parse(nested))).FindObject("Scout")?.FindProperty("Modules")?.Value is NdfListValue { Items.Count: 2 });
NdfThreeWayMergeResult Merge(string input, string secondary, string? primary=null) =>
    NdfThreeWayMerger.Merge(input,"top",primary ?? input,"bottom",secondary);
foreach (var (name, original, edited) in new[] {
    ("new object", unit, unit + unit.Replace("Scout","Other")), ("deleted object",unit,""),
    ("new property",unit,With("Armor = 10")), ("deleted property",With("Armor = 10"),unit),
    ("list item",unit,unit.Replace("NATO","PACT")), ("first module",nested,nested.Replace("10","15")),
    ("second module",nested,nested.Replace("20","22")), ("simple scalar",unit,unit.Replace("10","15")) })
    Check($"merge secondary {name}", () => Merge(original,edited).MergedText == edited);
Check("priority conflict reported", () => Merge(unit,unit.Replace("10","20"),unit.Replace("10","30")).Conflicts.Count == 1);
Check("independent module edits compose", () => Merge(nested,nested.Replace("10","11"),nested.Replace("20","21")).MergedText == nested.Replace("10","11").Replace("20","21"));
var project = new ModProject();
project.Data.SimpleRules.Add(Rule("List:Missing"));
Check("integrity flags unresolved list", () => CrossFileIntegrityChecker.Check(project).Any(i=>i.Severity != IntegritySeverity.Ok));
project.Data.SimpleRules.Clear();
var guid = Guid.NewGuid().ToString();
foreach (var name in new[]{"A","B"}) project.Data.AdditiveOperations.Add(new() { TargetOrTemplateObject="Scout", NewObjectName=name, GeneratedGuid=guid });
Check("integrity flags reused clone GUID", () => CrossFileIntegrityChecker.Check(project).Any(i=>i.Severity == IntegritySeverity.Error));
Check("integrity permits shared GUID references",()=>{
    var p=new ModProject();
    foreach(var name in new[]{"A","B"}) p.Data.NdfOverrides.Add(new(){ ObjectName=name,PropertyPath="ParentReference",NewValue="GUID:{"+guid+"}" });
    return !CrossFileIntegrityChecker.Check(p).Any(i=>i.Severity==IntegritySeverity.Error);
});
var bundle = EntityCreatorService.CreateCompleteUnit(new("Example","NATO",50,10,60,"Example",1500));
Check("generated unit links generated weapon", () => bundle.GeneratedAdditiveOperations.Any(o=>o.NewObjectName==bundle.UnitDescriptorName && o.ReferenceReplacements.ContainsValue(bundle.WeaponDescriptorName)));
Check("generated weapon links generated ammo", () => bundle.GeneratedAdditiveOperations.Any(o=>o.NewObjectName==bundle.WeaponDescriptorName && o.ReferenceReplacements.ContainsValue(bundle.AmmunitionDescriptorName)));

var root = Directory.CreateTempSubdirectory("StudioAudit-");
string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([root.FullName, ..parts])).FullName;
void Write(string folder, string name, string contents) => File.WriteAllText(Path.Combine(folder,name),contents);
try
{
    var paths = new WarnoPaths(Dir("Game"),Dir("Game","Mods"),Dir("Workshop"),Dir("Saved"));
    var store = new ProjectStore(Dir("Projects"));
    store.Save(new() { Name="A", Id="abcd1234aaaaaaaaaaaaaaaaaaaaaaaa" });
    store.Save(new() { Name="B", Id="abcd1234bbbbbbbbbbbbbbbbbbbbbbbb" });
    Check("different project IDs sharing 8 chars both survive save", () => store.LoadAll().Count==2);
    Write(root.FullName,"empty.json","{}");
    Check("reject empty project import", () => Rejects(() => store.ImportProjectFromFile(Path.Combine(root.FullName,"empty.json"))));
    Check("reject wrong profile schema", () => Rejects(() => ProjectStore.ImportDataProfileFromFile(Path.Combine(root.FullName,"empty.json"))));
    Check("cleanup protects unrelated saved mod", () => {
        var other = Dir("Saved","Other");
        Write(other,"Config.ini","[Properties]\nName = Other");
        new ModMaintenanceService().DeleteBuiltMod(paths,new() { Name="Other" });
        return File.Exists(Path.Combine(other,"Config.ini"));
    });
    Check("cleanup validates SDK owner ID", () => {
        var other = Dir("Game","Mods","Another");
        Write(other,"warnostudio-project.txt","Created by WARNO Studio for project somebodyelse");
        new ModMaintenanceService().DeleteBuiltMod(paths,new() { Name="Another" });
        return Directory.Exists(other);
    });
    Check("missing ActivatedMods inserted into General", () => {
        Write(paths.SavedModsRoot,"Config.ini","[General]\nFoo = 1\n[Other]\nBar = 2\n");
        Write(Dir("Saved","Pack"),"Config.ini","[Config]");
        new ActivatedModsService().ActivateMod(paths,"Pack");
        return IniDocument.Load(Path.Combine(paths.SavedModsRoot,"Config.ini")).GetSection("General").ContainsKey("ActivatedMods");
    });
    Check("activation removes contained workshop ID and keeps compatible mod", () => {
        Write(paths.SavedModsRoot,"Config.ini","[General]\nActivatedMods = 123|Independent|;");
        Write(Dir("Saved","Independent"),"Config.ini","[Config]");
        var service = new ActivatedModsService();
        service.ActivateMod(paths,"Pack",null,["123"]);
        return service.ReadActivated(paths).SequenceEqual(["Pack","Independent"]);
    });
    var builder = new ModBuilderService();
    var mod = new ModProject { Name="Combined" };
    var source = Dir("Workshop","123");
    mod.Sources.Entries.Add(new() { ModName="Primary", LocalPath=source, WorkshopId="123" });
    Write(source,"Config.ini","[Properties]\nName = Primary\n[Config]\n");
    Write(Dir("Workshop","123","GameData"),"Units.ndf",unit);
    void Build() => builder.BuildAndActivateAsync(paths,mod,_=>{}).GetAwaiter().GetResult();
    Check("compiled build protects unrelated destination", () => {
        var output = Dir("Saved","Combined");
        Write(output,"notes.txt","keep");
        return Rejects(Build) || File.Exists(Path.Combine(output,"notes.txt"));
    });
    mod.Name="Mixed";
    mod.Data.SimpleRules.Add(new() { RelativeNdfPath="GameData/Units.ndf", PropertyPath="HP", Operation=RuleOperation.Add, Value=2 });
    Check("compiled plus enabled rule applies or rejects", () => Rejects(Build) ||
        File.ReadAllText(Path.Combine(paths.SavedModsRoot,"Mixed","GameData","Units.ndf")).Contains("HP = 12"));
    mod.Data.SimpleRules.Clear();
    mod.Name="Missing";
    mod.Sources.Entries[0].LocalPath=Path.Combine(paths.WorkshopRoot,"404");
    Check("all sources missing prevents activation", () => Rejects(Build) && !new ActivatedModsService().ReadActivated(paths).Contains("Missing"));
    mod.Sources.Entries[0].LocalPath=source;
    mod.Name="Rollback";
    Check("activation failure restores previous output", () => {
        var output=Dir("Saved","Rollback");
        Write(output,"prior.txt","old");
        Write(output,"warnostudio-project.txt",$"Created by WARNO Studio for project {mod.Id}");
        using var locked = File.Open(Path.Combine(paths.SavedModsRoot,"Config.ini"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        try { Build(); return false; }
        catch(IOException) { return File.Exists(Path.Combine(output,"prior.txt")); }
    });
    Check("bad TOC does not count as verified", () => {
        var folder=Dir("Binary");
        File.WriteAllBytes(Path.Combine(folder,"test.ndfbin"),NdfBinaryContainer.Compress(new byte[24],999));
        return Rejects(()=>ModRebaserService.VerifyCompiledModIntegrity(folder)) || ModRebaserService.VerifyCompiledModIntegrity(folder)==0;
    });
    Check("truncated compiled payload prevents verification", () => {
        var folder=Dir("Broken");
        Write(folder,"test.ndfbin","EUG0");
        return Rejects(()=>ModRebaserService.VerifyCompiledModIntegrity(folder));
    });
    Check("literal LZ4 roundtrip", () => {
        var dst = new byte[3];
        return NdfBinaryContainer.DecodeLz4Block([0x30,65,66,67],dst)==3 && dst.SequenceEqual("ABC"u8.ToArray());
    });
    Check("swap only standalone scenario token", () => ScenarioScanner.SwapModeTag("2x2_Destination_CONQ",SkirmishGameMode.Destruction)=="2x2_Destination_DEST");
    Write(Dir("Game","Data","PC","100","Scenarios"),"2x2_Destination_Definition.dat","");
    Check("map name alone cannot imply skirmish mode", () => new ScenarioScanner().Scan(paths).Count==0);
    Check("escaped graph name roundtrips", () => {
        var g=new LogicGraph { Name="A \"quoted\" path\\here" };
        return WmlGraphSerializer.Read(WmlGraphSerializer.Write(g)).Name==g.Name;
    });
    var catalog=new RuntimeNodeCatalog();
    Check("84 bundled hooks",()=>catalog.AllNodes.Count(n=>n.TypeKey.StartsWith("hook:"))==84);
    foreach(var template in RuntimeNodeCatalog.CreateStarterTemplates())
    {
        Check($"catalog includes each node of {template.Name}",()=>template.Nodes.All(n=>catalog.AllNodes.Any(d=>d.TypeKey==n.TypeKey)));
        Check($"graph roundtrip retains links of {template.Name}",()=>WmlGraphSerializer.Read(WmlGraphSerializer.Write(template)).Edges.Count==template.Edges.Count);
    }
    Check("dangling graph link rejected", () => Rejects(()=>WmlGraphSerializer.Read("wmlgraph 1\nlink 1 then 2 exec")));
    Check("duplicate node ID rejected", () => Rejects(()=>WmlGraphSerializer.Read("wmlgraph 1\nnode 1 when_A\nnode 1 when_B")));
    Check("graph parameter named x survives export", () => {
        var g=new LogicGraph { Nodes=[new(){ TypeKey="do_a", Parameters=new(){["x"]="10"} }] };
        return WmlGraphSerializer.Read(WmlGraphSerializer.Write(g)).Nodes.Single().Parameters.ContainsKey("x");
    });
    if (!RuntimeLoaderService.IsWarnoRunning())
    {
        var assets=Dir("Assets");
        foreach(var file in new[]{"XINPUT9_1_0.dll","graphs.dll"}) Write(assets,file,"fixture");
        var loader=new RuntimeLoaderService(assets);
        var g=new ModProject { AiLogic=new(){ Enabled=true, Graphs=[new(){ Name="Same" },new(){ Name="Same" }] } };
        Check("two graphs with same title both deployed or rejected", () =>
            Rejects(()=>loader.InstallAndDeployGraphs(paths,g)) ||
            Directory.GetFiles(Path.Combine(paths.WarnoRoot,"wml","graphs"),"*.wmlgraph").Length==2);
    }
    else Console.WriteLine("SKIP loader fixture while WARNO is running");
    using(var zip=ZipFile.Open(Path.Combine(Dir("Game","Mods","ModData"),"base.zip"),ZipArchiveMode.Create))
    {
        using var writer=new StreamWriter(zip.CreateEntry("GameData/Units.ndf").Open());
        writer.Write(unit);
    }
    var profile=new ModProject();
    foreach(var path in new[]{"GameData/Units.ndf",@"GameData\Units.ndf"})
        profile.Data.SimpleRules.Add(new(){ RelativeNdfPath=path, PropertyPath="HP", Operation=RuleOperation.Add, Value=2 });
    Check("preview composes slash variants", () => builder.PreviewDataChanges(paths,profile).Last().NewValue=="14");
    profile.Data.SimpleRules[1].RelativeNdfPath="GameData/Units.ndf";
    Check("preview composes consecutive changes", () => builder.PreviewDataChanges(paths,profile).Last().NewValue=="14");
    EditorChecks.Run(Check,root.FullName,paths);
    BuildChecks.Run(Check,paths,unit);
}
finally { root.Delete(true); }

var liveSdk = args.Any(a => a.Equals("--live-sdk", StringComparison.OrdinalIgnoreCase));
var warnoArg = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
if(warnoArg is not null)
{
    var paths = new WarnoPaths(warnoArg,Path.Combine(warnoArg,"Mods"),"","");
    var vanilla=new VanillaArchive();
    var files=vanilla.ListNdfFiles(paths);
    Console.WriteLine($"Archive NDF files {files.Count}, UI choices {WarnoRulePresets.CommonNdfFiles.Count}");
    Check("installed folder accepted",()=>WarnoLocator.IsValidInstall(paths.WarnoRoot));
    Check("common NDF choices exist",()=>WarnoRulePresets.CommonNdfFiles.All(f=>files.Contains(f,StringComparer.OrdinalIgnoreCase)));
    foreach(var type in Enum.GetValues<EntityArchetype>())
    {
        var generated=EntityCreatorService.CreateCompleteUnit(new("Audit","NATO",50,10,60,"120mm_M256",1500,type));
        var missing=generated.GeneratedAdditiveOperations.Where(op=>!files.Contains(op.RelativeNdfPath,StringComparer.OrdinalIgnoreCase)||
            !Regex.IsMatch(vanilla.ReadText(paths,op.RelativeNdfPath),@"(?m)^\s*(?:export\s+|private\s+)?"+Regex.Escape(op.TargetOrTemplateObject)+@"\s+is\b")).ToList();
        Console.WriteLine($"{type}: unresolved {missing.Count}/{generated.GeneratedAdditiveOperations.Count} templates");
        Check($"default templates resolve for {type}",()=>missing.Count==0);
    }
    foreach(var preset in WarnoRulePresets.BuiltInPresets)
        Check($"configured preset {preset.Name} produces preview", () =>
            new ModBuilderService().PreviewDataChanges(paths,new() { Data=new(){ SimpleRules=[preset] } }).Count>0);
    foreach(var file in bundle.TouchedFiles)
        Check($"entity target exists {file}", () => files.Contains(file,StringComparer.OrdinalIgnoreCase));
    var units=vanilla.ReadText(paths,"GameData/Generated/Gameplay/TacticalUnits.ndf");
    var records=Regex.Split(units,@"(?m)^export ").Skip(1).ToDictionary(x=>x.Split(' ',2)[0]);
    Console.WriteLine($"SDK units {records.Count}, scenarios {new ScenarioScanner().Scan(paths).Count}");
    Check("browser parses every exported unit",()=>NdfParser.Parse(units).Objects.Count==records.Count);
    Check("portrait lookup returns a unit",()=>{
        var atlas=UnitPictureAtlas.Load(paths.WarnoRoot);
        Console.WriteLine($"Atlas keys {atlas.IconCount}");
        return Regex.Matches(units,@"ButtonTexture\s*=\s*'([^']+)'").Any(m=>atlas.TryGetUnitPicture(m.Groups[1].Value)!=null);
    });
    var scanner=new ScenarioScanner();
    var maps=scanner.Scan(paths);
    var zones=maps.Where(m=>m.DetailsDatPath!=null).Select(m=>scanner.ReadZones(m.DetailsDatPath)).ToList();
    Console.WriteLine($"Scenarios with paired details {zones.Count}, with zones {zones.Count(z=>z.Count>0)}");
    Check("at least one map has tunable zones",()=>zones.Any(z=>z.Count>0));
    var details=Directory.GetDirectories(Path.Combine(paths.WarnoRoot,"Data","PC"))
        .Select(d=>Path.Combine(d,"Scenarios")).Where(Directory.Exists)
        .SelectMany(d=>Directory.GetFiles(d,"*_Details.dat"))
        .ToLookup(f=>Path.GetFileName(f)[..^"_Details.dat".Length],StringComparer.OrdinalIgnoreCase);
    var available=maps.Select(m=>details[m.Name].FirstOrDefault()).OfType<string>().ToList();
    Console.WriteLine($"Matching details across revisions {available.Count}, direct zone hits {available.Count(f=>scanner.ReadZones(f).Count>0)}");
    Check("all available map details paired",()=>available.Count==zones.Count);
    var variants=maps.Where(m=>Regex.IsMatch(m.Name,@"_\d+vs\d+_",RegexOptions.IgnoreCase)).ToList();
    var mismatches=variants.Count(m=>{
        var match=Regex.Match(m.Name,@"_(\d+)vs(\d+)_",RegexOptions.IgnoreCase);
        return m.DefaultPlayerSlots!=int.Parse(match.Groups[1].Value)+int.Parse(match.Groups[2].Value);
    });
    Console.WriteLine($"Explicit player variants {variants.Count}, mismatching slots {mismatches}");
    Check("explicit vs counts match slot defaults",()=>mismatches==0);
    foreach(var preset in WarnoRulePresets.BuiltInPresets.Where(p=>p.RelativeNdfPath==WarnoRulePresets.Units))
    {
        var edits=NdfPatcher.ApplyRule(units,preset).Edits;
        var names=edits.Select(e=>e.ObjectName).Distinct().ToArray();
        Console.WriteLine($"{preset.Name} on TacticalUnits: {edits.Count} edits, {names.Length} objects");
        if(preset.TargetFilter.Length==0) continue;
        var category = preset.TargetFilter=="Factory:Tanks" ? "Tanks" : "Recons";
        var expected=records.Where(r=>Regex.IsMatch(r.Value,@"FactoryType\s*=\s*Factory/"+category+@"\b")).Select(r=>r.Key).ToHashSet();
        var extra=names.Except(expected).ToList();
        Console.WriteLine($"Factory/{category}: {expected.Count}, outside {extra.Count}, missed {expected.Except(names).Count()}, examples {string.Join(", ",extra.Take(4))}");
        Check($"only {category} factory units under category interpretation",()=>extra.Count==0);
    }
}
var liveWarno = warnoArg is not null ? new WarnoPaths(warnoArg, Path.Combine(warnoArg, "Mods"), "", "") : null;
ExtendedChecks.Run(Check, Rejects, root.FullName, liveWarno);
FullWorkflowE2E.Run(Check, liveWarno);
if (liveSdk && warnoArg is not null)
{
    LiveSdkE2E.Run(Check, warnoArg);
}
Console.WriteLine($"{passed} passed, {failed} failed");
return failed==0 ? 0 : 1;

