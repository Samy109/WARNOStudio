using WarnoStudio.Core.Models;

namespace WarnoStudio.Core.Services;

/// <summary>
/// Produces a unified, human-readable build plan across all layers of a ModProject.
/// </summary>
public sealed class BuildPlanner
{
    public BuildPlan Plan(ModProject project)
    {
        var activeSources = project.Sources.Entries.Where(e => e.Enabled).ToList();
        var activeRules = project.Data.SimpleRules.Where(r => r.Enabled).ToList();
        var activeOverrides = project.Data.NdfOverrides.Where(o => o.Enabled).ToList();
        var activeAdditives = project.Data.AdditiveOperations.Where(a => a.Enabled).ToList();
        var activeTags = project.Data.Tags.Where(t => t.Enabled && t.ObjectNames.Count > 0).ToList();
        var activeScenarios = project.Scenarios.Entries.Where(s => s.Enabled).ToList();
        var activeGraphs = project.AiLogic.Enabled
            ? project.AiLogic.Graphs.Where(g => g.Enabled).ToList()
            : [];

        var steps = new List<BuildPlanStep>();

        if (activeSources.Count == 0)
        {
            steps.Add(new BuildPlanStep(
                "1. Base",
                "Initialize clean mod from installed Vanilla WARNO databases."));
        }
        else
        {
            var migrationNote = project.Sources.AutoMigrateOlderVersions
                ? " (auto-migrating older WARNO revisions)"
                : string.Empty;
            steps.Add(new BuildPlanStep(
                "1. Base",
                $"Merge {activeSources.Count} source mod(s) in priority order{migrationNote}: " +
                string.Join(" → ", activeSources.Select(s => s.ModName))));
        }

        if (activeRules.Count > 0 || activeOverrides.Count > 0 || activeAdditives.Count > 0 || activeTags.Count > 0)
        {
            steps.Add(new BuildPlanStep(
                "2. Units & Data",
                $"Apply {activeTags.Count} tag(s), {activeAdditives.Count} addition(s), {activeRules.Count} balance rule(s) and {activeOverrides.Count} direct value change(s)."));
        }

        if (activeScenarios.Count > 0)
        {
            steps.Add(new BuildPlanStep(
                "3. Maps & Scenarios",
                $"Write source descriptors only for {activeScenarios.Count} skirmish scenario(s)."));
        }

        if (activeGraphs.Count > 0)
        {
            steps.Add(new BuildPlanStep(
                "4. Runtime Mod Loader",
                $"Install WarnoModLoader and bundle {activeGraphs.Count} single-player .wmlgraph rule(s).",
                BuildStepSeverity.Warning));
        }

        var compiled=activeSources.Any(s=>s.Kind!=SourceModKind.EditableLocal);
        var data=activeRules.Count+activeOverrides.Count+activeAdditives.Count+activeTags.Count>0;
        if(data || activeSources.Count>0)
        {
            steps.Add(new("5. Build",compiled
                ? "Diff each mod's NDF source against vanilla line by line, merge the changes, then generate the result with the Eugen SDK. Mods that ship only compiled files are merged as compiled files."
                : "Compile editable output using the Eugen SDK."));
            steps.Add(new("6. Activate",$"Activate {project.Name} in WARNO."));
        }
        else if(activeScenarios.Count+activeGraphs.Count==0)
            steps.Add(new("Empty project","Enable at least one change.",BuildStepSeverity.Error));

        // Number the steps that actually run, in order (1, 2, 3...), instead of by fixed layer number.
        var number = 1;
        steps = steps.Select(s => s.Severity == BuildStepSeverity.Error
            ? s
            : s with { Stage = $"{number++}. {System.Text.RegularExpressions.Regex.Replace(s.Stage, @"^\d+\.\s*", "")}" }).ToList();

        return new BuildPlan
        {
            ProjectName = project.Name,
            UsesVanillaBase = activeSources.Count == 0,
            ActiveSourceModCount = activeSources.Count,
            ActiveRuleCount = activeRules.Count,
            ActiveOverrideCount = activeOverrides.Count,
            ActiveScenarioCount = activeScenarios.Count,
            ActiveAiGraphCount = activeGraphs.Count,
            RequiresRuntimeLoader = activeGraphs.Count > 0,
            Steps = steps
        };
    }
}
