using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WarnoStudio.App.Services;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf;
using WarnoStudio.Warno;

namespace WarnoStudio.App.ViewModels;

public enum StudioSection
{
    Sources,
    Data,
    Scenarios,
    AiLogic,
    Build
}

public sealed record QuickNdfFile(string Title, string Path);

public sealed record AdditiveKindOption(AdditiveOperationKind Kind, string Display, string NameLabel, string ValueLabel, string Help)
{
    public override string ToString() => Display;
}

public sealed record NdfPropertyRow(string ObjectName, string PropertyName, string ValueText);
public sealed record NdfFileTab(string RelativePath, string Title, NdfDocument Document, bool IsLocalFile);

public sealed partial class StudioViewModel : ObservableObject
{
    private static readonly FileFilterSpec RulesFilter = new("WARNO Studio Rules Profile (*.warnorules.json)", ["*.warnorules.json", "*.json"]);
    private static readonly FileFilterSpec WmlGraphFilter = new("WarnoModLoader Graph (*.wmlgraph)", ["*.wmlgraph"]);
    private static readonly FileFilterSpec NdfFileFilter = new("WARNO NDF File (*.ndf)", ["*.ndf"]);

    private readonly ProjectStore _projectStore;
    private readonly BuildPlanner _buildPlanner;
    private readonly ModBuilderService _modBuilder;
    private readonly VanillaArchive _vanillaArchive;
    private readonly IFileDialogService _dialogs;
    private readonly ScenarioScanner _scenarioScanner = new();
    private readonly RuntimeLoaderService _runtimeLoader = new();
    private readonly RuntimeNodeCatalog _nodeCatalog = new();
    private readonly WarnoPaths? _warnoPaths;
    private readonly Action _onClose;
    private NdfDocument? _loadedNdfDocument;
    private UnitPictureAtlas? _unitAtlas;
    private BalanceRule? _editingRule;

    public ModProject Project { get; }
    public IReadOnlyList<InstalledMod> AvailableMods { get; }
    public IReadOnlyList<string> CommonNdfFiles {get;}
    public IReadOnlyList<BalanceRule> RulePresets => WarnoRulePresets.BuiltInPresets;
    public IReadOnlyList<RuleOperation> RuleOperations { get; } = Enum.GetValues<RuleOperation>();
    public IReadOnlyList<SkirmishGameMode> SkirmishModes { get; } = Enum.GetValues<SkirmishGameMode>();
    public IReadOnlyList<EntityArchetype> EntityArchetypes { get; } = Enum.GetValues<EntityArchetype>();
    public IReadOnlyList<AdditiveOperationKind> AdditiveKinds { get; } = Enum.GetValues<AdditiveOperationKind>();
    public IReadOnlyList<LogicGraph> RuntimeTemplates { get; } = RuntimeNodeCatalog.CreateStarterTemplates();
    public IReadOnlyList<RuntimeNodeDefinition> EasyWhenNodes => _nodeCatalog.PlainNodes.Where(n => n.Kind == LogicNodeKind.When).ToList();
    public IReadOnlyList<RuntimeNodeDefinition> EasyIfNodes => _nodeCatalog.PlainNodes.Where(n => n.Kind == LogicNodeKind.If).ToList();
    public IReadOnlyList<RuntimeNodeDefinition> EasyDoNodes => _nodeCatalog.PlainNodes.Where(n => n.Kind == LogicNodeKind.Do).ToList();

    [ObservableProperty]
    private string _projectName;

    [ObservableProperty]
    private StudioSection _activeSection;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    [ObservableProperty]
    private BuildPlan _currentPlan;

    // Layer 1: Sources & Merge Plan
    public ObservableCollection<SourceModEntry> SourceEntries { get; } = [];
    public ObservableCollection<FileMergeDecision> FilteredMergeDecisions { get; } = [];
    public ObservableCollection<string> MergePlanNotes { get; } = [];

    private MergePlanReport? _lastMergeReport;

    [ObservableProperty]
    private bool _isMergePlanBusy;

    [ObservableProperty]
    private bool _showConflictsOnly;

    [ObservableProperty]
    private string _mergePlanSearch = string.Empty;

    [ObservableProperty]
    private string _mergePlanSummary = "Not analyzed yet.";

    [ObservableProperty]
    private FileMergeDecision? _selectedMergeDecision;

    public string SelectedConflictDetail => SelectedMergeDecision is null
        ? "Click any row in the conflict table above to inspect details or promote a competing mod."
        : $"{SelectedMergeDecision.RelativePath}  •  {SelectedMergeDecision.Kind}  •  Winner: {SelectedMergeDecision.WinningMod}  •  {SelectedMergeDecision.Detail}";

    public bool CanPromoteCompetingMod => SelectedMergeDecision is { ParticipatingMods.Count: > 1 };

    // Layer 2: Units & Data (Simple | Advanced toggle)
    [ObservableProperty]
    private bool _isAdvancedNdfMode;

    // Interactive Rule Composer fields
    [ObservableProperty]
    private string _newRuleName = "Tank Health +25%";

    [ObservableProperty]
    private string _newRuleNdfPath = WarnoRulePresets.Units;

    [ObservableProperty]
    private string _newRuleFilter = "Factory:Tanks";

    [ObservableProperty]
    private string _newRuleProperty = "MaxPhysicalDamages";

    [ObservableProperty]
    private RuleOperation _newRuleOperation = RuleOperation.PercentChange;

    [ObservableProperty]
    private string _newRuleValueText = "25";

    // --- Rule composer dropdowns, filled from the selected NDF file (vanilla plus this project's source mods) ---
    public sealed record FilterKindOption(string Kind, string Display)
    {
        public override string ToString() => Display;
    }

    public IReadOnlyList<FilterKindOption> FilterKinds { get; } =
    [
        new(RuleCatalog.AllKind, "All objects in the file"),
        new(RuleCatalog.FactoryKind, "Factory"),
        new(RuleCatalog.TagKind, "Tag"),
        new(RuleCatalog.NameKind, "Unit / object"),
        new(RuleCatalog.ListKind, "Manual list"),
    ];

    private readonly Dictionary<string, RuleCatalog> _ruleCatalogs = new(StringComparer.OrdinalIgnoreCase);
    private bool _syncingRuleEditor;

    [ObservableProperty] private RuleCatalog? _ruleCatalog;
    [ObservableProperty] private bool _isRuleCatalogLoading;
    [ObservableProperty] private FilterKindOption? _selectedFilterKind;
    [ObservableProperty] private IReadOnlyList<RuleFilterOption> _filterValueOptions = [];
    [ObservableProperty] private RuleFilterOption? _selectedFilterValue;
    [ObservableProperty] private IReadOnlyList<RulePropertyOption> _propertyOptions = [];
    [ObservableProperty] private RulePropertyOption? _selectedRuleProperty;
    [ObservableProperty] private IReadOnlyList<RuleOperation> _availableRuleOperations = Enum.GetValues<RuleOperation>();
    [ObservableProperty] private decimal? _newRuleNumber = 25;
    [ObservableProperty] private string? _newRuleSetValue;

    public bool IsFilterValueVisible => SelectedFilterKind is { Kind: not RuleCatalog.AllKind };
    public bool IsNumberRuleValue => SelectedRuleProperty is null or { Kind: RuleValueKind.Number };
    public bool IsChoiceRuleValue => !IsNumberRuleValue;
    public IReadOnlyList<string> RuleChoiceValues => SelectedRuleProperty?.Values ?? [];
    public string RuleValueHint => SelectedRuleProperty switch
    {
        { Kind: RuleValueKind.Number } p => NewRuleOperation switch
        {
            RuleOperation.PercentChange => "Percent change, e.g. 25 or -10",
            RuleOperation.Multiply => "Multiplier, e.g. 1.5",
            RuleOperation.Add => $"Amount to add{(p.WholeNumbers ? " (whole numbers in the game data)" : "")}",
            _ => $"New value (game data ranges {p.Min:0.####} to {p.Max:0.####})"
        },
        { Kind: RuleValueKind.Boolean } => "True or False",
        { } p => $"One of the {p.Values.Count} values the game uses",
        _ => ""
    };

    partial void OnNewRuleNdfPathChanged(string value) => _ = LoadRuleCatalogAsync(value);

