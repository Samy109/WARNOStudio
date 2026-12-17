using WarnoStudio.App.Services;
using WarnoStudio.App.ViewModels;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf;
using WarnoStudio.Warno;

static class EditorChecks
{
    sealed class Dialog(string path) : IFileDialogService
    {
        public Task<string?> PickOpenFileAsync(string title, FileFilterSpec filter) => Task.FromResult<string?>(path);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, FileFilterSpec filter)
            => Task.FromResult<string?>(path);
    }

    public static void Run(Action<string,Func<bool>> check, string root, WarnoPaths sandbox)
    {
        var path=Path.Combine(root,"profile.json");
        StudioViewModel Open(WarnoPaths? paths=null) =>
            new(new(),new(root),new(),new(),new(),new Dialog(path),paths,[],StudioSection.Data,()=>{});
        var profile=new DataChangesLayer {
            ManualLists=[new(){Name="MyList",ObjectNames=["Scout"]}],
            AdditiveOperations=[new(){ TargetOrTemplateObject="Scout", NewObjectName="Scout2" }],
            SimpleRules=[new(){TargetFilter="List:MyList"}],
            NdfOverrides=[new(){ObjectName="Scout",PropertyPath="HP",NewValue="12"}]
        };
        ProjectStore.ExportDataProfileToFile(profile,path);
        var editor=Open();
        editor.ImportDataProfileCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        check("editor imports simple rules and overrides",()=>editor.SimpleRules.Count==1 && editor.NdfOverrides.Count==1);
        check("editor imports manual lists",()=>editor.Project.Data.ManualLists.Count==1);
        check("editor imports additive operations",()=>editor.Project.Data.AdditiveOperations.Count==1);
        check("editing then removing a rule allows fresh add",()=>{
            var vm=Open();
            vm.AddCustomBalanceRuleCommand.Execute(null);
            var rule=vm.SimpleRules.Single();
            vm.EditBalanceRuleCommand.Execute(rule);
            vm.RemoveBalanceRuleCommand.Execute(rule);
            vm.AddCustomBalanceRuleCommand.Execute(null);
            return vm.Project.Data.SimpleRules.Count==1;
        });
        check("editor rejects NaN",()=>{
            var vm=Open();
            vm.NewRuleValueText="NaN";
            vm.AddCustomBalanceRuleCommand.Execute(null);
            return vm.SimpleRules.Count==0;
        });
        check("duplicate manual list names disallowed",()=>{
            var vm=Open();
            vm.CreateManualListCommand.Execute(null);
            vm.CreateManualListCommand.Execute(null);
            return vm.ManualLists.Select(l=>l.Name).Distinct().Count()==vm.ManualLists.Count;
        });
        check("editor blocks cross-file membership",()=>{
            var vm=Open();
            vm.CreateManualListCommand.Execute(null);
            vm.SelectedNdfFile="GameData/Other.ndf";
            vm.SelectedNdfObject=new NdfObject { Name="Scout" };
            vm.AddSelectedObjectToManualListCommand.Execute(null);
            return vm.ManualLists[0].ObjectNames.Count==0;
        });
        check("failed load cannot repopulate stale search results",()=>{
            var vm=Open(sandbox);
            vm.SelectedNdfFile="GameData/Units.ndf";
            vm.LoadNdfFileCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            if(vm.FilteredNdfObjects.Count!=1) throw new Exception("fixture did not load");
            vm.SelectedNdfFile="GameData/Missing.ndf";
            vm.LoadNdfFileCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            vm.NdfSearchQuery="Scout";
            return vm.FilteredNdfObjects.Count==0;
        });
        check("browser includes MAP cost values",()=>{
            var vm=Open();
            vm.SelectedNdfObject=NdfParser.Parse("Scout is T(Cost = MAP [($/GFX/Resources/Resource_CommandPoints, 50)])").Objects.Single();
            return vm.SelectedObjectProperties.Any(p=>p.ValueText.Contains("50"));
        });
        check("distinct workshop IDs sharing a name can coexist",()=>{
            var vm=Open();
            foreach(var id in new[]{"123","456"}) vm.AddSourceModCommand.Execute(new InstalledMod("Balance",id,SourceModKind.WorkshopCompiled,id,1,1,[]));
            return vm.Project.Sources.Entries.Count==2;
        });
        check("source reordering persists",()=>{
            var vm=Open();
            foreach(var id in new[]{"123","456"}) vm.AddSourceModCommand.Execute(new InstalledMod(id,id,SourceModKind.WorkshopCompiled,id,1,1,[]));
            vm.MoveSourceUpCommand.Execute(vm.SourceEntries[1]);
            return vm.Project.Sources.Entries.First().WorkshopId=="456";
        });
        check("no scenario generated without selection",()=>{
            var vm=Open();
            vm.AddScenarioEntryCommand.Execute(null);
            return vm.Scenarios.Count==0;
        });
        check("scenario variants have distinct destinations",()=>{
            var vm=Open();
            vm.SelectedDiscoveredScenario=new("2x2_Map_CONQ","Map",SkirmishGameMode.Conquest,4,"",null);
            vm.AddScenarioEntryCommand.Execute(null);
            vm.NewScenarioPlayersText="8";
            vm.AddScenarioEntryCommand.Execute(null);
            return vm.Scenarios.Select(s=>s.NewScenarioName).Distinct().Count()==vm.Scenarios.Count;
        });
        check("easy builder connects three nodes",()=>{
            var vm=Open();
            vm.BuildEasyRuntimeRuleCommand.Execute(null);
            return vm.Project.RequiresRuntimeLoader && vm.AiGraphs.Single().Edges.Count==2 && vm.AiGraphs.Single().Nodes.Count==3;
        });
        check("disabled runtime layer excluded from change count",()=>{
            var vm=Open();
            vm.BuildEasyRuntimeRuleCommand.Execute(null);
            vm.AiLogicEnabled=false;
            return vm.Project.TotalChangeCount==0;
        });
        check("removing graph node clears its links",()=>{
            var vm=Open();
            vm.BuildEasyRuntimeRuleCommand.Execute(null);
            vm.RemoveNodeFromSelectedGraphCommand.Execute(vm.AiGraphs.Single().Nodes[1]);
            return vm.AiGraphs.Single().Edges.Count==0;
        });
    }
}
