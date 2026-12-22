using WarnoStudio.Warno;
using Xunit;

namespace WarnoStudio.Tests;

/// <summary>A failed build must leave the game's mod folder as it was: no extra copies of the mod beside it.</summary>
public sealed class OutputTransactionTests
{
    [Fact]
    public void FailedBuildRestoresThePreviousModAndLeavesNoCopiesBehind()
    {
        var root = Path.Combine(Path.GetTempPath(), "ws-tx-" + Guid.NewGuid().ToString("N"));
        var mod = Path.Combine(root, "MyPack");
        try
        {
            Directory.CreateDirectory(mod);
            File.WriteAllText(Path.Combine(mod, "Config.ini"), "previous");
            // Leftovers from older versions of Studio.
            Directory.CreateDirectory(mod + ".warnostudio-incomplete-old");
            Directory.CreateDirectory(mod + ".warnostudio-backup-old");
            Directory.CreateDirectory(Path.Combine(root, "SomeoneElsesMod.warnostudio-backup-x"));

            using (var tx = new OutputTransaction())
            {
                tx.Reserve(mod);
                Directory.CreateDirectory(mod);
                File.WriteAllText(Path.Combine(mod, "Config.ini"), "half-built");
                // no Commit: the build failed
            }

            Assert.Equal("previous", File.ReadAllText(Path.Combine(mod, "Config.ini")));
            Assert.Equal(["MyPack", "SomeoneElsesMod.warnostudio-backup-x"],
                Directory.EnumerateDirectories(root).Select(Path.GetFileName).Order().ToArray());
        }
        finally { Directory.Delete(root, true); }
    }
}
