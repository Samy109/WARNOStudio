using System.IO.Compression;
using System.Reflection;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf.Binary;
using WarnoStudio.Warno;

static class BuildChecks
{
    // Exercise the actual merge and restore steps without starting SDK Python or activating a live mod.
    public static void Run(Action<string,Func<bool>> check, WarnoPaths paths, string unit)
    {
        var dir=Directory.CreateDirectory(Path.Combine(paths.ModsRoot,"Local")).FullName;
        var data=Directory.CreateDirectory(Path.Combine(dir,"GameData")).FullName;
        Directory.CreateDirectory(Path.Combine(dir,"CommonData"));
        using(var zip=ZipFile.Open(Path.Combine(dir,"base.zip"),ZipArchiveMode.Create))
        {
            foreach(var n in new[]{"Units","Removed","Keep"})
            {
                using var w=new StreamWriter(zip.CreateEntry($"GameData/{n}.ndf").Open());
                w.Write(unit);
            }
        }
        File.WriteAllText(Path.Combine(data,"Added.ndf"),unit);
        File.WriteAllText(Path.Combine(data,"Units.ndf"),unit.Replace("10","20"));
        File.WriteAllText(Path.Combine(data,"Keep.ndf"),unit);
        var deltas=new SourceDeltaAnalyzer().Analyze(dir);
        check("delta classifies additions modifications deletions and unchanged",()=>
            deltas.Count==3 && deltas.Select(d=>d.Kind).Distinct().Count()==3);
        var installed=new ModScanner().Scan(paths);
        check("mod discovery finds editable and workshop inputs",()=>installed.Any(m=>m.Kind==SourceModKind.EditableLocal)
            && installed.Any(m=>m.WorkshopId=="123"));
        var project=new ModProject {Name="DeltaBuild"};
        project.Sources.Entries.Add(new(){Kind=SourceModKind.EditableLocal,ModName="Local",LocalPath=dir});
        var service=new ModBuilderService();
        var plan=service.AnalyzeMergePlan(paths,project);
        check("plan accounts for deleted source files",()=>plan.Decisions.Any(d=>d.RelativePath.EndsWith("Removed.ndf")));
        var output=Directory.CreateDirectory(Path.Combine(paths.ModsRoot,"Build")).FullName;
        var files=Directory.CreateDirectory(Path.Combine(output,"GameData")).FullName;
        foreach(var name in new[]{"Units","Removed","Keep"}) File.WriteAllText(Path.Combine(files,name+".ndf"),unit);
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
        void Step(string method,params object[] values) =>
            typeof(ModBuilderService).GetMethod(method,flags)!.Invoke(service,values);
        Action<string> log=_=>{};
        Step("ApplyEditableSourceMods",output,project.Sources.Entries,log,CancellationToken.None);
        check("editable deletion reaches output",()=>!File.Exists(Path.Combine(files,"Removed.ndf")));
        var units=Path.Combine(files,"Units.ndf");
        check("editable modification reaches output",()=>File.ReadAllText(units).Contains("HP = 20"));
        project.Data.SimpleRules.Add(new(){RelativeNdfPath="GameData/Units.ndf",PropertyPath="HP",Operation=RuleOperation.Add,Value=2});
        var preview=service.PreviewDataChanges(paths,project).Single();
        Step("ApplyAllDataChangesToMod",output,project.Data.AdditiveOperations,project.Data.SimpleRules,project.Data.NdfOverrides,project.Data.ManualLists,log);
        check("preview agrees with layered build",()=>File.ReadAllText(units).Contains($"HP = {preview.NewValue}"));
        check("rule builds on top of editable source",()=>File.ReadAllText(units).Contains("HP = 22"));
        Step("RestoreOriginals",output);
        check("rebuild restores vanilla source scalar",()=>File.ReadAllText(units)==unit);
        check("rebuild removes additions from deselected source",()=>!File.Exists(Path.Combine(files,"Added.ndf")));
        var saved=Directory.CreateDirectory(Path.Combine(paths.SavedModsRoot,project.Name)).FullName;
        File.WriteAllText(Path.Combine(saved,"Config.ini"),"[Properties]");
        File.WriteAllText(Path.Combine(dir,"Config.ini"),"[Properties]");
        File.SetLastWriteTimeUtc(Path.Combine(dir,"Config.ini"),DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(Path.Combine(data,"Units.ndf"),DateTime.UtcNow.AddMinutes(1));
        check("maintenance notices changed payload with unchanged manifest",()=>new ModMaintenanceService().CheckOne(paths,project).IsOutdated);
        File.WriteAllText(Path.Combine(saved,"combine-state.json"),
            """{"sources":[{"name":"Local"},{"name":"Primary","workshopId":123},{"name":"Other"}]}""");
        check("legacy numeric ID cannot silently drop remaining sources",()=>{
            var records=new LegacyCombinedModImporter().Discover(paths,installed);
            return records.Count==0 || records.Single().ResolvedSources.Count==3;
        });
        check("valid INI with inline revision comment",()=>IniDocument.Parse("[Properties]\nModGenVersion = 42 ; revision")
            .GetInt("Properties","ModGenVersion")==42);
        check("disabled migration is reflected in planner",()=>{
            project.Sources.AutoMigrateOlderVersions=false;
            return !new BuildPlanner().Plan(project).Steps.First().Description.Contains("auto-migrating");
        });
        check("scenario-only plan avoids promising SDK compile",()=>!new BuildPlanner().Plan(
            new(){ Scenarios=new(){Entries=[new()]} }).Steps.Any(s=>s.Description.Contains("GenerateMod")));
        check("empty project plan reports blocked build",()=>new BuildPlanner().Plan(new()).Steps.Any(s=>s.Severity==BuildStepSeverity.Error));
        var vanilla=Database(1,1);
        var top=Database(2,1);
        var bottom=Database(1,3);
        byte[] Merge(byte[] a,byte[] b)=>BinaryNdfInspector.MergeCompiledDatabases(vanilla,"A",a,"B",b).ResultingBytes;
        check("binary merge preserves disjoint equal-size chunks",()=>NdfBinaryContainer.Decompress(Merge(top,bottom))
            .LogicalBytes.AsSpan(40,2).SequenceEqual(new byte[]{2,3}));
        check("binary priority on same chunk",()=>Merge(top,Database(4,1)).SequenceEqual(top));
        check("vanilla priority copy yields to changed database",()=>Merge(vanilla,bottom).SequenceEqual(bottom));
        check("binary differences outside shared chunks reported",()=>{
            var result=BinaryNdfInspector.MergeCompiledDatabases(vanilla,"top",top,"bottom",Database(2,5,"EXTR"));
            return result.DifferingChunks.Contains("EXTR") || result.Notes.Any(n=>n.Contains("EXTR"));
        });
    }

    static byte[] Database(byte a,byte b,string second="STRG")
    {
        using var stream=new MemoryStream();
        using var w=new BinaryWriter(stream);
        w.Write(a);
        w.Write(b);
        w.Write("TOC0"u8);
        w.Write(2);
        foreach(var (tag,pos) in new[]{("OBJT",40L),(second,41L)})
        {
            w.Write(System.Text.Encoding.ASCII.GetBytes(tag));
            w.Write(0);
            w.Write(pos);
            w.Write(1L);
        }
        return NdfBinaryContainer.Compress(stream.ToArray(),42);
    }
}
