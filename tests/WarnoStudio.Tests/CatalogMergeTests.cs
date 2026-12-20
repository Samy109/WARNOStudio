using WarnoStudio.Ndf.Binary;
using Xunit;

namespace WarnoStudio.Tests;

/// <summary>The catalog AssetCooker is told to skip: everything the game has plus what the mods add.</summary>
public sealed class CatalogMergeTests
{
    private static NdfBinaryValue Str(string s) => new NdfBinaryValue.Text(0x1C, s);
    private static NdfBinaryValue.Obj Obj(string cls, params (string, NdfBinaryValue)[] fields) =>
        new(cls, fields.Select(f => new KeyValuePair<string, NdfBinaryValue>(f.Item1, f.Item2)).ToList(), null);
    private static NdfBinaryValue Map(params (string Key, string Src)[] entries) =>
        new NdfBinaryValue.MapV(entries.Select(e => new KeyValuePair<NdfBinaryValue, NdfBinaryValue>(Str(e.Key), Obj("TSoundCatalogEntry", ("SrcFileName", Str(e.Src))))).ToList());
    private static byte[] Catalog(NdfBinaryValue mainSounds, NdfBinaryValue basePack) =>
        new NdfBinaryDatabase(
            [new NdfBinaryTopLevel(null, Obj("TResourceFileTransaction",
                ("MainCatalog", Obj("TResourceCatalog", ("Entries", new NdfBinaryValue.ListV([mainSounds])))),
                ("PackCatalogs", new NdfBinaryValue.MapV([new(Str("Base"), Obj("TResourceCatalog", ("Entries", new NdfBinaryValue.ListV([basePack]))))]))))],
            new Dictionary<NdfBinaryPropKey, string>()).Save();

    private static Dictionary<string, string> Sounds(byte[] catalog, bool pack = false)
    {
        var tx = NdfBinaryDatabase.Load(catalog).TopLevel[0].Value;
        var cat = pack
            ? (NdfBinaryValue.Obj)((NdfBinaryValue.MapV)tx.Get("PackCatalogs")!).Entries[0].Value
            : (NdfBinaryValue.Obj)tx.Get("MainCatalog")!;
        var map = (NdfBinaryValue.MapV)((NdfBinaryValue.ListV)cat.Get("Entries")!).Items[0];
        return map.Entries.ToDictionary(e => ((NdfBinaryValue.Text)e.Key).Value,
            e => ((NdfBinaryValue.Text)((NdfBinaryValue.Obj)e.Value).Get("SrcFileName")!).Value);
    }

    [Fact]
    public void OldModCatalogAddsItsArtButNeverDropsWhatTheGameAddedSince()
    {
        // The game (current) has a new unit's sound the mod (made for an older WARNO) never heard of.
        var core = Catalog(Map(("ZZ:/Shared.ess", "GameData:/Shared.wav"), ("ZZ:/NewSinceTheMod.ess", "GameData:/NewSinceTheMod.wav")),
            Map(("ZZ:/PackShared.ess", "GameData:/PackShared.wav")));
        var mod = Catalog(Map(("ZZ:/Shared.ess", "GameData:/Old.wav"), ("ZZ:/Music/ModSong.ess", "GameData:/Music/ModSong.wav")),
            Map(("ZZ:/PackMod.ess", "GameData:/PackMod.wav")));

        var merged = NdfCatalogMerge.Union(core, [mod]);

        var main = Sounds(merged);
        Assert.Equal(["ZZ:/Shared.ess", "ZZ:/NewSinceTheMod.ess", "ZZ:/Music/ModSong.ess"], main.Keys);
        Assert.Equal("GameData:/Shared.wav", main["ZZ:/Shared.ess"]);   // the game's entry is kept as it is
        Assert.Equal(["ZZ:/PackShared.ess", "ZZ:/PackMod.ess"], Sounds(merged, pack: true).Keys);
    }
}
