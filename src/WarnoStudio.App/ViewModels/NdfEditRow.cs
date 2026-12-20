using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using WarnoStudio.Ndf;

namespace WarnoStudio.App.ViewModels;

/// <summary>
/// One field of the object open in Advanced NDF, with an editor that fits its type:
/// a number box for numbers, a dropdown for True/False and for fields with a known set of values, text otherwise.
/// </summary>
public sealed partial class NdfEditRow : ObservableObject
{
    private static readonly Regex Numeric = new(@"^([+-]?\d+(?:\.\d+)?(?:[Ee][+-]?\d+)?)(\s*\*\s*[A-Za-z_]\w*)?$", RegexOptions.CultureInvariant);

    public NdfEditRow(string file, string objectName, string path, string currentValue, RulePropertyOption? known)
    {
        File = file;
        ObjectName = objectName;
        Path = path;
        CurrentValue = currentValue;
        var m = Numeric.Match(currentValue.Trim());
        if (m.Success && decimal.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            Kind = EditKind.Number;
            _numberValue = n;
            Suffix = m.Groups[2].Value;
            WholeNumbers = !m.Groups[1].Value.Contains('.') && !m.Groups[1].Value.Contains('e', StringComparison.OrdinalIgnoreCase);
        }
        else if (known is { Kind: RuleValueKind.Boolean } || currentValue is "True" or "False")
        {
            Kind = EditKind.Choice;
            Choices = ["True", "False"];
        }
        else if (known is { Kind: RuleValueKind.Choice } && known.Values.Count > 1)
        {
            Kind = EditKind.Choice;
            Choices = known.Values.Contains(currentValue) ? known.Values : [currentValue, .. known.Values];
        }
        else
        {
            Kind = EditKind.Text;
        }
        _choiceValue = currentValue;
        _textValue = currentValue;
    }

    public enum EditKind { Number, Choice, Text }

    public string File { get; }
    public string ObjectName { get; }
    public string Path { get; }
    public string CurrentValue { get; }
    public EditKind Kind { get; }
    public string Suffix { get; } = "";
    public bool WholeNumbers { get; }
    public IReadOnlyList<string> Choices { get; } = [];

    /// <summary>The field's name without the module path in front, for a readable first column.</summary>
    public string ShortName => Path.Split('.').Last();
    public string Location => Path.Contains('.') ? Path[..Path.LastIndexOf('.')] : "";
    public bool HasLocation => Location.Length > 0;

    public bool IsNumber => Kind == EditKind.Number;
    public bool IsChoice => Kind == EditKind.Choice;
    public bool IsText => Kind == EditKind.Text;
    public decimal NumberIncrement => WholeNumbers ? 1 : 0.1m;

    [ObservableProperty] private decimal? _numberValue;
    [ObservableProperty] private string? _choiceValue;
    [ObservableProperty] private string _textValue;

    /// <summary>The value this project writes for the field, or null when the project leaves it alone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    private string? _overrideValue;

    public bool IsChanged => OverrideValue is not null;

    /// <summary>The editor's value as NDF text (a number keeps its unit, e.g. "* Metre").</summary>
    public string? EditedValue => Kind switch
    {
        EditKind.Number => NumberValue is { } n
            ? (WholeNumbers ? Math.Round(n).ToString(CultureInfo.InvariantCulture) : n.ToString("0.0###########", CultureInfo.InvariantCulture)) + Suffix
            : null,
        EditKind.Choice => ChoiceValue,
        _ => string.IsNullOrWhiteSpace(TextValue) ? null : TextValue.Trim()
    };

    /// <summary>Puts the editor back on the value in force: the project's value if it changes this field, else the file's.</summary>
    public void ResetEditor()
    {
        var value = OverrideValue ?? CurrentValue;
        var m = Numeric.Match(value.Trim());
        if (Kind == EditKind.Number && m.Success && decimal.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            NumberValue = n;
        ChoiceValue = value;
        TextValue = value;
    }
}
