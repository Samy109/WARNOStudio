using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

public sealed record RgbaImage(int Width, int Height, byte[] RgbaPixels);

/// <summary>
/// Decodes WARNO's .tgv unit icon texture atlases (Data\PC\&lt;revision&gt;\ZZ_n.dat)
/// so unit portraits can be displayed in the Data Editor and Live Preview.
/// </summary>
public sealed partial class UnitPictureAtlas
{
    private readonly record struct AtlasIcon(EdatArchive Archive, EdatEntry Page, float MinU, float MinV, float MaxU, float MaxV);
    private readonly record struct DecodedPage(int Width, int Height, byte[] Pixels);

    private readonly Dictionary<string, AtlasIcon> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DecodedPage> _pageCache = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^ZZ_\d+\.dat$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ZzArchiveRegex();

    [GeneratedRegex(@"UnitsIcons/[^/\\]+/([A-Za-z0-9_\-]+)\.png", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UnitIconPathRegex();

    public int IconCount => _icons.Count;

    public static UnitPictureAtlas Load(string warnoRoot)
    {
        var atlas = new UnitPictureAtlas();
        var pcDir = Path.Combine(warnoRoot, "Data", "PC");
        if (!Directory.Exists(pcDir)) return atlas;

        var revDirs = new List<string>();
        foreach (var top in Directory.EnumerateDirectories(pcDir))
        {
            revDirs.Add(top);
            try { revDirs.AddRange(Directory.EnumerateDirectories(top)); } catch { }
        }

        var ordered = revDirs
            .Select(d => (Dir: d, Ok: long.TryParse(Path.GetFileName(d), out var rev), Rev: long.TryParse(Path.GetFileName(d), out var r) ? r : -1))
            .Where(x => x.Ok)
            .OrderBy(x => x.Rev)
            .Select(x => x.Dir);

        var pages=new Dictionary<string,(EdatArchive Archive,EdatEntry Entry)>(StringComparer.OrdinalIgnoreCase);
        var tables=new List<(EdatArchive Archive,EdatEntry Entry)>();
        foreach(var dir in ordered)
        foreach(var file in Directory.EnumerateFiles(dir).Where(f=>ZzArchiveRegex().IsMatch(Path.GetFileName(f))))
        {
            try
            {
                var archive=new EdatArchive(file);
                foreach(var entry in archive.Entries.Values.Where(e=>e.Path.Contains("UnitIcons-",StringComparison.OrdinalIgnoreCase)))
                {
                    if(entry.Path.EndsWith(".tgv",StringComparison.OrdinalIgnoreCase)) pages[entry.Path.Replace('\\','/')]=(archive,entry);
                    if(entry.Path.EndsWith(".atlas",StringComparison.OrdinalIgnoreCase)) tables.Add((archive,entry));
                }
            }
            catch(IOException) { }
            catch(InvalidDataException) { }
        }
        foreach(var (archive,entry) in tables)
        {
            try
            {
                var table=new DescriptorTable(archive.ReadEntry(entry));
                var containers=new Dictionary<int,string>();
                foreach(var row in table.Read("TTextureSmallContainer","TTextureSmall"))
                {
                    if(row.Type=="TTextureSmallContainer")
                    {
                        var file=table.Text(row.Integer("TextureFileName"));
                        if(file!=null) containers[row.Index]=Path.ChangeExtension(file.Replace("ZZ:/","").Replace('\\','/'),".tgv");
                        continue;
                    }
                    var match=UnitIconPathRegex().Match(table.Text(row.Integer("TexturePartFileName"))??"");
                    if(!match.Success || !row.Values.TryGetValue("Container",out var reference) || reference.Length!=3 ||
                        !containers.TryGetValue(reference[1],out var path) || !pages.TryGetValue(path,out var page)) continue;
                    atlas._icons[match.Groups[1].Value]=new(page.Archive,page.Entry,row.Coordinate("MinUV",0),
                        row.Coordinate("MinUV",1),row.Coordinate("MaxUV",0),row.Coordinate("MaxUV",1));
                }
            }
            catch(InvalidDataException) { }
        }

        return atlas;
    }

    public RgbaImage? TryGetUnitPicture(string unitOrTextureKey)
    {
        if (string.IsNullOrWhiteSpace(unitOrTextureKey)) return null;

        var clean = unitOrTextureKey
            .Replace("'", string.Empty)
            .Replace("\"", string.Empty)
            .Trim();

        foreach (var prefix in new[] { "Texture_Button_Unit_", "Texture_Button_", "Descriptor_Unit_" })
        {
            if (clean.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[prefix.Length..];
            }
        }

        if (!_icons.TryGetValue(clean, out var icon))
        {
            return null;
        }

        var pageKey = $"{icon.Page.Path}|{icon.Page.Offset}";
        if (!_pageCache.TryGetValue(pageKey, out var page))
        {
            var rawTgv = icon.Archive.ReadEntry(icon.Page);
            page = DecodeTgv(rawTgv);
            if (_pageCache.Count >= 2) _pageCache.Clear();
            _pageCache[pageKey] = page;
        }

        var x0 = Math.Clamp((int)Math.Round(icon.MinU * page.Width), 0, page.Width);
        var y0 = Math.Clamp((int)Math.Round(icon.MinV * page.Height), 0, page.Height);
        var x1 = Math.Clamp((int)Math.Round(icon.MaxU * page.Width), 0, page.Width);
        var y1 = Math.Clamp((int)Math.Round(icon.MaxV * page.Height), 0, page.Height);
        if (x1 <= x0 || y1 <= y0) return null;

        var w = x1 - x0;
        var h = y1 - y0;
        var cropped = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            var srcOffset = ((y0 + y) * page.Width + x0) * 4;
            Buffer.BlockCopy(page.Pixels, srcOffset, cropped, y * w * 4, w * 4);
        }

        return new RgbaImage(w, h, cropped);
    }

    /// <summary>Decodes a WARNO .tgv texture's top mip (A8B8G8R8 zstd-compressed).</summary>
    private static DecodedPage DecodeTgv(byte[] tgv)
    {
        var width = BinaryPrimitives.ReadInt32LittleEndian(tgv.AsSpan(8, 4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(tgv.AsSpan(12, 4));
        var mips = BinaryPrimitives.ReadUInt16LittleEndian(tgv.AsSpan(0x18, 2));
        var formatLen = BinaryPrimitives.ReadUInt16LittleEndian(tgv.AsSpan(0x1A, 2));
        var format = Encoding.Latin1.GetString(tgv, 0x1C, formatLen);
        if (!format.StartsWith("A8B8G8R8", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsupported .tgv pixel format '{format}'.");
        }

        var offset = BinaryPrimitives.ReadInt32LittleEndian(tgv.AsSpan(0x38, 4));
        var size = BinaryPrimitives.ReadInt32LittleEndian(tgv.AsSpan(0x38 + 4 * mips, 4));
        if (tgv[offset] != (byte)'Z' || tgv[offset + 1] != (byte)'S' ||
            tgv[offset + 2] != (byte)'T' || tgv[offset + 3] != (byte)'D')
        {
            throw new InvalidDataException("Expected ZSTD-compressed .tgv mip.");
        }

        var rawSize = BinaryPrimitives.ReadInt32LittleEndian(tgv.AsSpan(offset + 4, 4));
        var pixels = NdfBinaryContainer.DecompressZstd(tgv.AsSpan(offset + 8, size - 8), rawSize);
        return new DecodedPage(width, height, pixels);
    }
}
