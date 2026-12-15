namespace WarnoStudio.Core.Models;

public enum BuildStepSeverity
{
    Info,
    Warning,
    Error
}

public sealed record BuildPlanStep(
    string Stage,
    string Description,
    BuildStepSeverity Severity = BuildStepSeverity.Info);

public sealed class BuildPlan
{
    public string ProjectName { get; init; } = string.Empty;
    public bool UsesVanillaBase { get; init; } = true;
    public int ActiveSourceModCount { get; init; }
    public int ActiveRuleCount { get; init; }
    public int ActiveOverrideCount { get; init; }
    public int ActiveScenarioCount { get; init; }
    public int ActiveAiGraphCount { get; init; }
    public bool RequiresRuntimeLoader { get; init; }
    public bool IsMultiplayerSafe => !RequiresRuntimeLoader;
    public List<BuildPlanStep> Steps { get; init; } = [];
}