    /// <summary>What a file holds (objects, factories, tags, typed fields), read from vanilla and this project's source mods; cached per file.</summary>
    private async Task<RuleCatalog?> GetRuleCatalogAsync(string path)
    {
        var key = WarnoRulePresets.Canonical(path ?? "").Trim();
        if (key.Length == 0) return null;
        if (_ruleCatalogs.TryGetValue(key, out var cached)) return cached;
        var paths = _warnoPaths;
        var sources = Project.Sources.Entries.Where(e => e.Enabled && !string.IsNullOrWhiteSpace(e.LocalPath)).Select(e => e.LocalPath!).ToList();
        var catalog = await Task.Run(() =>
        {
            var texts = new List<string>();
            if (paths is not null)
            {
                try { texts.Add(_vanillaArchive.ReadText(paths, key)); } catch { }
            }
            foreach (var root in sources)
            {
                var file = Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(file)) texts.Add(File.ReadAllText(file));
            }
            return RuleCatalog.Build(texts);
        });
        _ruleCatalogs[key] = catalog;
        if (key.Equals(WarnoRulePresets.Units, StringComparison.OrdinalIgnoreCase))
        {
            OnPropertyChanged(nameof(UnitTemplateOptions));
            // The dropdown only selects an item that's in its list, and won't take the same value twice: set it again.
            var template = NewUnitTemplateName;
            Dispatcher.UIThread.Post(() => { NewUnitTemplateName = ""; NewUnitTemplateName = template; });
        }
        return catalog;
    }

    private async Task LoadRuleCatalogAsync(string path)
    {
        var key = WarnoRulePresets.Canonical(path ?? "").Trim();
        if (key.Length == 0) return;
        if (!_ruleCatalogs.TryGetValue(key, out var catalog))
        {
            IsRuleCatalogLoading = true;
            try
            {
                catalog = await GetRuleCatalogAsync(key);
                if (catalog is null) return;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not read {key} for the rule editor: {ex.Message}";
                return;
            }
            finally { IsRuleCatalogLoading = false; }
        }
        if (!WarnoRulePresets.Canonical(NewRuleNdfPath ?? "").Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return;
        RuleCatalog = catalog;
        PropertyOptions = catalog.Properties;
        SyncRuleEditorFromText();
    }

    /// <summary>Points the dropdowns at the rule currently in the text fields (from a preset, an edit or a manual list).</summary>
    private void SyncRuleEditorFromText()
    {
        _syncingRuleEditor = true;
        try
        {
            var filter = (NewRuleFilter ?? "").Trim();
            var colon = filter.IndexOf(':');
            var kind = filter.Length == 0 || filter.Equals("All", StringComparison.OrdinalIgnoreCase) ? RuleCatalog.AllKind
                : colon > 0 ? filter[..colon].Trim() : RuleCatalog.TagKind;
            var term = colon > 0 ? filter[(colon + 1)..].Trim() : filter;
            SelectedFilterKind = FilterKinds.FirstOrDefault(k => k.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)) ?? FilterKinds[0];
            FilterValueOptions = OptionsForFilterKind(SelectedFilterKind.Kind);
            SelectedFilterValue = SelectedFilterKind.Kind == RuleCatalog.AllKind ? null
                : FilterValueOptions.FirstOrDefault(o => o.Value.Equals(term, StringComparison.OrdinalIgnoreCase))
                  ?? FilterValueOptions.FirstOrDefault(o => term.Equals("Tank", StringComparison.OrdinalIgnoreCase) && o.Value == "Tanks"
                                                         || term.StartsWith("Reco", StringComparison.OrdinalIgnoreCase) && o.Value == "Recons");

            var property = (NewRuleProperty ?? "").Trim();
            var match = PropertyOptions.FirstOrDefault(p => p.Name.Equals(property, StringComparison.OrdinalIgnoreCase));
            if (match is null && property.Length > 0)
            {
                // A full path or a field this file doesn't have: keep it, as a number field, so the rule isn't lost.
                match = new RulePropertyOption(property, NewRuleSetValue is null ? RuleValueKind.Number : RuleValueKind.Choice, 0, false, null, null,
                    NewRuleSetValue is null ? [] : [NewRuleSetValue]);
                PropertyOptions = [match, .. PropertyOptions];
            }
            SelectedRuleProperty = match;
            ApplyPropertyKind();
            if (decimal.TryParse(NewRuleValueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) NewRuleNumber = n;
        }
        finally { _syncingRuleEditor = false; }
    }

    private IReadOnlyList<RuleFilterOption> OptionsForFilterKind(string kind) => kind switch
    {
        RuleCatalog.FactoryKind => RuleCatalog?.Factories ?? [],
        RuleCatalog.TagKind => ProjectTags
            .Where(t => !(RuleCatalog?.Tags ?? []).Any(g => g.Value.Equals(t.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(t => new RuleFilterOption(RuleCatalog.TagKind, t.Name, $"{t.Name}  (your tag, {t.ObjectNames.Count})", t.ObjectNames.Count) { Members = t.ObjectNames.ToList() })
            .Concat((RuleCatalog?.Tags ?? []).OrderByDescending(t => t.Count).ThenBy(t => t.Value, StringComparer.OrdinalIgnoreCase))
            .ToList(),
        RuleCatalog.NameKind => RuleCatalog?.Objects ?? [],
        RuleCatalog.ListKind => ManualLists
            .Where(l => WarnoRulePresets.Canonical(l.RelativeNdfPath).Equals(WarnoRulePresets.Canonical(NewRuleNdfPath ?? ""), StringComparison.OrdinalIgnoreCase))
            .Select(l => new RuleFilterOption(RuleCatalog.ListKind, l.Name, $"{l.Name}  ({l.ObjectNames.Count})", l.ObjectNames.Count)).ToList(),
        _ => []
    };

    partial void OnSelectedFilterKindChanged(FilterKindOption? value)
    {
        OnPropertyChanged(nameof(IsFilterValueVisible));
        if (_syncingRuleEditor || value is null) return;
        FilterValueOptions = OptionsForFilterKind(value.Kind);
        SelectedFilterValue = null;
        _syncingRuleEditor = true;
        NewRuleFilter = value.Kind == RuleCatalog.AllKind ? "" : "";
        _syncingRuleEditor = false;
        UpdateAutoRuleName();
    }

    partial void OnSelectedFilterValueChanged(RuleFilterOption? value)
    {
        if (_syncingRuleEditor || value is null) return;
        _syncingRuleEditor = true;
        NewRuleFilter = value.FilterText;
        _syncingRuleEditor = false;
        UpdateAutoRuleName();
    }

    partial void OnNewRuleFilterChanged(string value)
    {
        if (!_syncingRuleEditor && RuleCatalog is not null) SyncRuleEditorFromText();
    }

    partial void OnNewRulePropertyChanged(string value)
    {
        if (!_syncingRuleEditor && RuleCatalog is not null) SyncRuleEditorFromText();
    }

    partial void OnSelectedRulePropertyChanged(RulePropertyOption? value)
    {
        OnPropertyChanged(nameof(IsNumberRuleValue));
        OnPropertyChanged(nameof(IsChoiceRuleValue));
        OnPropertyChanged(nameof(RuleChoiceValues));
        OnPropertyChanged(nameof(RuleValueHint));
        // The value dropdown only selects an item that is in its list, and the binding won't push the same value twice.
        // Once the new list is in, set the value again (cleared first) so the dropdown shows it.
        Dispatcher.UIThread.Post(() =>
        {
            var current = NewRuleSetValue;
            if (current is null) return;
            var wasSyncing = _syncingRuleEditor;
            _syncingRuleEditor = true;
            NewRuleSetValue = null;
            NewRuleSetValue = current;
            _syncingRuleEditor = wasSyncing;
        });
        if (_syncingRuleEditor || value is null) return;
        _syncingRuleEditor = true;
        NewRuleProperty = value.Name;
        _syncingRuleEditor = false;
        ApplyPropertyKind();
        UpdateAutoRuleName();
    }

    /// <summary>Number fields allow every operation; True/False and choice fields can only be Set to one of their values.</summary>
    private void ApplyPropertyKind()
    {
        if (SelectedRuleProperty is null or { Kind: RuleValueKind.Number })
        {
            AvailableRuleOperations = Enum.GetValues<RuleOperation>();
            if (!_syncingRuleEditor) NewRuleSetValue = null;
        }
        else
        {
            AvailableRuleOperations = [RuleOperation.Set];
            NewRuleOperation = RuleOperation.Set;
            if (NewRuleSetValue is null || !SelectedRuleProperty.Values.Contains(NewRuleSetValue))
                NewRuleSetValue = SelectedRuleProperty.Values.FirstOrDefault();
        }
        OnPropertyChanged(nameof(RuleValueHint));
    }

    /// <summary>
    /// The Operation dropdown's selection. A ComboBox clears its selection to null while its list is swapped;
    /// that must not reach the (non-nullable) rule operation.
    /// </summary>
    public RuleOperation? SelectedRuleOperation
    {
        get => NewRuleOperation;
        set { if (value is { } op) NewRuleOperation = op; }
    }

    partial void OnNewRuleOperationChanged(RuleOperation value)
    {
        OnPropertyChanged(nameof(SelectedRuleOperation));
        OnPropertyChanged(nameof(RuleValueHint));
        UpdateAutoRuleName();
    }

    partial void OnNewRuleNumberChanged(decimal? value)
    {
        if (value is { } n) NewRuleValueText = n.ToString(CultureInfo.InvariantCulture);
        UpdateAutoRuleName();
    }

    partial void OnNewRuleSetValueChanged(string? value) => UpdateAutoRuleName();

    // The rule name follows the choices made until the user types a name of their own.
    private string? _autoRuleName;
    private bool _settingAutoRuleName;

    partial void OnNewRuleNameChanged(string value)
    {
        if (!_settingAutoRuleName) _autoRuleName = null;
    }

    private bool RuleNameIsAuto => _autoRuleName is not null && NewRuleName == _autoRuleName
                                   || string.IsNullOrWhiteSpace(NewRuleName)
                                   || RulePresets.Any(p => p.Name == NewRuleName);

    private void UpdateAutoRuleName()
    {
        if (_syncingRuleEditor || _editingRule is not null || !RuleNameIsAuto || string.IsNullOrWhiteSpace(NewRuleProperty)) return;
        var value = IsChoiceRuleValue ? $"= {NewRuleSetValue}" : NewRuleOperation switch
        {
            RuleOperation.PercentChange => $"{(NewRuleNumber >= 0 ? "+" : "")}{NewRuleNumber:0.####}%",
            RuleOperation.Multiply => $"×{NewRuleNumber:0.####}",
            RuleOperation.Add => $"{(NewRuleNumber >= 0 ? "+" : "")}{NewRuleNumber:0.####}",
            _ => $"= {NewRuleNumber:0.####}"
        };
        var target = SelectedFilterKind is { Kind: not RuleCatalog.AllKind } && SelectedFilterValue is { } f ? $" · {f.Kind}: {f.Value}" : " · all";
        _settingAutoRuleName = true;
        NewRuleName = _autoRuleName = $"{NewRuleProperty} {value}{target}";
        _settingAutoRuleName = false;
    }

    public ObservableCollection<BalanceRule> SimpleRules { get; } = [];

    // Live Preview results
    [ObservableProperty]
    private bool _isPreviewBusy;

    [ObservableProperty]
    private string _previewSummary = "Not run yet.";

    public ObservableCollection<RuleEditPreview> PreviewEdits { get; } = [];

    // Interactive Advanced NDF Browser, Custom File Picker & Multi-File Tabs
    [ObservableProperty]
    private string _selectedNdfFile = WarnoRulePresets.Units;

    [ObservableProperty]
    private string _ndfFileFilterQuery = string.Empty;

    [ObservableProperty]
    private string _ndfSearchQuery = string.Empty;

    [ObservableProperty]
    private string _ndfBrowserStatus = "Select or filter any of WARNO's NDF files (or browse a local .ndf) and click Load.";

    public ObservableCollection<string> FilteredNdfFiles { get; } = [];
    public ObservableCollection<NdfFileTab> OpenNdfTabs { get; } = [];

    [ObservableProperty]
    private NdfFileTab? _activeNdfTab;

    public bool HasOpenNdfTabs => OpenNdfTabs.Count > 0;

    [ObservableProperty]
    private string _newOverrideObject = string.Empty;

    [ObservableProperty]
    private string _newOverrideProperty = string.Empty;

    [ObservableProperty]
    private string _newOverrideValue = string.Empty;

    // --- Advanced NDF: open a file, find an object, change its values ---
    public IReadOnlyList<QuickNdfFile> QuickNdfFiles { get; } =
    [
        new("Units", WarnoRulePresets.Units),
        new("Ammunition", "GameData/Generated/Gameplay/Gfx/Ammunition.ndf"),
        new("Missiles", "GameData/Generated/Gameplay/Gfx/AmmunitionMissiles.ndf"),
        new("Weapons", "GameData/Generated/Gameplay/Gfx/WeaponDescriptor.ndf"),
        new("Buildings", "GameData/Generated/Gameplay/Gfx/BuildingDescriptors.ndf"),
    ];

    public ObservableCollection<NdfEditRow> PropertyEditRows { get; } = [];
    private List<NdfEditRow> _allEditRows = [];

    [ObservableProperty] private string _propertySearch = string.Empty;
    [ObservableProperty] private bool _showChangedFieldsOnly;
    [ObservableProperty] private string? _fileToOpen;
    [ObservableProperty] private bool _isNdfFileLoading;
    [ObservableProperty] private IReadOnlyList<NdfOverride> _overridesForOpenFile = [];
    [ObservableProperty] private IReadOnlyList<AdditiveOperation> _additivesForOpenFile = [];
    [ObservableProperty] private string _openFileChangesSummary = "Open a file to see this project's changes to it.";

    public bool HasLoadedNdfFile => _loadedNdfDocument is not null;
    public bool HasNoLoadedNdfFile => !HasLoadedNdfFile;
    public bool HasSelectedNdfObject => SelectedNdfObject is not null;
    public bool ShowPickObjectHint => HasLoadedNdfFile && !HasSelectedNdfObject;
    public string OpenNdfFileTitle => ActiveNdfTab?.Title ?? "";
    public bool HasOpenFileChanges => OverridesForOpenFile.Count + AdditivesForOpenFile.Count > 0;
    public IReadOnlyList<string> OpenFileObjectNames => _loadedNdfDocument?.Objects.Where(o => o.Name.Length > 0 && !o.IsAlias).Select(o => o.Name).ToList() ?? [];
    public IReadOnlyList<string> UnitTemplateOptions =>
        _ruleCatalogs.TryGetValue(WarnoRulePresets.Units, out var units)
            ? units.Objects.Select(o => o.Value).Where(n => n.StartsWith("Descriptor_Unit_", StringComparison.OrdinalIgnoreCase)).ToList()
            : [];

    partial void OnFileToOpenChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Equals(ActiveNdfTab?.RelativePath, StringComparison.OrdinalIgnoreCase)) return;
        _ = OpenNdfFileAsync(value);
    }

    [RelayCommand]
    private async Task OpenNdfFileAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        SelectedNdfFile = path;
        await LoadNdfFileAsync();
    }

    partial void OnPropertySearchChanged(string value) => ApplyEditRowFilter();
    partial void OnShowChangedFieldsOnlyChanged(bool value) => ApplyEditRowFilter();

    private void ApplyEditRowFilter()
    {
        PropertyEditRows.Clear();
        var q = PropertySearch.Trim();
        foreach (var row in _allEditRows)
        {
            if (ShowChangedFieldsOnly && !row.IsChanged) continue;
            if (q.Length > 0 && !row.Path.Contains(q, StringComparison.OrdinalIgnoreCase) && !row.CurrentValue.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            PropertyEditRows.Add(row);
        }
    }

    private async Task BuildEditRowsAsync(NdfObject obj)
    {
        var file = SelectedNdfFile.Trim();
        var catalog = await GetRuleCatalogAsync(file);
        if (!ReferenceEquals(SelectedNdfObject, obj)) return;
        var known = catalog?.Properties.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase) ?? [];
        // A list entry that only links to another object (ModulesDescriptors[3] = ~/TargetCoordinator...) is structure,
        // not a value to tune; it stays reachable through "Type a change by hand".
        static bool IsLink(NdfPropertyRow p) =>
            p.PropertyName.EndsWith(']') && (p.ValueText.StartsWith("~/") || p.ValueText.StartsWith("$/") || !p.ValueText.Contains(' ') && char.IsUpper(p.ValueText.FirstOrDefault()) && !p.ValueText.Contains('\''));
        _allEditRows = SelectedObjectProperties
            .Where(p => !IsLink(p))
            .Select(p => new NdfEditRow(file, obj.Name, p.PropertyName, p.ValueText, known.GetValueOrDefault(p.PropertyName.Split('.').Last())))
            .ToList();
        ApplyOverridesToRows();
        ApplyEditRowFilter();
    }

    private void ApplyOverridesToRows()
    {
        foreach (var row in _allEditRows)
        {
            row.OverrideValue = NdfOverrides.FirstOrDefault(o => o.Enabled && SameOverride(o, row.File, row.ObjectName, row.Path))?.NewValue;
            row.ResetEditor();
        }
    }

    private static bool SameOverride(NdfOverride o, string file, string obj, string path) =>
        WarnoRulePresets.Canonical(o.RelativeNdfPath).Equals(WarnoRulePresets.Canonical(file), StringComparison.OrdinalIgnoreCase) &&
        o.ObjectName.Equals(obj, StringComparison.OrdinalIgnoreCase) &&
        o.PropertyPath.Equals(path, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void ApplyEditRow(NdfEditRow? row)
    {
        if (row is null) return;
        var value = row.EditedValue;
        if (value is null) { StatusMessage = $"Enter a value for {row.ShortName} first."; return; }
        var existing = NdfOverrides.FirstOrDefault(o => SameOverride(o, row.File, row.ObjectName, row.Path));
        if (value == row.CurrentValue)
        {
            if (existing is not null) RemoveNdfOverride(existing);
            StatusMessage = $"{row.ObjectName}.{row.ShortName} is back to the game's value ({value}).";
            return;
        }
        if (existing is null)
        {
            existing = new NdfOverride { RelativeNdfPath = row.File, ObjectName = row.ObjectName, PropertyPath = row.Path, NewValue = value, OriginalValue = row.CurrentValue, Enabled = true };
            Project.Data.NdfOverrides.Add(existing);
            NdfOverrides.Add(existing);
        }
        else
        {
            existing.NewValue = value;
            existing.Enabled = true;
            var i = NdfOverrides.IndexOf(existing);
            NdfOverrides[i] = existing;
        }
        RefreshPlan();
        RefreshOpenFileChanges();
        StatusMessage = $"{row.ObjectName}.{row.ShortName}: {row.CurrentValue} → {value}";
    }

    [RelayCommand]
    private void ResetEditRow(NdfEditRow? row)
    {
        if (row is null) return;
        var existing = NdfOverrides.FirstOrDefault(o => SameOverride(o, row.File, row.ObjectName, row.Path));
        if (existing is not null) RemoveNdfOverride(existing);
        else row.ResetEditor();
    }

    [RelayCommand]
    private void GoToOverride(NdfOverride? ov)
    {
        if (ov is null || _loadedNdfDocument is null) return;
        var obj = _loadedNdfDocument.Objects.FirstOrDefault(o => o.Name.Equals(ov.ObjectName, StringComparison.OrdinalIgnoreCase));
        if (obj is null) { StatusMessage = $"{ov.ObjectName} isn't in the open file."; return; }
        NdfSearchQuery = "";
        SelectedNdfObject = obj;
        PropertySearch = ov.PropertyPath.Split('.').Last();
    }

    private void RefreshOpenFileChanges()
    {
        var file = WarnoRulePresets.Canonical(SelectedNdfFile ?? "");
        bool Here(string p) => WarnoRulePresets.Canonical(p).Equals(file, StringComparison.OrdinalIgnoreCase);
        OverridesForOpenFile = HasLoadedNdfFile ? NdfOverrides.Where(o => Here(o.RelativeNdfPath)).ToList() : [];
        AdditivesForOpenFile = HasLoadedNdfFile ? AdditiveOperations.Where(a => Here(a.RelativeNdfPath)).ToList() : [];
        var elsewhere = NdfOverrides.Count + AdditiveOperations.Count - OverridesForOpenFile.Count - AdditivesForOpenFile.Count;
        OpenFileChangesSummary = !HasLoadedNdfFile
            ? "Open a file to see this project's changes to it."
            : HasOpenFileChanges || elsewhere > 0
                ? $"{OverridesForOpenFile.Count} value change(s) and {AdditivesForOpenFile.Count} addition(s) in this file" + (elsewhere > 0 ? $"; {elsewhere} more in other files." : ".")
                : "No changes to this file yet. Pick an object, change a value and press Change.";
        OnPropertyChanged(nameof(HasOpenFileChanges));
        ApplyOverridesToRows();
        if (ShowChangedFieldsOnly) ApplyEditRowFilter();
    }

    private void RaiseNdfBrowserState()
    {
        OnPropertyChanged(nameof(HasLoadedNdfFile));
        OnPropertyChanged(nameof(HasNoLoadedNdfFile));
        OnPropertyChanged(nameof(HasSelectedNdfObject));
        OnPropertyChanged(nameof(ShowPickObjectHint));
        OnPropertyChanged(nameof(OpenNdfFileTitle));
        OnPropertyChanged(nameof(OpenFileObjectNames));
        OnPropertyChanged(nameof(SelectedNdfObjectName));
        OnPropertyChanged(nameof(SelectedNdfObjectType));
    }

    // Additions (clone / add a field / add to a list), with labels that say what each field is for.
    public IReadOnlyList<AdditiveKindOption> AdditiveKindOptions { get; } =
    [
        new(AdditiveOperationKind.AppendListElement, "Add an item to a list", "List field (e.g. TagSet)", "Item to add (e.g. 'HeavyTank')", "Adds one item to a list field of the chosen object."),
        new(AdditiveOperationKind.AddPropertyToObject, "Add a field to an object", "Field name", "Field value", "Adds a field the object doesn't have yet."),
        new(AdditiveOperationKind.CloneObjectFromTemplate, "Copy an object under a new name", "New object name", "(not used)", "Copies the chosen object as a new one; its GUID is regenerated."),
    ];

    [ObservableProperty] private AdditiveKindOption? _selectedAdditiveKindOption;

    partial void OnSelectedAdditiveKindOptionChanged(AdditiveKindOption? value)
    {
        if (value is not null) NewAdditiveKind = value.Kind;
        OnPropertyChanged(nameof(AdditiveNameLabel));
        OnPropertyChanged(nameof(AdditiveValueLabel));
        OnPropertyChanged(nameof(AdditiveHelp));
    }

    public string AdditiveNameLabel => SelectedAdditiveKindOption?.NameLabel ?? "Name";
    public string AdditiveValueLabel => SelectedAdditiveKindOption?.ValueLabel ?? "Value";
    public string AdditiveHelp => SelectedAdditiveKindOption?.Help ?? "";
    public string SelectedNdfObjectName => SelectedNdfObject?.Name ?? "";
    public string SelectedNdfObjectType => SelectedNdfObject?.TypeName ?? "";

    public ObservableCollection<NdfObject> FilteredNdfObjects { get; } = [];
    public ObservableCollection<NdfPropertyRow> SelectedObjectProperties { get; } = [];
    public ObservableCollection<NdfOverride> NdfOverrides { get; } = [];

    [ObservableProperty]
    private NdfObject? _selectedNdfObject;

    [ObservableProperty]
    private WriteableBitmap? _selectedUnitPortrait;

    // Create Complete Entity (multi-file archetype + options)
    [ObservableProperty]
    private EntityArchetype _selectedEntityArchetype = EntityArchetype.CompleteUnit;

    [ObservableProperty]
    private string _newUnitTemplateName = "Descriptor_Unit_M1A1_Abrams_US";

    [ObservableProperty]
    private string _newUnitCoalition="Inherit";
    public string[] CoalitionOptions { get; }=["Inherit","NATO","PACT"];

    [ObservableProperty]
    private string _newUnitName = "M1A2_Custom_US";

    [ObservableProperty]
    private string _newUnitCostText = "260";

    [ObservableProperty]
    private string _newUnitHealthText = "12";

    [ObservableProperty]
    private string _newUnitSpeedText = "72";

    [ObservableProperty]
    private string _newUnitWeaponName = "120mm_M256";

    [ObservableProperty]
    private string _newUnitWeaponRangeText = "2275";

    // Manual Unit Lists + Additive Operations
    [ObservableProperty]
    private string _newManualListName = "My Heavy Tanks";

    [ObservableProperty]
    private ManualObjectList? _selectedManualList;

    [ObservableProperty]
    private AdditiveOperationKind _newAdditiveKind = AdditiveOperationKind.AppendListElement;

    [ObservableProperty]
    private string _newAdditiveTarget = string.Empty;

    [ObservableProperty]
    private string _newAdditiveNewNameOrProp = "TagSet";

    [ObservableProperty]
    private string _newAdditiveValue = "'HeavyTank'";

    public ObservableCollection<ManualObjectList> ManualLists { get; } = [];
    public ObservableCollection<AdditiveOperation> AdditiveOperations { get; } = [];
    public ObservableCollection<IntegrityIssue> IntegrityIssues { get; } = [];

    // Layer 3: Scenarios & Per-Zone Tuning
    public ObservableCollection<DiscoveredScenario> DiscoveredScenarios { get; } = [];
    public ObservableCollection<ScenarioEntry> Scenarios { get; } = [];
    public ObservableCollection<ScenarioZoneOverride> DiscoveredScenarioZones { get; } = [];

    [ObservableProperty]
    private DiscoveredScenario? _selectedDiscoveredScenario;

    [ObservableProperty]
    private string _newScenarioLobbyName = string.Empty;

    [ObservableProperty]
    private SkirmishGameMode _newScenarioMode = SkirmishGameMode.Destruction;

    [ObservableProperty]
    private string _newScenarioPlayersText = "4";

    [ObservableProperty]
    private string _newScenarioZoneScaleText = "100";

    public IReadOnlyList<string> ScenarioMapSizes { get; } = ["SIZESMA", "SIZEMED", "SIZELAR"];
    public IReadOnlyList<string> ScenarioDensities { get; } = ["DENSLOW", "DENSMED", "DENSHIGH"];
    public ObservableCollection<string> ScenarioEnvironmentOptions { get; } = ["Auto (Source)"];

    [ObservableProperty]
    private string _newScenarioMapSize = "SIZEMED";

    [ObservableProperty]
    private string _newScenarioDensity = "DENSMED";

    [ObservableProperty]
    private bool _newScenarioHasRivers;

    [ObservableProperty]
    private string _newScenarioEnvironment = "Auto (Source)";

    [ObservableProperty]
    private string _scenarioScanStatus = "Press Scan installed maps to list the skirmish maps you have.";

    // Layer 4: Runtime Mod Loader (Full WarnoModLoader Framework)
    [ObservableProperty]
    private bool _aiLogicEnabled;

    [ObservableProperty]
    private bool _showAllLoaderHooks;

    [ObservableProperty]
    private string _nodeCatalogSearch = string.Empty;

    [ObservableProperty]
    private LogicGraph? _selectedRuntimeGraph;

    [ObservableProperty]
    private LogicNode? _selectedCanvasNode;

    [ObservableProperty]
    private int _canvasRevision;

    [ObservableProperty]
    private string _editNodeParamKey = string.Empty;

    [ObservableProperty]
    private string _editNodeParamValue = string.Empty;

    // Easy Builder wizard fields
    [ObservableProperty]
    private RuntimeNodeDefinition? _easyWhenSelected;

    [ObservableProperty]
    private RuntimeNodeDefinition? _easyIfSelected;

    [ObservableProperty]
    private string _easyIfValueText = "10";

    [ObservableProperty]
    private RuntimeNodeDefinition? _easyDoSelected;

    [ObservableProperty]
    private string _gameLogText = "Click 'Read Game Log' after running a single-player match in WARNO.";

    [ObservableProperty]
    private string _loaderStatusText = string.Empty;

    public ObservableCollection<LogicGraph> AiGraphs { get; } = [];
    public ObservableCollection<RuntimeNodeDefinition> FilteredCatalogNodes { get; } = [];
    public ObservableCollection<LogicNode> SelectedGraphNodes { get; } = [];

    // Layer 5: Build Execution
    [ObservableProperty]
    private bool _isBuilding;

    public ObservableCollection<string> BuildLogs { get; } = [];

    public bool IsSourcesActive => ActiveSection == StudioSection.Sources;
    public bool IsDataActive => ActiveSection == StudioSection.Data;
    public bool IsScenariosActive => ActiveSection == StudioSection.Scenarios;
    public bool IsAiLogicActive => ActiveSection == StudioSection.AiLogic;
    public bool IsBuildActive => ActiveSection == StudioSection.Build;

    public bool IsSimpleDataMode => !IsAdvancedNdfMode && !IsTagsMode;

    // Empty states: each list shows a short explanation instead of a bare box when it has nothing yet.
    public bool HasSourceEntries => SourceEntries.Count > 0;
    public bool HasNoSourceEntries => SourceEntries.Count == 0;
    public bool HasMergeDecisions => FilteredMergeDecisions.Count > 0 || MergePlanNotes.Count > 0;
    public bool HasNoMergeDecisions => !HasMergeDecisions;
    public bool HasSimpleRules => SimpleRules.Count > 0;
    public bool HasNoSimpleRules => SimpleRules.Count == 0;
    public bool HasPreviewEdits => PreviewEdits.Count > 0;
    public bool HasNoPreviewEdits => PreviewEdits.Count == 0;
    public bool HasScenarios => Scenarios.Count > 0;
    public bool HasNoScenarios => Scenarios.Count == 0;
    public bool HasDiscoveredScenarios => DiscoveredScenarios.Count > 0;
    public bool HasNoDiscoveredScenarios => DiscoveredScenarios.Count == 0;
    public bool HasScenarioZones => DiscoveredScenarioZones.Count > 0;
    public bool HasGraphs => AiGraphs.Count > 0;
    public bool HasNoGraphs => AiGraphs.Count == 0;
    public bool HasBuildLogs => BuildLogs.Count > 0;
    public bool HasNoBuildLogs => BuildLogs.Count == 0;
    public bool HasIntegrityIssues => IntegrityIssues.Count > 0;

    private void WatchEmptyStates()
    {
        void Watch(System.Collections.Specialized.INotifyCollectionChanged c, params string[] names) =>
            c.CollectionChanged += (_, _) => { foreach (var n in names) OnPropertyChanged(n); };
        Watch(SourceEntries, nameof(HasSourceEntries), nameof(HasNoSourceEntries));
        SourceEntries.CollectionChanged += (_, _) => RefreshSourceStatusNotes();
        RefreshSourceStatusNotes();
        Watch(FilteredMergeDecisions, nameof(HasMergeDecisions), nameof(HasNoMergeDecisions));
        Watch(MergePlanNotes, nameof(HasMergeDecisions), nameof(HasNoMergeDecisions));
        Watch(SimpleRules, nameof(HasSimpleRules), nameof(HasNoSimpleRules));
        Watch(PreviewEdits, nameof(HasPreviewEdits), nameof(HasNoPreviewEdits));
        Watch(Scenarios, nameof(HasScenarios), nameof(HasNoScenarios));
        Watch(DiscoveredScenarios, nameof(HasDiscoveredScenarios), nameof(HasNoDiscoveredScenarios));
        Watch(DiscoveredScenarioZones, nameof(HasScenarioZones));
        Watch(AiGraphs, nameof(HasGraphs), nameof(HasNoGraphs));
        Watch(BuildLogs, nameof(HasBuildLogs), nameof(HasNoBuildLogs));
        Watch(IntegrityIssues, nameof(HasIntegrityIssues));
        Watch(ProjectTags, nameof(HasNoTags));
    }

    /// <summary>Mods built for an older WARNO: what the build will do with each.</summary>
    public ObservableCollection<string> SourceStatusNotes { get; } = [];
    public bool HasSourceStatusNotes => SourceStatusNotes.Count > 0;

    private void RefreshSourceStatusNotes()
    {
        SourceStatusNotes.Clear();
        if (_warnoPaths is not null && MergePlannerService.DetectInstalledRevision(_warnoPaths.WarnoRoot) is int installed)
            foreach (var entry in SourceEntries.Where(e => e.Kind != SourceModKind.EditableLocal && e.LocalPath is not null))
            {
                var ini = Path.Combine(entry.LocalPath!, "Config.ini");
                int rev;
                try { rev = File.Exists(ini) ? IniDocument.Load(ini).GetInt("Properties", "ModGenVersion", -1) : -1; }
                catch { continue; }
                if (rev <= 0 || rev == installed) continue;
                var canCarry = ModRebaserService.FindVanillaNdfArchive(_warnoPaths.WarnoRoot, rev, exactOnly: true) is not null &&
                               Directory.Exists(Path.Combine(entry.LocalPath!, "Gen", "NDF"));
                SourceStatusNotes.Add(canCarry
                    ? $"{entry.ModName} was made for an older WARNO ({rev}; you have {installed}). When you build, Studio finds exactly what it changes and carries only that onto the current game, so nothing Eugen changed since is undone."
                    : $"{entry.ModName} was made for an older WARNO ({rev}; you have {installed}), and that version's game data isn't on this PC, so its changes can't be carried over. Remove it until its author updates it.");
            }
        OnPropertyChanged(nameof(HasSourceStatusNotes));
    }

    [ObservableProperty] private string _installedModSearch = "";
    public IReadOnlyList<InstalledMod> FilteredAvailableMods => string.IsNullOrWhiteSpace(InstalledModSearch)
        ? AvailableMods
        : AvailableMods.Where(m => m.Name.Contains(InstalledModSearch.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
    partial void OnInstalledModSearchChanged(string value) => OnPropertyChanged(nameof(FilteredAvailableMods));

    [ObservableProperty] private bool _isTagsMode;

    // The three-way switch at the top of Units & Data.
    public bool IsRulesModeSelected
    {
        get => IsSimpleDataMode;
        set { if (value) { IsAdvancedNdfMode = false; IsTagsMode = false; } }
    }
    public bool IsTagsModeSelected
    {
        get => IsTagsMode;
        set { if (value) { IsAdvancedNdfMode = false; IsTagsMode = true; } }
    }
    public bool IsEditModeSelected
    {
        get => IsAdvancedNdfMode && !IsTagsMode;
        set { if (value) { IsTagsMode = false; IsAdvancedNdfMode = true; } }
    }

    partial void OnIsTagsModeChanged(bool value)
    {
        RaiseDataModeState();
        if (value) _ = LoadTagUnitsAsync();
    }

    private void RaiseDataModeState()
    {
        OnPropertyChanged(nameof(IsSimpleDataMode));
        OnPropertyChanged(nameof(IsRulesModeSelected));
        OnPropertyChanged(nameof(IsTagsModeSelected));
        OnPropertyChanged(nameof(IsEditModeSelected));
    }

    // --- Tags: name a group of units; the tag is written into their TagSet at build time ---
    public ObservableCollection<ProjectTag> ProjectTags { get; } = [];
    public ObservableCollection<TagUnitRow> TagUnitRows { get; } = [];
    private List<TagUnitRow> _allTagUnitRows = [];

    [ObservableProperty] private ProjectTag? _selectedProjectTag;
    [ObservableProperty] private string _newTagName = "";
    [ObservableProperty] private string _tagUnitSearch = "";
    [ObservableProperty] private bool _tagShowMembersOnly;
    [ObservableProperty] private FilterKindOption? _tagFilterKind;
    [ObservableProperty] private IReadOnlyList<RuleFilterOption> _tagFilterValueOptions = [];
    [ObservableProperty] private RuleFilterOption? _tagFilterValue;
    [ObservableProperty] private bool _isTagUnitsLoading;

    public IReadOnlyList<FilterKindOption> TagFilterKinds => FilterKinds.Where(k => k.Kind is RuleCatalog.AllKind or RuleCatalog.FactoryKind or RuleCatalog.TagKind).ToList();
    public bool HasSelectedTag => SelectedProjectTag is not null;
    public bool HasNoTags => ProjectTags.Count == 0;
    public bool IsTagFilterValueVisible => TagFilterKind is { Kind: not RuleCatalog.AllKind };
    public string SelectedTagSummary => SelectedProjectTag is { } t
        ? $"{t.ObjectNames.Count} unit(s) carry '{t.Name}'. Rules can target them with Apply To → Tag → {t.Name}."
        : "";
    public string TagUnitListSummary => SelectedProjectTag is null ? "" : $"Showing {TagUnitRows.Count} of {_allTagUnitRows.Count} units";

    private async Task LoadTagUnitsAsync()
    {
        if (_allTagUnitRows.Count > 0) { ApplyTagUnitFilter(); return; }
        IsTagUnitsLoading = true;
        try
        {
            var catalog = await GetRuleCatalogAsync(WarnoRulePresets.Units);
            if (catalog is null) return;
            var factoryOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in catalog.Factories) foreach (var m in f.Members) factoryOf[m] = f.Value;
            _allTagUnitRows = catalog.Objects
                .Where(o => o.Value.StartsWith("Descriptor_Unit_", StringComparison.OrdinalIgnoreCase) || factoryOf.ContainsKey(o.Value))
                .Select(o => new TagUnitRow(o.Value, factoryOf.GetValueOrDefault(o.Value) ?? "", OnTagMembershipChanged))
                .ToList();
            TagFilterKind ??= TagFilterKinds[0];
            SyncTagRows();
        }
        finally { IsTagUnitsLoading = false; }
    }

    partial void OnSelectedProjectTagChanged(ProjectTag? value)
    {
        OnPropertyChanged(nameof(HasSelectedTag));
        OnPropertyChanged(nameof(SelectedTagSummary));
        if (_suppressTagSelection) return;
        NewTagName = value?.Name ?? "";
        SyncTagRows();
    }

    /// <summary>Ticks the units that carry the selected tag, then re-applies the list filter.</summary>
    private void SyncTagRows()
    {
        var members = SelectedProjectTag?.ObjectNames.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        foreach (var row in _allTagUnitRows) row.SetMember(members.Contains(row.Name));
        ApplyTagUnitFilter();
    }

    partial void OnTagUnitSearchChanged(string value) => ApplyTagUnitFilter();
    partial void OnTagShowMembersOnlyChanged(bool value) => ApplyTagUnitFilter();
    partial void OnTagFilterValueChanged(RuleFilterOption? value) => ApplyTagUnitFilter();

    partial void OnTagFilterKindChanged(FilterKindOption? value)
    {
        OnPropertyChanged(nameof(IsTagFilterValueVisible));
        TagFilterValueOptions = value is null ? [] : OptionsForFilterKind(value.Kind);
        TagFilterValue = null;
        ApplyTagUnitFilter();
    }

    private void ApplyTagUnitFilter()
    {
        TagUnitRows.Clear();
        if (SelectedProjectTag is null) { OnPropertyChanged(nameof(TagUnitListSummary)); return; }
        var q = TagUnitSearch.Trim();
        HashSet<string>? allowed = TagFilterKind is { Kind: not RuleCatalog.AllKind } && TagFilterValue is { } f
            ? (f.Members.Count > 0 ? f.Members.ToHashSet(StringComparer.OrdinalIgnoreCase)
               : ProjectTags.FirstOrDefault(t => t.Name.Equals(f.Value, StringComparison.OrdinalIgnoreCase))?.ObjectNames.ToHashSet(StringComparer.OrdinalIgnoreCase))
            : null;
        foreach (var row in _allTagUnitRows)
        {
            if (TagShowMembersOnly && !row.IsMember) continue;
            if (allowed is not null && !allowed.Contains(row.Name)) continue;
            if (q.Length > 0 && !row.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            TagUnitRows.Add(row);
        }
        OnPropertyChanged(nameof(TagUnitListSummary));
    }

    private void OnTagMembershipChanged(TagUnitRow row)
    {
        if (SelectedProjectTag is not { } tag) return;
        var has = tag.ObjectNames.Contains(row.Name, StringComparer.OrdinalIgnoreCase);
        if (row.IsMember && !has) tag.ObjectNames.Add(row.Name);
        else if (!row.IsMember && has) tag.ObjectNames.RemoveAll(n => n.Equals(row.Name, StringComparison.OrdinalIgnoreCase));
        TagsChanged();
    }

    private void TagsChanged()
    {
        OnPropertyChanged(nameof(SelectedTagSummary));
        OnPropertyChanged(nameof(HasNoTags));
        var i = SelectedProjectTag is null ? -1 : ProjectTags.IndexOf(SelectedProjectTag);
        if (i >= 0) { var t = ProjectTags[i]; _suppressTagSelection = true; ProjectTags[i] = t; SelectedProjectTag = t; _suppressTagSelection = false; }
        RefreshPlan();
    }

    private bool _suppressTagSelection;

    [RelayCommand]
    private void CreateTag()
    {
        var name = NewTagName.Trim();
        if (!ProjectTag.IsValidName(name)) { StatusMessage = "A tag name uses letters, digits and _ only, and starts with a letter (e.g. HeavyTank)."; return; }
        if (ProjectTags.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) { StatusMessage = $"There's already a tag called {name}."; return; }
        var tag = new ProjectTag { Name = name, Enabled = true };
        Project.Data.Tags.Add(tag);
        ProjectTags.Add(tag);
        SelectedProjectTag = tag;
        OnPropertyChanged(nameof(HasNoTags));
        RefreshPlan();
        StatusMessage = $"Created tag {name}. Tick the units that should carry it.";
    }

    [RelayCommand]
    private void RenameSelectedTag()
    {
        if (SelectedProjectTag is not { } tag) return;
        var name = NewTagName.Trim();
        if (!ProjectTag.IsValidName(name)) { StatusMessage = "A tag name uses letters, digits and _ only, and starts with a letter."; return; }
        if (ProjectTags.Any(t => t != tag && t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) { StatusMessage = $"There's already a tag called {name}."; return; }
        var old = tag.Name;
        tag.Name = name;
        foreach (var rule in SimpleRules.Where(r => r.TargetFilter.Equals($"Tag:{old}", StringComparison.OrdinalIgnoreCase)))
            rule.TargetFilter = $"Tag:{name}";
        TagsChanged();
        StatusMessage = $"Renamed tag {old} to {name}; rules that used it were updated.";
    }

    [RelayCommand]
    private void DeleteTag(ProjectTag? tag)
    {
        if (tag is null) return;
        Project.Data.Tags.Remove(tag);
        ProjectTags.Remove(tag);
        if (SelectedProjectTag == tag) SelectedProjectTag = ProjectTags.FirstOrDefault();
        OnPropertyChanged(nameof(HasNoTags));
        RefreshPlan();
        StatusMessage = $"Deleted tag {tag.Name}.";
    }

    [RelayCommand]
    private void TagAllShown() => SetShownMembership(true);

    [RelayCommand]
    private void UntagAllShown() => SetShownMembership(false);

    private void SetShownMembership(bool member)
    {
        if (SelectedProjectTag is not { } tag) return;
        var names = tag.ObjectNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in TagUnitRows)
        {
            row.SetMember(member);
            if (member) names.Add(row.Name); else names.Remove(row.Name);
        }
        tag.ObjectNames = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        TagsChanged();
        if (TagShowMembersOnly) ApplyTagUnitFilter();
        StatusMessage = $"{tag.Name} is now on {tag.ObjectNames.Count} unit(s).";
    }
    public bool CanRunBuild => !IsBuilding && _warnoPaths is not null;
    public string CompatibilityBadge => Project.RequiresRuntimeLoader || (_warnoPaths!=null && _runtimeLoader.IsInstalled(_warnoPaths))
        ? "Single-Player (WarnoModLoader)"
        : "Standard mod (runtime loader not detected)";

    public StudioViewModel(
        ModProject project,
        ProjectStore projectStore,
        BuildPlanner buildPlanner,
        ModBuilderService modBuilder,
        VanillaArchive vanillaArchive,
        IFileDialogService dialogs,
        WarnoPaths? warnoPaths,
        IReadOnlyList<InstalledMod> availableMods,
        StudioSection initialSection,
        Action onClose)
    {
        Project = project;
        _projectStore = projectStore;
        _buildPlanner = buildPlanner;
        _modBuilder = modBuilder;
        _vanillaArchive = vanillaArchive;
        _dialogs = dialogs;
        _warnoPaths = warnoPaths;
        CommonNdfFiles=warnoPaths!=null && VanillaArchive.Exists(warnoPaths)
            ? vanillaArchive.ListNdfFiles(warnoPaths) : WarnoRulePresets.CommonNdfFiles;
        ApplyNdfFileListFilter();
        AvailableMods = availableMods;
        _onClose = onClose;

        _projectName = project.Name;
        _activeSection = initialSection;
        _aiLogicEnabled = project.AiLogic.Enabled;

        foreach (var entry in project.Sources.Entries) SourceEntries.Add(entry);
        foreach (var rule in project.Data.SimpleRules) SimpleRules.Add(rule);
        foreach (var ov in project.Data.NdfOverrides) NdfOverrides.Add(ov);
        foreach (var ml in project.Data.ManualLists) ManualLists.Add(ml);
        foreach (var add in project.Data.AdditiveOperations) AdditiveOperations.Add(add);
        foreach (var tag in project.Data.Tags) ProjectTags.Add(tag);
        _selectedProjectTag = ProjectTags.FirstOrDefault();
        foreach (var sc in project.Scenarios.Entries) Scenarios.Add(sc);
        foreach (var g in project.AiLogic.Graphs) AiGraphs.Add(g);

        _selectedManualList = ManualLists.FirstOrDefault();

        _selectedRuntimeGraph = AiGraphs.FirstOrDefault();
        _easyWhenSelected = EasyWhenNodes.FirstOrDefault();
        _easyIfSelected = EasyIfNodes.FirstOrDefault();
        _easyDoSelected = EasyDoNodes.FirstOrDefault();
        RefreshSelectedGraphNodes();
        ApplyNodeCatalogFilter();
        RefreshLoaderStatus();
        _ = LoadRuleCatalogAsync(NewRuleNdfPath);
        WatchEmptyStates();
        _selectedAdditiveKindOption = AdditiveKindOptions.FirstOrDefault(o => o.Kind == NewAdditiveKind);

        _currentPlan = _buildPlanner.Plan(Project);
        Observe(SourceEntries);
        Observe(SimpleRules);
        Observe(NdfOverrides);
        Observe(AdditiveOperations);
        Observe(Scenarios);
        Observe(AiGraphs);
    }

    private int revision;
    private void Observe<T>(ObservableCollection<T> items) where T:ProjectEntry
    {
        foreach(var item in items) item.EnabledChanged+=RefreshPlan;
        items.CollectionChanged+=(_,change)=>{
            if(change.OldItems!=null) foreach(T entry in change.OldItems) entry.EnabledChanged-=RefreshPlan;
            if(change.NewItems!=null) foreach(T entry in change.NewItems) entry.EnabledChanged+=RefreshPlan;
            RefreshPlan();
        };
    }

    partial void OnProjectNameChanged(string value)
    {
        Project.Name = value;
        RefreshPlan();
    }

    partial void OnActiveSectionChanged(StudioSection value)
    {
        OnPropertyChanged(nameof(IsSourcesActive));
        OnPropertyChanged(nameof(IsDataActive));
        OnPropertyChanged(nameof(IsScenariosActive));
        OnPropertyChanged(nameof(IsAiLogicActive));
        OnPropertyChanged(nameof(IsBuildActive));

        if (value == StudioSection.Build)
        {
            RefreshPlan();
        }
    }

    partial void OnIsAdvancedNdfModeChanged(bool value) => RaiseDataModeState();

    partial void OnAiLogicEnabledChanged(bool value)
    {
        Project.AiLogic.Enabled = value;
        RefreshPlan();
    }

    public bool IsAnyBusy => IsBuilding || IsMergePlanBusy || IsPreviewBusy;

    [ObservableProperty]
    private double _buildProgress;

    public string BuildProgressText => $"{BuildProgress * 100:0}%";
    public bool IsIndeterminateBusy => IsAnyBusy && !IsBuilding;

    partial void OnBuildProgressChanged(double value) => OnPropertyChanged(nameof(BuildProgressText));

    partial void OnIsBuildingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRunBuild));
        OnPropertyChanged(nameof(IsAnyBusy));
        OnPropertyChanged(nameof(IsIndeterminateBusy));
    }

    partial void OnIsMergePlanBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAnyBusy));
        OnPropertyChanged(nameof(IsIndeterminateBusy));
    }

    partial void OnIsPreviewBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAnyBusy));
        OnPropertyChanged(nameof(IsIndeterminateBusy));
    }

    partial void OnSelectedNdfFileChanged(string value)
    {
        if (ActiveNdfTab is not null && ActiveNdfTab.RelativePath.Equals(value, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _loadedNdfDocument=null;
        SelectedNdfObject=null;
        FilteredNdfObjects.Clear();
        SelectedObjectProperties.Clear();
        NewOverrideObject=NewOverrideProperty=NewOverrideValue=string.Empty;
    }

    partial void OnNdfFileFilterQueryChanged(string value) => ApplyNdfFileListFilter();

    partial void OnSelectedMergeDecisionChanged(FileMergeDecision? value)
    {
        OnPropertyChanged(nameof(SelectedConflictDetail));
        OnPropertyChanged(nameof(CanPromoteCompetingMod));
    }

    private void ApplyNdfFileListFilter()
    {
        FilteredNdfFiles.Clear();
        var q = NdfFileFilterQuery.Trim();
        var matches = string.IsNullOrEmpty(q)
            ? CommonNdfFiles.Take(200)
            : CommonNdfFiles.Where(f => f.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(200);
        foreach (var f in matches) FilteredNdfFiles.Add(f);
        if (FilteredNdfFiles.Count > 0 && !FilteredNdfFiles.Contains(SelectedNdfFile))
        {
            if (!string.IsNullOrEmpty(q)) SelectedNdfFile = FilteredNdfFiles[0];
        }
    }

    partial void OnNdfSearchQueryChanged(string value) => ApplyNdfObjectFilter();

    partial void OnShowConflictsOnlyChanged(bool value) => ApplyMergePlanFilter();

    partial void OnMergePlanSearchChanged(string value) => ApplyMergePlanFilter();

    partial void OnShowAllLoaderHooksChanged(bool value) => ApplyNodeCatalogFilter();

    partial void OnNodeCatalogSearchChanged(string value) => ApplyNodeCatalogFilter();

    partial void OnSelectedDiscoveredScenarioChanged(DiscoveredScenario? value)
    {
        DiscoveredScenarioZones.Clear();
        if (value is null) return;
        NewScenarioMode = value.OtherMode;
        NewScenarioLobbyName = value.SuggestedLobbyName();
        NewScenarioPlayersText = value.DefaultPlayerSlots.ToString(CultureInfo.InvariantCulture);

        var meta = _scenarioScanner.ReadMetadata(value.DefinitionDatPath);
        NewScenarioMapSize = meta.MapSize;
        NewScenarioDensity = meta.Density;
        NewScenarioHasRivers = meta.HasRivers;
        ScenarioEnvironmentOptions.Clear();
        ScenarioEnvironmentOptions.Add("Auto (Source)");
        foreach (var env in meta.Environments)
        {
            if (!ScenarioEnvironmentOptions.Contains(env)) ScenarioEnvironmentOptions.Add(env);
        }
        NewScenarioEnvironment = "Auto (Source)";

        foreach (var zone in _scenarioScanner.ReadZones(value.DetailsDatPath))
        {
            DiscoveredScenarioZones.Add(zone);
        }
    }

    partial void OnSelectedRuntimeGraphChanged(LogicGraph? value)
    {
        SelectedCanvasNode = value?.Nodes.FirstOrDefault();
        RefreshSelectedGraphNodes();
        CanvasRevision++;
    }

    partial void OnSelectedCanvasNodeChanged(LogicNode? value)
    {
        if (value is null || value.Parameters.Count == 0)
        {
            EditNodeParamKey = string.Empty;
            EditNodeParamValue = string.Empty;
            return;
        }

        var first = value.Parameters.First();
        EditNodeParamKey = first.Key;
        EditNodeParamValue = first.Value;
    }

    partial void OnSelectedNdfObjectChanged(NdfObject? value)
    {
        SelectedObjectProperties.Clear();
        SelectedUnitPortrait = null;
        _allEditRows = [];
        PropertyEditRows.Clear();
        RaiseNdfBrowserState();
        if (value is null) return;

        NewOverrideObject = value.Name;
        NewAdditiveTarget = value.Name;
        FlattenProperties(value.Name, value, string.Empty, SelectedObjectProperties);
        PropertySearch = "";
        _ = BuildEditRowsAsync(value);

        if (_warnoPaths is not null)
        {
            _unitAtlas ??= UnitPictureAtlas.Load(_warnoPaths.WarnoRoot);
            var texProp = SelectedObjectProperties.FirstOrDefault(p =>
                p.PropertyName.EndsWith("ButtonTexture", StringComparison.OrdinalIgnoreCase));
            var img = _unitAtlas.TryGetUnitPicture(texProp?.ValueText ?? value.Name);
            if (img is not null)
            {
                SelectedUnitPortrait = ToWriteableBitmap(img);
            }
        }
    }

    [RelayCommand]
    private void SelectSection(StudioSection section) => ActiveSection = section;

    [RelayCommand]
    private void SetSimpleMode() => IsAdvancedNdfMode = false;

    [RelayCommand]
    private void SetAdvancedMode() => IsAdvancedNdfMode = true;

    // --- Layer 1: Sources ---
    [RelayCommand]
    private void AddSourceMod(InstalledMod? mod)
    {
        if (mod is null) return;
        if (SourceEntries.Any(e => mod.WorkshopId!=null ? e.WorkshopId==mod.WorkshopId :
            string.Equals(e.LocalPath,mod.RootPath,StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"\"{mod.Name}\" is already in Base & Sources.";
            return;
        }

        var entry = new SourceModEntry
        {
            ModName = mod.Name,
            Kind = mod.Kind,
            WorkshopId = mod.WorkshopId,
            LocalPath = mod.RootPath,
            ModGenVersion = mod.ModGenVersion
        };
        Project.Sources.Entries.Add(entry);
        SourceEntries.Add(entry);
        RefreshPlan();
        StatusMessage = $"Added \"{mod.Name}\" to Base & Sources.";
    }

    [RelayCommand]
    private void RemoveSourceMod(SourceModEntry? entry)
    {
        if (entry is null) return;
        Project.Sources.Entries.Remove(entry);
        SourceEntries.Remove(entry);
        RefreshPlan();
    }

    [RelayCommand]
    private void MoveSourceUp(SourceModEntry? entry)
    {
        if (entry is null) return;
        var idx = SourceEntries.IndexOf(entry);
        if (idx <= 0) return;
        SourceEntries.Move(idx, idx - 1);
        Project.Sources.Entries.RemoveAt(idx);
        Project.Sources.Entries.Insert(idx - 1, entry);
        RefreshPlan();
    }

    [RelayCommand]
    private void MoveSourceDown(SourceModEntry? entry)
    {
        if (entry is null) return;
        var idx = SourceEntries.IndexOf(entry);
        if (idx < 0 || idx >= SourceEntries.Count - 1) return;
        SourceEntries.Move(idx, idx + 1);
        Project.Sources.Entries.RemoveAt(idx);
        Project.Sources.Entries.Insert(idx + 1, entry);
        RefreshPlan();
    }

    [RelayCommand]
    private async Task AnalyzeMergePlanAsync()
    {
        if (_warnoPaths is null)
        {
            MergePlanSummary = "WARNO installation was not detected.";
            return;
        }

        IsMergePlanBusy = true;
        FilteredMergeDecisions.Clear();
        MergePlanNotes.Clear();
        MergePlanSummary = "Scanning source mods and calculating SHA-256 deltas & conflicts...";

        try
        {
            var report = await Task.Run(() => _modBuilder.AnalyzeMergePlan(_warnoPaths, Project));
            _lastMergeReport = report;
            foreach (var note in report.Notes) MergePlanNotes.Add(note);
            ApplyMergePlanFilter();

            MergePlanSummary =
                $"{report.SourceModCount} mod(s) • {report.TotalFiles} file(s) • {report.ThreeWayMergeCount} 3-way NDF merge(s) • {report.ConflictCount} priority conflict(s)";
            StatusMessage = MergePlanSummary;
        }
        catch (Exception ex)
        {
            MergePlanSummary = $"Merge analysis failed: {ex.Message}";
            StatusMessage = MergePlanSummary;
        }
        finally
        {
            IsMergePlanBusy = false;
        }
    }

    private void ApplyMergePlanFilter()
    {
        FilteredMergeDecisions.Clear();
        if (_lastMergeReport is null) return;

        var query = MergePlanSearch.Trim();
        var items = _lastMergeReport.Decisions.Where(d =>
            (!ShowConflictsOnly || d.Kind is MergeDecisionKind.PriorityConflict or MergeDecisionKind.ThreeWayNdfMerge) &&
            (string.IsNullOrEmpty(query) ||
             d.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             d.WinningMod.Contains(query, StringComparison.OrdinalIgnoreCase)));

        foreach (var item in items.Take(250))
        {
            FilteredMergeDecisions.Add(item);
        }
        SelectedMergeDecision = FilteredMergeDecisions.FirstOrDefault();
    }

    [RelayCommand]
    private async Task PromoteCompetingModAsync()
    {
        if (SelectedMergeDecision is not { ParticipatingMods.Count: > 1 } decision) return;
        var challenger = decision.ParticipatingMods.FirstOrDefault(m =>
            !m.Equals(decision.WinningMod, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(challenger)) return;

        var entry = SourceEntries.FirstOrDefault(s =>
            s.ModName.Equals(challenger, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return;

        var idx = SourceEntries.IndexOf(entry);
        if (idx > 0)
        {
            SourceEntries.Move(idx, 0);
            Project.Sources.Entries.Remove(entry);
            Project.Sources.Entries.Insert(0, entry);
            RefreshPlan();
            StatusMessage = $"Promoted '{entry.ModName}' to #1 priority for '{Path.GetFileName(decision.RelativePath)}'. Re-analyzing...";
            await AnalyzeMergePlanAsync();
        }
    }

    // --- Layer 2: Simple Rules ---
    [RelayCommand]
    private void AddCustomBalanceRule()
    {
        if (string.IsNullOrWhiteSpace(NewRuleProperty))
        {
            StatusMessage = "Pick a property to change.";
            return;
        }
        if (SelectedFilterKind is { Kind: not RuleCatalog.AllKind } && string.IsNullOrWhiteSpace(NewRuleFilter))
        {
            StatusMessage = $"Pick a {SelectedFilterKind.Display.ToLowerInvariant()} to target, or choose 'All objects in the file'.";
            return;
        }

        string? setValue = null;
        double numericVal = 0;
        if (IsChoiceRuleValue)
        {
            if (string.IsNullOrWhiteSpace(NewRuleSetValue))
            {
                StatusMessage = "Pick the value to set.";
                return;
            }
            setValue = NewRuleSetValue;
            NewRuleOperation = RuleOperation.Set;
        }
        else if (!double.TryParse(NewRuleValueText, NumberStyles.Float, CultureInfo.InvariantCulture, out numericVal) || !double.IsFinite(numericVal))
        {
            StatusMessage = "Rule Value must be a valid number.";
            return;
        }
        var valueLabel = setValue ?? numericVal.ToString(CultureInfo.InvariantCulture);

        if (_editingRule is not null)
        {
            _editingRule.Name = string.IsNullOrWhiteSpace(NewRuleName) ? $"{NewRuleProperty} ({NewRuleOperation} {valueLabel})" : NewRuleName.Trim();
            _editingRule.RelativeNdfPath = NewRuleNdfPath.Trim();
            _editingRule.TargetFilter = NewRuleFilter.Trim();
            _editingRule.PropertyPath = NewRuleProperty.Trim();
            _editingRule.Operation = NewRuleOperation;
            _editingRule.Value = numericVal;
            _editingRule.SetValue = setValue;

            var idx = SimpleRules.IndexOf(_editingRule);
            if (idx >= 0) SimpleRules[idx] = _editingRule;
            StatusMessage = $"Updated rule '{_editingRule.Name}'.";
            _editingRule = null;
            RefreshPlan();
            return;
        }

        var rule = new BalanceRule
        {
            Name = string.IsNullOrWhiteSpace(NewRuleName) ? $"{NewRuleProperty} ({NewRuleOperation} {valueLabel})" : NewRuleName.Trim(),
            RelativeNdfPath = NewRuleNdfPath.Trim(),
            TargetFilter = NewRuleFilter.Trim(),
            PropertyPath = NewRuleProperty.Trim(),
            Operation = NewRuleOperation,
            Value = numericVal,
            SetValue = setValue,
            Enabled = true
        };

        Project.Data.SimpleRules.Add(rule);
        SimpleRules.Add(rule);
        RefreshPlan();
        StatusMessage = $"Added rule '{rule.Name}'.";
    }

    [RelayCommand]
    private void EditBalanceRule(BalanceRule? rule)
    {
        if (rule is null) return;
        _editingRule = rule;
        NewRuleName = rule.Name;
        NewRuleSetValue = rule.SetValue;
        NewRuleNdfPath = WarnoRulePresets.Canonical(rule.RelativeNdfPath);
        NewRuleFilter = rule.TargetFilter;
        NewRuleProperty = rule.PropertyPath;
        NewRuleOperation = rule.Operation;
        NewRuleValueText = rule.Value.ToString(CultureInfo.InvariantCulture);
        NewRuleSetValue = rule.SetValue;
        if (RuleCatalog is not null) SyncRuleEditorFromText();
        StatusMessage = $"Editing '{rule.Name}' — modify fields above and click '+ Add / Save Rule'.";
    }

    [RelayCommand]
    private void CreateCompleteUnit()
    {
        if(!int.TryParse(NewUnitCostText,out var c) || !int.TryParse(NewUnitHealthText,out var h) ||
            !int.TryParse(NewUnitSpeedText,out var speed) || !int.TryParse(NewUnitWeaponRangeText,out var range))
        { StatusMessage="Enter whole numbers for the entity statistics."; return; }
        if(_warnoPaths==null) { StatusMessage="Select your WARNO installation to check templates."; return; }
        CreatedUnitBundle bundle;
        try
        {
            var blueprint=new NewUnitBlueprint(NewUnitName,NewUnitCoalition,c,h,speed,NewUnitWeaponName,range,
                SelectedEntityArchetype,NewUnitTemplateName.Trim());
            bundle=EntityCreatorService.CreateCompleteUnit(blueprint,path=>_vanillaArchive.ReadText(_warnoPaths,path));
            if(bundle.GeneratedAdditiveOperations.Any(op=>AdditiveOperations.Any(a=>a.RelativeNdfPath==op.RelativeNdfPath &&
                a.NewObjectName.Equals(op.NewObjectName,StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("A queued clone already uses that name.");
        }
        catch(Exception ex) { StatusMessage=ex.Message; return; }
        foreach (var op in bundle.GeneratedAdditiveOperations)
        {
            Project.Data.AdditiveOperations.Add(op);
            AdditiveOperations.Add(op);
        }
        foreach (var ov in bundle.GeneratedOverrides)
        {
            Project.Data.NdfOverrides.Add(ov);
            NdfOverrides.Add(ov);
        }

        RefreshPlan();
        StatusMessage = $"Queued {SelectedEntityArchetype} '{bundle.UnitDescriptorName}' across {bundle.TouchedFiles.Count} NDF file(s) ({bundle.GeneratedAdditiveOperations.Count} clones + {bundle.GeneratedOverrides.Count} overrides).";
    }

    [RelayCommand]
    private void CreateManualList()
    {
        var name = string.IsNullOrWhiteSpace(NewManualListName) ? $"Manual List {ManualLists.Count + 1}" : NewManualListName.Trim();
        if(ManualLists.Any(l=>l.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))
        { StatusMessage="Choose a unique list name."; return; }
        var list = new ManualObjectList
        {
            Name = name,
            RelativeNdfPath = SelectedNdfFile.Trim()
        };
        Project.Data.ManualLists.Add(list);
        ManualLists.Add(list);
        SelectedManualList = list;
        StatusMessage = $"Created Manual List '{list.Name}'. Select any NDF object and click '+ Add to Manual List'.";
    }

    [RelayCommand]
    private void AddSelectedObjectToManualList()
    {
        if (SelectedNdfObject is null)
        {
            StatusMessage = "Select an NDF object in the browser first.";
            return;
        }
        if (SelectedManualList is null)
        {
            CreateManualList();
        }

        var list = SelectedManualList!;
        if(!WarnoRulePresets.Canonical(list.RelativeNdfPath).Equals(SelectedNdfFile,StringComparison.OrdinalIgnoreCase))
        { StatusMessage="Select a list for this file."; return; }
        if (!list.ObjectNames.Contains(SelectedNdfObject.Name, StringComparer.OrdinalIgnoreCase))
        {
            list.ObjectNames.Add(SelectedNdfObject.Name);
            RefreshPlan();
            StatusMessage = $"Added '{SelectedNdfObject.Name}' to Manual List '{list.Name}' ({list.ObjectNames.Count} total). Use filter 'List:{list.Name}' in Simple Rules.";
        }
    }

    [RelayCommand]
    private void UseManualListInSimpleRule(ManualObjectList? list)
    {
        if (list is null) return;
        NewRuleFilter = $"List:{list.Name}";
        NewRuleNdfPath = WarnoRulePresets.Canonical(list.RelativeNdfPath);
        IsAdvancedNdfMode = false;
        StatusMessage = $"Set Simple Rule Target Filter to 'List:{list.Name}' ({list.ObjectNames.Count} hand-picked objects).";
    }

    [RelayCommand]
    private void RemoveManualList(ManualObjectList? list)
    {
        if (list is null) return;
        if(SimpleRules.Any(r=>r.TargetFilter.Trim().Equals("List:"+list.Name,StringComparison.OrdinalIgnoreCase)))
        { StatusMessage="Remove the rule reference before deleting this list."; return; }
        Project.Data.ManualLists.Remove(list);
        ManualLists.Remove(list);
        if (SelectedManualList == list) SelectedManualList = ManualLists.FirstOrDefault();
    }

    [RelayCommand]
    private void AddAdditiveOperation()
    {
        var target = string.IsNullOrWhiteSpace(NewAdditiveTarget)
            ? SelectedNdfObject?.Name ?? string.Empty
            : NewAdditiveTarget.Trim();

        if (string.IsNullOrWhiteSpace(target))
        {
            StatusMessage = "Select or enter a target/template object name first.";
            return;
        }

        var op = new AdditiveOperation
        {
            Kind = NewAdditiveKind,
            RelativeNdfPath = SelectedNdfFile.Trim(),
            TargetOrTemplateObject = target,
            NewObjectName = NewAdditiveKind == AdditiveOperationKind.CloneObjectFromTemplate ? NewAdditiveNewNameOrProp.Trim() : string.Empty,
            PropertyName = NewAdditiveKind != AdditiveOperationKind.CloneObjectFromTemplate ? NewAdditiveNewNameOrProp.Trim() : string.Empty,
            ValueOrElement = NewAdditiveValue.Trim(),
            GeneratedGuid = NewAdditiveKind == AdditiveOperationKind.CloneObjectFromTemplate ? Guid.NewGuid().ToString("D") : null,
            Enabled = true
        };

        Project.Data.AdditiveOperations.Add(op);
        AdditiveOperations.Add(op);
        RefreshPlan();
        RefreshOpenFileChanges();
        StatusMessage = $"Added additive operation ({op.Kind}) targeting '{target}'.";
    }

    [RelayCommand]
    private void RemoveAdditiveOperation(AdditiveOperation? op)
    {
        if (op is null) return;
        Project.Data.AdditiveOperations.Remove(op);
        AdditiveOperations.Remove(op);
        RefreshPlan();
        RefreshOpenFileChanges();
    }

    [RelayCommand]
    private void RunIntegrityCheck()
    {
        IntegrityIssues.Clear();
        foreach (var issue in CrossFileIntegrityChecker.Check(Project))
        {
            IntegrityIssues.Add(issue);
        }
        StatusMessage = $"Integrity check finished ({IntegrityIssues.Count} result(s)).";
    }

    [RelayCommand]
    private void ApplyPreset(BalanceRule? preset)
    {
        if (preset is null) return;
        NewRuleName = preset.Name;
        NewRuleSetValue = preset.SetValue;
        NewRuleNdfPath = preset.RelativeNdfPath;
        NewRuleFilter = preset.TargetFilter;
        NewRuleProperty = preset.PropertyPath;
        NewRuleOperation = preset.Operation;
        NewRuleValueText = preset.Value.ToString(CultureInfo.InvariantCulture);
        NewRuleSetValue = preset.SetValue;
        if (RuleCatalog is not null) SyncRuleEditorFromText();
        StatusMessage = $"Loaded preset '{preset.Name}' into the editor — adjust values or click '+ Add Rule'.";
    }

    [RelayCommand]
    private void RemoveBalanceRule(BalanceRule? rule)
    {
        if (rule is null) return;
        if (_editingRule==rule) _editingRule=null;
        Project.Data.SimpleRules.Remove(rule);
        SimpleRules.Remove(rule);
        RefreshPlan();
    }

    [RelayCommand]
    private async Task PreviewDataChangesAsync()
    {
        if (_warnoPaths is null)
        {
            PreviewSummary = "WARNO installation was not detected — cannot read vanilla base.zip.";
            return;
        }

        IsPreviewBusy = true;
        PreviewEdits.Clear();
        PreviewSummary = "Scanning WARNO GameData and computing old → new values...";

        try
        {
            var requested=revision;
            var snapshot=System.Text.Json.JsonSerializer.Deserialize<ModProject>(System.Text.Json.JsonSerializer.Serialize(Project))!;
            var edits = await Task.Run(() => _modBuilder.PreviewDataChanges(_warnoPaths, snapshot));
            if(requested!=revision) return;
            foreach (var edit in edits)
            {
                PreviewEdits.Add(edit);
            }

            PreviewSummary = edits.Count == 0
                ? "0 matches found. Check your Target Filter and Property Name."
                : $"{edits.Count} edits across {edits.Select(e=>(e.RelativeNdfPath,e.ObjectName)).Distinct().Count()} objects.";
            var multiHit=edits.Where(e=>e.HasWarning).Select(e=>(e.RelativeNdfPath,e.ObjectName)).Distinct().Count();
            if(multiHit>0)
                PreviewSummary+=$" ⚠ In {multiHit} object(s) a plain property name changed more than one field — check the rows marked ⚠.";
            StatusMessage = PreviewSummary;
        }
        catch (Exception ex)
        {
            PreviewSummary = $"Preview error: {ex.Message}";
            StatusMessage = PreviewSummary;
        }
        finally
        {
            IsPreviewBusy = false;
        }
    }

    // --- Layer 2: Advanced NDF Browser & Overrides ---
    [RelayCommand]
    private async Task LoadNdfFileAsync()
    {
        if (_warnoPaths is null)
        {
            NdfBrowserStatus = "WARNO installation not detected.";
            return;
        }

        _loadedNdfDocument=null;
        SelectedNdfObject=null;
        RaiseNdfBrowserState();
        var path = SelectedNdfFile.Trim();
        NdfBrowserStatus = $"Loading {Path.GetFileName(path)} from WARNO base.zip...";
        IsNdfFileLoading = true;
        FilteredNdfObjects.Clear();
        SelectedObjectProperties.Clear();

        try
        {
            var doc = await Task.Run(() =>
            {
                var text = _vanillaArchive.ReadText(_warnoPaths, path);
                return NdfParser.Parse(text);
            });

            if(path!=SelectedNdfFile.Trim()) return;
            OpenOrActivateTab(path, Path.GetFileName(path), doc, isLocalFile: false);
            NdfBrowserStatus = $"{doc.Objects.Count(o => o.Name.Length > 0 && !o.IsAlias)} objects in {Path.GetFileName(path)}. Pick one to see and change its values.";
            StatusMessage = NdfBrowserStatus;
        }
        catch (Exception ex)
        {
            NdfBrowserStatus = $"Could not load NDF file: {ex.Message}";
        }
        finally { IsNdfFileLoading = false; }
    }

    [RelayCommand]
    private async Task BrowseCustomNdfFileAsync()
    {
        var picked = await _dialogs.PickOpenFileAsync("Open Custom WARNO .ndf File", NdfFileFilter);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked)) return;

        try
        {
            NdfBrowserStatus = $"Loading {Path.GetFileName(picked)}...";
            var doc = await Task.Run(() => NdfParser.Parse(File.ReadAllText(picked)));
            var relPath = picked;
            var marker = "GameData" + Path.DirectorySeparatorChar;
            var idx = picked.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) relPath = picked[idx..].Replace('\\', '/');
            OpenOrActivateTab(relPath, Path.GetFileName(picked) + " (Local)", doc, isLocalFile: true);
            NdfBrowserStatus = $"Loaded {doc.Objects.Count} objects from local file {Path.GetFileName(picked)}.";
            StatusMessage = NdfBrowserStatus;
        }
        catch (Exception ex)
        {
            NdfBrowserStatus = $"Could not parse local NDF file: {ex.Message}";
        }
    }

    private void OpenOrActivateTab(string relativePath, string title, NdfDocument doc, bool isLocalFile)
    {
        var existing = OpenNdfTabs.FirstOrDefault(t => t.RelativePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var idx = OpenNdfTabs.IndexOf(existing);
            var updated = new NdfFileTab(relativePath, title, doc, isLocalFile);
            OpenNdfTabs[idx] = updated;
            SelectNdfTab(updated);
            return;
        }

        var tab = new NdfFileTab(relativePath, title, doc, isLocalFile);
        OpenNdfTabs.Add(tab);
        OnPropertyChanged(nameof(HasOpenNdfTabs));
        SelectNdfTab(tab);
    }

    [RelayCommand]
    private void SelectNdfTab(NdfFileTab? tab)
    {
        if (tab is null) return;
        ActiveNdfTab = tab;
        SelectedNdfFile = tab.RelativePath;
        _loadedNdfDocument = tab.Document;
        SelectedNdfObject = null;
        ApplyNdfObjectFilter();
        NdfBrowserStatus = $"{tab.Document.Objects.Count(o => o.Name.Length > 0 && !o.IsAlias)} objects in {tab.Title}. Pick one to see and change its values.";
        _fileToOpen = tab.RelativePath;
        OnPropertyChanged(nameof(FileToOpen));
        RaiseNdfBrowserState();
        RefreshOpenFileChanges();
        _ = GetRuleCatalogAsync(tab.RelativePath);
    }

    [RelayCommand]
    private void CloseNdfTab(NdfFileTab? tab)
    {
        if (tab is null) return;
        var wasActive = ReferenceEquals(ActiveNdfTab, tab);
        OpenNdfTabs.Remove(tab);
        OnPropertyChanged(nameof(HasOpenNdfTabs));
        if (wasActive)
        {
            var next = OpenNdfTabs.LastOrDefault();
            if (next is not null) SelectNdfTab(next);
            else
            {
                ActiveNdfTab = null;
                _loadedNdfDocument = null;
                SelectedNdfObject = null;
                FilteredNdfObjects.Clear();
                SelectedObjectProperties.Clear();
                RaiseNdfBrowserState();
                RefreshOpenFileChanges();
            }
        }
    }

    [RelayCommand]
    private void SelectPropertyForOverride(NdfPropertyRow? row)
    {
        if (row is null) return;
        NewOverrideObject = row.ObjectName;
        NewOverrideProperty = row.PropertyName;
        NewOverrideValue = row.ValueText;
        StatusMessage = $"Selected {row.ObjectName}.{row.PropertyName} — edit the new value and click '+ Add Override'.";
    }

    [RelayCommand]
    private void AddCustomNdfOverride()
    {
        if (string.IsNullOrWhiteSpace(NewOverrideObject) ||
            string.IsNullOrWhiteSpace(NewOverrideProperty) ||
            string.IsNullOrWhiteSpace(NewOverrideValue))
        {
            StatusMessage = "Fill in Object Name, Property, and New Value first.";
            return;
        }

        var ov = new NdfOverride
        {
            RelativeNdfPath = SelectedNdfFile.Trim(),
            ObjectName = NewOverrideObject.Trim(),
            PropertyPath = NewOverrideProperty.Trim(),
            NewValue = NewOverrideValue.Trim(),
            Enabled = true
        };
        Project.Data.NdfOverrides.Add(ov);
        NdfOverrides.Add(ov);
        RefreshPlan();
        RefreshOpenFileChanges();
        StatusMessage = $"Added override for {ov.ObjectName}.{ov.PropertyPath}.";
    }

    [RelayCommand]
    private void RemoveNdfOverride(NdfOverride? ov)
    {
        if (ov is null) return;
        Project.Data.NdfOverrides.Remove(ov);
        NdfOverrides.Remove(ov);
        RefreshPlan();
        RefreshOpenFileChanges();
    }

    // --- Layer 3: Scenarios ---
    [RelayCommand]
    private void ScanInstalledScenarios()
    {
        DiscoveredScenarios.Clear();
        if (_warnoPaths is null)
        {
            ScenarioScanStatus = "WARNO installation not detected.";
            return;
        }

        var found = _scenarioScanner.Scan(_warnoPaths);
        foreach (var s in found) DiscoveredScenarios.Add(s);
        SelectedDiscoveredScenario = DiscoveredScenarios.FirstOrDefault();
        ScenarioScanStatus = $"Found {found.Count} installed skirmish scenario(s).";
        StatusMessage = ScenarioScanStatus;
    }

    [RelayCommand]
    private void AddScenarioEntry()
    {
        if(SelectedDiscoveredScenario==null) { StatusMessage="Select a scenario first."; return; }
        var sourceName=SelectedDiscoveredScenario.Name;
        var stem=ScenarioScanner.SwapModeTag(sourceName,NewScenarioMode)+"_WS";
        var newName=stem;
        for(int i=2;Scenarios.Any(x=>x.NewScenarioName.Equals(newName,StringComparison.OrdinalIgnoreCase));i++)
            newName=stem+"_"+i;
        var lobby = string.IsNullOrWhiteSpace(NewScenarioLobbyName)
            ? $"{sourceName} ({NewScenarioMode})"
            : NewScenarioLobbyName.Trim();
        if(!int.TryParse(NewScenarioPlayersText,out var players) || players is <2 or >20 ||
            !double.TryParse(NewScenarioZoneScaleText,NumberStyles.Float,CultureInfo.InvariantCulture,out var scale) ||
            !double.IsFinite(scale) || scale<0)
        { StatusMessage="Enter 2–20 slots and a nonnegative scale."; return; }

        var entry = new ScenarioEntry
        {
            SourceScenarioName = sourceName,
            NewScenarioName = newName,
            LobbyDisplayName = lobby,
            TargetMode = NewScenarioMode,
            PlayerSlots = players,
            ZonePointScalePercent = scale,
            MapSize = NewScenarioMapSize,
            Density = NewScenarioDensity,
            HasRivers = NewScenarioHasRivers,
            EnvironmentSettings = NewScenarioEnvironment == "Auto (Source)" ? [] : [NewScenarioEnvironment],
            Zones = DiscoveredScenarioZones.Select(z => new ScenarioZoneOverride
            {
                ZoneName = z.ZoneName,
                OriginalPoints = z.OriginalPoints,
                Points = z.Points
            }).ToList(),
            Enabled = true
        };
        Project.Scenarios.Entries.Add(entry);
        Scenarios.Add(entry);
        RefreshPlan();
        StatusMessage = $"Added scenario '{entry.LobbyDisplayName}' ({entry.TargetMode}).";
    }

    [RelayCommand]
    private void RemoveScenarioEntry(ScenarioEntry? entry)
    {
        if (entry is null) return;
        Project.Scenarios.Entries.Remove(entry);
        Scenarios.Remove(entry);
        RefreshPlan();
    }

    // --- Layer 4: Runtime Mod Loader (Full Framework) ---
    [RelayCommand]
    private void AddBlankRuntimeGraph()
    {
        AiLogicEnabled = true;
        var graph = new LogicGraph
        {
            Name = $"Runtime Mod Rule #{AiGraphs.Count + 1}",
            Summary = "Custom When / If / Do runtime graph powered by WarnoModLoader.",
            Enabled = true
        };
        Project.AiLogic.Graphs.Add(graph);
        AiGraphs.Add(graph);
        SelectedRuntimeGraph = graph;
        RefreshPlan();
    }

    [RelayCommand]
    private void AddStarterTemplate(LogicGraph? template)
    {
        if (template is null) return;
        AiLogicEnabled = true;
        var clone = new LogicGraph
        {
            Name = template.Name,
            Summary = template.Summary,
            Enabled = true
        };
        var idMap = new Dictionary<string, string>();
        foreach (var n in template.Nodes)
        {
            var copy = new LogicNode
            {
                Kind = n.Kind,
                TypeKey = n.TypeKey,
                Title = n.Title,
                X = n.X,
                Y = n.Y,
                Parameters = new Dictionary<string, string>(n.Parameters, StringComparer.OrdinalIgnoreCase)
            };
            idMap[n.Id] = copy.Id;
            clone.Nodes.Add(copy);
        }
        foreach (var e in template.Edges)
        {
            if (idMap.TryGetValue(e.FromNodeId, out var from) && idMap.TryGetValue(e.ToNodeId, out var to))
            {
                clone.Edges.Add(new LogicEdge { FromNodeId = from, FromPort = e.FromPort, ToNodeId = to, ToPort = e.ToPort });
            }
        }

        Project.AiLogic.Graphs.Add(clone);
        AiGraphs.Add(clone);
        SelectedRuntimeGraph = clone;
        RefreshPlan();
        StatusMessage = $"Added runtime template '{clone.Name}'.";
    }

    [RelayCommand]
    private void AddNodeToSelectedGraph(RuntimeNodeDefinition? def)
    {
        if (def is null) return;
        if (SelectedRuntimeGraph is null)
        {
            AddBlankRuntimeGraph();
        }

        var graph = SelectedRuntimeGraph!;
        var node = new LogicNode
        {
            Kind = def.Kind,
            TypeKey = def.TypeKey,
            Title = def.Title,
            X = 40 + graph.Nodes.Count * 220,
            Y = 80,
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [def.DefaultParamKey] = def.DefaultParamValue
            }
        };

        var previous=graph.Nodes.LastOrDefault();
        graph.Nodes.Add(node);
        if(previous!=null) graph.Connect(previous,node);
        SelectedCanvasNode = node;
        RefreshSelectedGraphNodes();
        CanvasRevision++;
        StatusMessage = $"Wired '{def.Title}' into '{graph.Name}'.";
    }

    [RelayCommand]
    private void ApplySelectedNodeParam()
    {
        if (SelectedCanvasNode is null || string.IsNullOrWhiteSpace(EditNodeParamKey)) return;
        SelectedCanvasNode.Parameters[EditNodeParamKey.Trim()] = EditNodeParamValue.Trim();
        CanvasRevision++;
        StatusMessage = $"Updated '{SelectedCanvasNode.Title}': {EditNodeParamKey}={EditNodeParamValue}";
    }

    [RelayCommand]
    private async Task ExportDataProfileAsync()
    {
        var path = await _dialogs.PickSaveFileAsync(
            "Export Rules & NDF Profile",
            $"{Project.Name}.warnorules.json",
            "warnorules.json",
            RulesFilter);
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            ProjectStore.ExportDataProfileToFile(Project.Data, path);
            StatusMessage = $"Exported rules profile to {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportDataProfileAsync()
    {
        var path = await _dialogs.PickOpenFileAsync("Import Rules & NDF Profile", RulesFilter);
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var imported = ProjectStore.ImportDataProfileFromFile(path);
            var names=ManualLists.Select(l=>l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if(imported.ManualLists.Any(l=>!names.Add(l.Name)))
                throw new InvalidDataException("Duplicate manual list name. Resolve the conflict before importing.");
            foreach(var list in imported.ManualLists)
            {
                list.Id=Guid.NewGuid().ToString("N");
                Project.Data.ManualLists.Add(list);
                ManualLists.Add(list);
            }
            foreach(var op in imported.AdditiveOperations)
            {
                op.Id=Guid.NewGuid().ToString("N");
                Project.Data.AdditiveOperations.Add(op);
                AdditiveOperations.Add(op);
            }
            foreach (var r in imported.SimpleRules)
            {
                r.Id = Guid.NewGuid().ToString("N");
                Project.Data.SimpleRules.Add(r);
                SimpleRules.Add(r);
            }
            foreach (var ov in imported.NdfOverrides)
            {
                ov.Id = Guid.NewGuid().ToString("N");
                Project.Data.NdfOverrides.Add(ov);
                NdfOverrides.Add(ov);
            }

            RefreshPlan();
            StatusMessage = $"Imported {imported.ManualLists.Count} lists, {imported.AdditiveOperations.Count} additions, {imported.SimpleRules.Count} rule(s) and {imported.NdfOverrides.Count} override(s) from {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Import failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportSelectedGraphWmlAsync()
    {
        if (SelectedRuntimeGraph is null) return;
        var safe = new string(SelectedRuntimeGraph.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        var suggested = $"{(string.IsNullOrEmpty(safe) ? "graph" : safe)}.wmlgraph";

        var path = await _dialogs.PickSaveFileAsync("Export WarnoModLoader Graph", suggested, "wmlgraph", WmlGraphFilter);
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            File.WriteAllText(path, WmlGraphSerializer.Write(SelectedRuntimeGraph));
            StatusMessage = $"Exported '{SelectedRuntimeGraph.Name}' to {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportSharedGraphsWmlAsync()
    {
        var path = await _dialogs.PickOpenFileAsync("Import WarnoModLoader Graph", WmlGraphFilter);
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var graph = WmlGraphSerializer.Read(File.ReadAllText(path));
            AiLogicEnabled = true;
            Project.AiLogic.Graphs.Add(graph);
            AiGraphs.Add(graph);
            SelectedRuntimeGraph = graph;
            RefreshPlan();
            CanvasRevision++;
            StatusMessage = $"Imported runtime graph '{graph.Name}' from {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Import failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void DeleteSelectedCanvasNode()
    {
        RemoveNodeFromSelectedGraph(SelectedCanvasNode);
    }

    [RelayCommand]
    private void DisconnectSelectedNodeWires()
    {
        if (SelectedRuntimeGraph is null || SelectedCanvasNode is null) return;
        var removed = SelectedRuntimeGraph.Edges.RemoveAll(e =>
            e.FromNodeId == SelectedCanvasNode.Id || e.ToNodeId == SelectedCanvasNode.Id);
        CanvasRevision++;
        StatusMessage = $"Disconnected {removed} wire(s) from '{SelectedCanvasNode.Title}'.";
    }

    [RelayCommand]
    private void BuildEasyRuntimeRule()
    {
        if (EasyWhenSelected is null || EasyIfSelected is null || EasyDoSelected is null) return;
        AiLogicEnabled = true;

        var graph = new LogicGraph
        {
            Name = $"{EasyWhenSelected.Title} → {EasyDoSelected.Title}",
            Summary = $"{EasyWhenSelected.Title}, {EasyIfSelected.Title} ({EasyIfValueText}) → {EasyDoSelected.Title}",
            Enabled = true
        };

        var n1 = new LogicNode
        {
            Kind = EasyWhenSelected.Kind,
            TypeKey = EasyWhenSelected.TypeKey,
            Title = EasyWhenSelected.Title,
            X = 16,
            Y = 26,
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [EasyWhenSelected.DefaultParamKey] = EasyWhenSelected.DefaultParamValue
            }
        };
        var n2 = new LogicNode
        {
            Kind = EasyIfSelected.Kind,
            TypeKey = EasyIfSelected.TypeKey,
            Title = EasyIfSelected.Title,
            X = 248,
            Y = 26,
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [EasyIfSelected.DefaultParamKey] = string.IsNullOrWhiteSpace(EasyIfValueText) ? EasyIfSelected.DefaultParamValue : EasyIfValueText.Trim()
            }
        };
        var n3 = new LogicNode
        {
            Kind = EasyDoSelected.Kind,
            TypeKey = EasyDoSelected.TypeKey,
            Title = EasyDoSelected.Title,
            X = 248,
            Y = 134,
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [EasyDoSelected.DefaultParamKey] = EasyDoSelected.DefaultParamValue
            }
        };

        graph.Nodes.Add(n1);
        graph.Nodes.Add(n2);
        graph.Nodes.Add(n3);
        graph.Edges.Add(new LogicEdge { FromNodeId = n1.Id, FromPort = "then", ToNodeId = n2.Id, ToPort = "exec" });
        graph.Edges.Add(new LogicEdge { FromNodeId = n2.Id, FromPort = "true", ToNodeId = n3.Id, ToPort = "exec" });

        Project.AiLogic.Graphs.Add(graph);
        AiGraphs.Add(graph);
        SelectedRuntimeGraph = graph;
        RefreshPlan();
        CanvasRevision++;
        StatusMessage = $"Added runtime rule '{graph.Name}'.";
    }

    [RelayCommand]
    private void ReadGameLog()
    {
        if (_warnoPaths is null)
        {
            GameLogText = "WARNO installation not detected.";
            return;
        }
        GameLogText = _runtimeLoader.ReadGameLog(_warnoPaths);
    }

    private static WriteableBitmap ToWriteableBitmap(RgbaImage img)
    {
        var bmp = new WriteableBitmap(
            new PixelSize(img.Width, img.Height),
            new Vector(96, 96),
            PixelFormat.Rgba8888,
            AlphaFormat.Unpremul);
        using var fb = bmp.Lock();
        Marshal.Copy(img.RgbaPixels, 0, fb.Address, img.RgbaPixels.Length);
        return bmp;
    }

    [RelayCommand]
    private void RemoveNodeFromSelectedGraph(LogicNode? node)
    {
        if (SelectedRuntimeGraph is null || node is null) return;
        SelectedRuntimeGraph.Nodes.Remove(node);
        SelectedRuntimeGraph.Edges.RemoveAll(e => e.FromNodeId == node.Id || e.ToNodeId == node.Id);
        if (SelectedCanvasNode == node) SelectedCanvasNode = SelectedRuntimeGraph.Nodes.FirstOrDefault();
        RefreshSelectedGraphNodes();
        CanvasRevision++;
    }

    [RelayCommand]
    private void RemoveAiGraph(LogicGraph? graph)
    {
        if (graph is null) return;
        Project.AiLogic.Graphs.Remove(graph);
        AiGraphs.Remove(graph);
        if (SelectedRuntimeGraph == graph)
        {
            SelectedRuntimeGraph = AiGraphs.FirstOrDefault();
        }
        RefreshPlan();
    }

    [RelayCommand]
    private void RemoveLoaderFromWarno()
    {
        if (_warnoPaths is null)
        {
            StatusMessage = "WARNO installation not detected.";
            return;
        }

        try
        {
            _runtimeLoader.Uninstall(_warnoPaths, msg => StatusMessage = msg);
            RefreshLoaderStatus();
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private void RefreshSelectedGraphNodes()
    {
        SelectedGraphNodes.Clear();
        if (SelectedRuntimeGraph is null) return;
        foreach (var n in SelectedRuntimeGraph.Nodes) SelectedGraphNodes.Add(n);
    }

    private void ApplyNodeCatalogFilter()
    {
        FilteredCatalogNodes.Clear();
        var source = ShowAllLoaderHooks ? _nodeCatalog.AllNodes : _nodeCatalog.PlainNodes;
        var query = NodeCatalogSearch.Trim();

        foreach (var node in source.Where(n =>
                     string.IsNullOrEmpty(query) ||
                     n.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     n.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     n.HelpText.Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            FilteredCatalogNodes.Add(node);
        }
    }

    private void RefreshLoaderStatus()
    {
        if (_warnoPaths is null)
        {
            LoaderStatusText = "WARNO not detected";
            return;
        }

        LoaderStatusText = _runtimeLoader.IsInstalled(_warnoPaths)
            ? "Loader: Installed"
            : "Loader: Not Installed";
    }

    // --- Layer 5: Real SDK Build & Activate ---
    [RelayCommand]
    private async Task BuildAndActivateAsync()
    {
        if (_warnoPaths is null)
        {
            StatusMessage = "WARNO installation not detected.";
            return;
        }

        BuildProgress = 0;
        IsBuilding = true;
        BuildLogs.Clear();
        StatusMessage = "Building mod with WARNO SDK...";

        void AppendLog(string line) =>
            Dispatcher.UIThread.Post(() =>
            {
                BuildLogs.Add(line);
                if (IsBuilding && !string.IsNullOrWhiteSpace(line))
                    StatusMessage = "Building: " + line.Trim();
            });

        try
        {
            _projectStore.Save(Project);
            var paths = _warnoPaths;
            var project = Project;
            // Off the UI thread, so the progress bar keeps animating during file-heavy merge work.
            await Task.Run(() => _modBuilder.BuildAndActivateAsync(paths, project, AppendLog,
                progress: p => Dispatcher.UIThread.Post(() => BuildProgress = p)));
            RefreshLoaderStatus();
            StatusMessage = "Build completed. See the log for outputs.";
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR: {ex.Message}");
            var firstLine = ex.Message.Split('\n', 2)[0].Trim();
            StatusMessage = $"Build failed: {firstLine} See the build log for details.";
        }
        finally
        {
            IsBuilding = false;
        }
    }

    [RelayCommand]
    private void SaveProject()
    {
        var path = _projectStore.Save(Project);
        StatusMessage = $"Saved to {Path.GetFileName(path)}";
    }

    [RelayCommand]
    private void BackToHome()
    {
        _projectStore.Save(Project);
        _onClose();
    }

    private void ApplyNdfObjectFilter()
    {
        FilteredNdfObjects.Clear();
        if (_loadedNdfDocument is null) return;

        var query = NdfSearchQuery.Trim();
        var matches = string.IsNullOrEmpty(query)
            ? _loadedNdfDocument.Objects
            : _loadedNdfDocument.Objects
                .Where(o => o.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            o.TypeName.Contains(query, StringComparison.OrdinalIgnoreCase))
                ;

        foreach (var obj in matches)
        {
            FilteredNdfObjects.Add(obj);
        }
    }

    private static void FlattenProperties(
        string objectName,
        NdfObject obj,
        string prefix,
        ObservableCollection<NdfPropertyRow> output)
    {
        foreach(var (path,value) in NdfPatcher.Fields(obj))
            if(value is NdfPrimitiveValue primitive)
                output.Add(new(objectName,path,primitive.Raw));
    }

    private void RefreshPlan()
    {
        PreviewEdits.Clear();
        revision++;
        PreviewSummary="Preview the current project to review changes.";
        CurrentPlan = _buildPlanner.Plan(Project);
        OnPropertyChanged(nameof(CompatibilityBadge));
    }
}
