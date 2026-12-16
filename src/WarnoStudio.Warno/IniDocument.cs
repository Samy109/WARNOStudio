namespace WarnoStudio.Warno;

/// <summary>
/// Lightweight, case-insensitive INI reader for WARNO Config.ini files.
/// </summary>
public sealed class IniDocument
{
    private readonly Dictionary<string, Dictionary<string, string>> _sections = new(StringComparer.OrdinalIgnoreCase);

    public static IniDocument Parse(string content)
    {
        var doc = new IniDocument();
        var currentSection = string.Empty;

        foreach (var rawLine in content.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                currentSection = line[1..^1].Trim();
                if (!doc._sections.ContainsKey(currentSection))
                {
                    doc._sections[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            if (!doc._sections.TryGetValue(currentSection, out var section))
            {
                section = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                doc._sections[currentSection] = section;
            }

            section[key] = value;
        }

        return doc;
    }

    public static IniDocument Load(string path) => Parse(File.ReadAllText(path));

    public string? Get(string section, string key) =>
        _sections.TryGetValue(section, out var map) && map.TryGetValue(key, out var val)
            ? val
            : null;

    public int GetInt(string section, string key, int fallback = 0) =>
        int.TryParse(Get(section, key)?.Split(';')[0], out var parsed) ? parsed : fallback;

    public IReadOnlyDictionary<string, string> GetSection(string section) =>
        _sections.TryGetValue(section, out var map)
            ? map
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public void Set(string section, string key, string value)
    {
        if (!_sections.TryGetValue(section, out var map))
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _sections[section] = map;
        }
        map[key] = value;
    }

    public void Save(string path)
    {
        var sb = new System.Text.StringBuilder();
        bool first = true;
        foreach (var (section, entries) in _sections)
        {
            if (!first) sb.AppendLine();
            first = false;
            if (!string.IsNullOrEmpty(section)) sb.Append('[').Append(section).AppendLine("]");
            foreach (var (k, v) in entries)
            {
                sb.Append(k).Append(" = ").AppendLine(v);
            }
        }
        File.WriteAllText(path, sb.ToString());
    }
}
