using WarnoStudio.Core.Models;

namespace WarnoStudio.Warno;

public sealed record InstalledMod(
    string Name,
    string RootPath,
    SourceModKind Kind,
    string? WorkshopId,
    int? ModGenVersion,
    int DeckFormatVersion,
    IReadOnlyList<string> Tags);
