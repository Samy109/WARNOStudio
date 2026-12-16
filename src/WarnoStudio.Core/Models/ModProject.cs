using System.Text.Json.Serialization;

namespace WarnoStudio.Core.Models;

/// <summary>
/// The single unifying document in WARNO Studio: one ModProject represents one cohesive WARNO mod
/// composed of optional layers (Base Sources, Units &amp; Data, Maps &amp; Scenarios, AI &amp; Match Logic).
/// </summary>
public sealed class ModProject
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Untitled Mod";
    public string Description { get; set; } = string.Empty;
    public string Author { get; set; } = Environment.UserName;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Layer 1: What this mod is built on top of (Vanilla, or 1+ existing mods in priority order).
    /// </summary>
    public BaseSourceLayer Sources { get; set; } = new();

    /// <summary>
    /// Layer 2: Declarative balance rules (Simple) and raw NDF property/entity overrides (Advanced).
    /// </summary>
    public DataChangesLayer Data { get; set; } = new();

    /// <summary>
    /// Layer 3: Custom or mode-converted skirmish scenarios included in this mod.
    /// </summary>
    public ScenariosLayer Scenarios { get; set; } = new();

    /// <summary>
    /// Layer 4: Optional single-player runtime node graphs powered by WarnoModLoader.
    /// </summary>
    public AiLogicLayer AiLogic { get; set; } = new();

    [JsonIgnore]
    public bool RequiresRuntimeLoader => AiLogic.Enabled && AiLogic.Graphs.Any(g => g.Enabled);

    [JsonIgnore]
    public int TotalChangeCount =>
        Sources.Entries.Count(s=>s.Enabled) +
        Data.SimpleRules.Count(r => r.Enabled) +
        Data.NdfOverrides.Count(o => o.Enabled) +
        Data.AdditiveOperations.Count(a => a.Enabled) +
        Scenarios.Entries.Count(s => s.Enabled) +
        (AiLogic.Enabled ? AiLogic.Graphs.Count(g => g.Enabled) : 0);
}
