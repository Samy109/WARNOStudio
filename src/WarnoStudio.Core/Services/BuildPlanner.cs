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

        if (activeRules.Count > 0 || activeOverrides.Count > 0 || activeAdditives.Count > 0)
        {
            steps.Add(new BuildPlanStep(
                "2. Units & Data",
                $"Apply {activeAdditives.Count} additive op(s), {activeRules.Count} balance rule(s), and {activeOverrides.Count} advanced NDF override(s)."));
        }

        if (activeScenarios.Count > 0)
        {
            steps.Add(new BuildPlanStep(
                "3. Maps & Scenarios",
                $"Generate and datapack {activeScenarios.Count} skirmish scenario(s)."));
        }

        if (activeGraphs.Count > 0)
        {
            steps.Add(new BuildPlanStep(
                "4. Runtime Mod Loader",
                $"Install WarnoModLoader and bundle {activeGraphs.Count} single-player .wmlgraph rule(s).",
                BuildStepSeverity.Warning));
        }

        steps.Add(new BuildPlanStep(
            "5. SDK Compile & Verify",
            "Run Eugen CreateNewMod / GenerateMod and double-load headless verification."));

        steps.Add(new BuildPlanStep(
            "6. Stage & Activate",
            $"Stage SHA-256 verified output and activate \"{project.Name}\" in WARNO."));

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
