namespace WarnoStudio.Core.Models;

/// <summary>
/// Layer 1: Defines whether the project starts from Vanilla WARNO or layers 1+ existing mods
/// in priority order (index 0 = highest priority, winning conflicts).
/// </summary>
public sealed class BaseSourceLayer
{
    public bool AutoMigrateOlderVersions { get; set; } = true;
    public List<SourceModEntry> Entries { get; set; } = [];
}

public enum SourceModKind
{
    WorkshopCompiled,
    EditableLocal,
    CombinedLocal
}

public sealed class SourceModEntry
{
    public string ModName { get; set; } = string.Empty;
    public SourceModKind Kind { get; set; } = SourceModKind.WorkshopCompiled;
    public string? WorkshopId { get; set; }
    public string? LocalPath { get; set; }
    public int? ModGenVersion { get; set; }
    public bool Enabled { get; set; } = true;
}
