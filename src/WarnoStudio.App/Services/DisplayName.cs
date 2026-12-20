using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Data.Converters;

namespace WarnoStudio.App.Services;

/// <summary>Turns internal names (enum values, NDF codes) into words people read: WorkshopCompiled → Workshop mod.</summary>
public sealed partial class DisplayName : IValueConverter
{
    public static readonly DisplayName Instance = new();

    private static readonly Dictionary<string, string> Known = new(StringComparer.Ordinal)
    {
        ["EditableLocal"] = "Editable mod (SDK)",
        ["WorkshopCompiled"] = "Workshop mod",
        ["PercentChange"] = "Change by %",
        ["Multiply"] = "Multiply by",
        ["Add"] = "Add",
        ["Set"] = "Set to",
        ["CompleteUnit"] = "Complete unit",
        ["AppendListElement"] = "Add to list",
        ["AddPropertyToObject"] = "Add field",
        ["CloneObjectFromTemplate"] = "Copy object",
        ["SIZESMA"] = "Small",
        ["SIZEMED"] = "Medium",
        ["SIZELAR"] = "Large",
        ["DENSLOW"] = "Low",
        ["DENSMED"] = "Medium",
        ["DENSHIGH"] = "High",
        ["Inherit"] = "Same as the template",
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Of(value);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public static string Of(object? value)
    {
        var text = value?.ToString() ?? "";
        if (Known.TryGetValue(text, out var known)) return known;
        if (value is not Enum) return LeadingNumber().Replace(text, "");
        // PascalCase enum value → "Pascal case"
        var words = Words().Replace(text, " $1").Trim();
        return words.Length == 0 ? text : char.ToUpperInvariant(words[0]) + words[1..].ToLowerInvariant();
    }

    [GeneratedRegex(@"^\d+\.\s+")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex("(?<=[a-z0-9])([A-Z])")]
    private static partial Regex Words();
}
