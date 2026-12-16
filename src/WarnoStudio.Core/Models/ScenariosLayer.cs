namespace WarnoStudio.Core.Models;

/// <summary>
/// Layer 3: Skirmish scenario conversions (Conquest &lt;-&gt; Destruction) and per-zone/lobby tuning.
/// </summary>
public sealed class ScenariosLayer
{
    public List<ScenarioEntry> Entries { get; set; } = [];
}

public enum SkirmishGameMode
{
    Conquest,
    Destruction
}

public sealed class ScenarioZoneOverride
{
    public string ZoneName { get; set; } = string.Empty;
    public int OriginalPoints { get; set; } = 1;
    public int Points { get; set; } = 1;
}

public sealed class ScenarioEntry : ProjectEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceScenarioName { get; set; } = string.Empty;
    public string NewScenarioName { get; set; } = string.Empty;
    public string LobbyDisplayName { get; set; } = string.Empty;
    public SkirmishGameMode TargetMode { get; set; } = SkirmishGameMode.Conquest;
    public int PlayerSlots { get; set; } = 4;
    public double ZonePointScalePercent { get; set; } = 100.0;
    public string? MapSize { get; set; }
    public string? Density { get; set; }
    public bool? HasRivers { get; set; }
    public List<string> EnvironmentSettings { get; set; } = [];
    public List<ScenarioZoneOverride> Zones { get; set; } = [];
}
