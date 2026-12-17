using System.IO.Compression;
using WarnoStudio.Core.Models;
using WarnoStudio.Warno;
using Xunit;

namespace WarnoStudio.Tests;

public sealed class ModUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WarnoStudioUpdateTests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static void Zip(string path, Dictionary<string, string> files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in files)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open());
            w.Write(text);
        }
    }

    private const string Rel = "GameData/Generated/Gameplay/Gfx/Units.ndf";

    private static string Unit(int speed, int cost, string tags) => $$"""
        export Descriptor_Unit_A is TEntityDescriptor
        (
            ModulesDescriptors = [ TTagsModuleDescriptor( TagSet = [{{tags}}] ), TSpeed( MaxSpeed = {{speed}} ) ]
            Cost = {{cost}}
        )
        """;

    private (SourceModEntry Src, string CurrentBase) Setup(string oldVanilla, string newVanilla, string modded)
    {
        var mod = Path.Combine(_root, "OldMod");
        Zip(Path.Combine(mod, "base.zip"), new() { [Rel] = oldVanilla });
        var file = Path.Combine(mod, Rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, modded);
        var current = Path.Combine(_root, "Output", "base.zip");
        Zip(current, new() { [Rel] = newVanilla });
        return (new SourceModEntry { ModName = "OldMod", Kind = SourceModKind.EditableLocal, LocalPath = mod }, current);
    }

    [Fact]
    public void Editable_mod_from_older_warno_keeps_patch_changes_and_its_own()
    {
        // The patch changed Cost; the mod changed MaxSpeed and added a tag.
        var (src, current) = Setup(Unit(50, 100, "\"A\""), Unit(50, 120, "\"A\""), Unit(80, 100, "\"A\", \"Mod\""));
        var deltas = new SourceDeltaAnalyzer().Analyze(src.LocalPath!);
        var rebased = ModBuilderService.RebaseEditableDeltas(src, deltas, current, Path.Combine(_root, "work"), _ => { }, default);

        var text = File.ReadAllText(Assert.Single(rebased).FullPath!);
        Assert.Contains("Cost = 120", text);
        Assert.Contains("MaxSpeed = 80", text);
        Assert.Contains("\"Mod\"", text);
    }

    [Fact]
    public void Value_changed_by_mod_and_patch_keeps_the_mod_value()
    {
        var (src, current) = Setup(Unit(50, 100, "\"A\""), Unit(50, 120, "\"A\""), Unit(50, 90, "\"A\""));
        var deltas = new SourceDeltaAnalyzer().Analyze(src.LocalPath!);
        var rebased = ModBuilderService.RebaseEditableDeltas(src, deltas, current, Path.Combine(_root, "work"), _ => { }, default);

        Assert.Contains("Cost = 90", File.ReadAllText(Assert.Single(rebased).FullPath!));
    }

    [Fact]
    public void Up_to_date_mod_is_left_alone()
    {
        var (src, current) = Setup(Unit(50, 100, "\"A\""), Unit(50, 100, "\"A\""), Unit(80, 100, "\"A\""));
        var deltas = new SourceDeltaAnalyzer().Analyze(src.LocalPath!);
        var rebased = ModBuilderService.RebaseEditableDeltas(src, deltas, current, Path.Combine(_root, "work"), _ => { }, default);
        Assert.Same(deltas, rebased);
    }
}
