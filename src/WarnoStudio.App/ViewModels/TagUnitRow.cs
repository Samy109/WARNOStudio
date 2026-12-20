using CommunityToolkit.Mvvm.ComponentModel;

namespace WarnoStudio.App.ViewModels;

/// <summary>A unit in the Tags list, ticked when it carries the selected tag.</summary>
public sealed partial class TagUnitRow : ObservableObject
{
    private readonly Action<TagUnitRow> _changed;
    private bool _silent;

    public TagUnitRow(string name, string factory, Action<TagUnitRow> changed)
    {
        Name = name;
        Factory = factory;
        _changed = changed;
    }

    public string Name { get; }
    public string Factory { get; }

    /// <summary>The unit name without the Descriptor_Unit_ prefix, for reading.</summary>
    public string DisplayName => Name.StartsWith("Descriptor_Unit_", StringComparison.OrdinalIgnoreCase) ? Name["Descriptor_Unit_".Length..] : Name;

    [ObservableProperty] private bool _isMember;

    partial void OnIsMemberChanged(bool value)
    {
        if (!_silent) _changed(this);
    }

    /// <summary>Sets the tick without reporting it as a change (used when loading a tag or bulk edits).</summary>
    public void SetMember(bool value)
    {
        _silent = true;
        IsMember = value;
        _silent = false;
    }
}
