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

public sealed record NdfPropertyRow(string ObjectName, string PropertyName, string ValueText);

public sealed partial class StudioViewModel : ObservableObject
{
    private static readonly FileFilterSpec RulesFilter = new("WARNO Studio Rules Profile (*.warnorules.json)", ["*.warnorules.json", "*.json"]);
    private static readonly FileFilterSpec WmlGraphFilter = new("WarnoModLoader Graph (*.wmlgraph)", ["*.wmlgraph"]);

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
    public IReadOnlyList<string> CommonNdfFiles => WarnoRulePresets.CommonNdfFiles;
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
    private string _mergePlanSummary = "Add 1 or more mods and press 'Analyze Merge Plan' to inspect every file and conflict.";

    // Layer 2: Units & Data (Simple | Advanced toggle)
    [ObservableProperty]
    private bool _isAdvancedNdfMode;

    // Interactive Rule Composer fields
    [ObservableProperty]
    private string _newRuleName = "Tank Health +25%";

    [ObservableProperty]
    private string _newRuleNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf";

    [ObservableProperty]
    private string _newRuleFilter = "Tank";

    [ObservableProperty]
    private string _newRuleProperty = "MaxPhysicalDamages";

    [ObservableProperty]
    private RuleOperation _newRuleOperation = RuleOperation.PercentChange;

    [ObservableProperty]
    private string _newRuleValueText = "25";

    public ObservableCollection<BalanceRule> SimpleRules { get; } = [];

    // Live Preview results
    [ObservableProperty]
    private bool _isPreviewBusy;

    [ObservableProperty]
    private string _previewSummary = "Press 'Preview Against WARNO' to see exact old → new values.";

    public ObservableCollection<RuleEditPreview> PreviewEdits { get; } = [];

    // Interactive Advanced NDF Browser & Override Composer
    [ObservableProperty]
    private string _selectedNdfFile = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf";

    [ObservableProperty]
    private string _ndfSearchQuery = string.Empty;

    [ObservableProperty]
    private string _ndfBrowserStatus = "Select an NDF file and click Load from WARNO.";

    [ObservableProperty]
    private string _newOverrideObject = string.Empty;

    [ObservableProperty]
    private string _newOverrideProperty = string.Empty;

    [ObservableProperty]
    private string _newOverrideValue = string.Empty;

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
    private bool _includeCadavreAndShowroom = true;

    [ObservableProperty]
    private bool _includeSoundAndEffects;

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

    [ObservableProperty]
    private string _scenarioScanStatus = "Click 'Scan WARNO Maps' to load installed skirmish scenarios.";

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

    public bool IsSimpleDataMode => !IsAdvancedNdfMode;
    public bool CanRunBuild => !IsBuilding && _warnoPaths is not null;
    public string CompatibilityBadge => Project.RequiresRuntimeLoader
        ? "Single-Player (WarnoModLoader)"
        : "Multiplayer Safe (Standard Mod)";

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

        _currentPlan = _buildPlanner.Plan(Project);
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

    partial void OnIsAdvancedNdfModeChanged(bool value) => OnPropertyChanged(nameof(IsSimpleDataMode));

    partial void OnAiLogicEnabledChanged(bool value)
    {
        Project.AiLogic.Enabled = value;
        RefreshPlan();
    }

    partial void OnIsBuildingChanged(bool value) => OnPropertyChanged(nameof(CanRunBuild));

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
        if (value is null) return;

        NewOverrideObject = value.Name;
        FlattenProperties(value.Name, value, string.Empty, SelectedObjectProperties);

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
        if (SourceEntries.Any(e => e.ModName.Equals(mod.Name, StringComparison.OrdinalIgnoreCase)))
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
    }

    // --- Layer 2: Simple Rules ---
    [RelayCommand]
    private void AddCustomBalanceRule()
    {
        if (string.IsNullOrWhiteSpace(NewRuleProperty))
        {
            StatusMessage = "Enter a Property Name (for example MaxPhysicalDamages).";
            return;
        }

        if (!double.TryParse(NewRuleValueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericVal))
        {
            StatusMessage = "Rule Value must be a valid number.";
            return;
        }

        if (_editingRule is not null)
        {
            _editingRule.Name = string.IsNullOrWhiteSpace(NewRuleName) ? $"{NewRuleProperty} ({NewRuleOperation} {numericVal})" : NewRuleName.Trim();
            _editingRule.RelativeNdfPath = NewRuleNdfPath.Trim();
            _editingRule.TargetFilter = NewRuleFilter.Trim();
            _editingRule.PropertyPath = NewRuleProperty.Trim();
            _editingRule.Operation = NewRuleOperation;
            _editingRule.Value = numericVal;

            var idx = SimpleRules.IndexOf(_editingRule);
            if (idx >= 0) SimpleRules[idx] = _editingRule;
            StatusMessage = $"Updated rule '{_editingRule.Name}'.";
            _editingRule = null;
            RefreshPlan();
            return;
        }

        var rule = new BalanceRule
        {
            Name = string.IsNullOrWhiteSpace(NewRuleName) ? $"{NewRuleProperty} ({NewRuleOperation} {numericVal})" : NewRuleName.Trim(),
            RelativeNdfPath = NewRuleNdfPath.Trim(),
            TargetFilter = NewRuleFilter.Trim(),
            PropertyPath = NewRuleProperty.Trim(),
            Operation = NewRuleOperation,
            Value = numericVal,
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
        NewRuleNdfPath = rule.RelativeNdfPath;
        NewRuleFilter = rule.TargetFilter;
        NewRuleProperty = rule.PropertyPath;
        NewRuleOperation = rule.Operation;
        NewRuleValueText = rule.Value.ToString(CultureInfo.InvariantCulture);
        StatusMessage = $"Editing '{rule.Name}' — modify fields above and click '+ Add / Save Rule'.";
    }

    [RelayCommand]
    private void CreateCompleteUnit()
    {
        var blueprint = new NewUnitBlueprint(
            NewUnitName,
            "NATO",
            int.TryParse(NewUnitCostText, out var c) ? c : 250,
            int.TryParse(NewUnitHealthText, out var h) ? h : 10,
            int.TryParse(NewUnitSpeedText, out var s) ? s : 70,
            NewUnitWeaponName,
            int.TryParse(NewUnitWeaponRangeText, out var r) ? r : 2275,
            SelectedEntityArchetype,
            string.IsNullOrWhiteSpace(NewUnitTemplateName) ? "Descriptor_Unit_M1A1_Abrams_US" : NewUnitTemplateName.Trim(),
            IncludeCadavreAndShowroom,
            IncludeSoundAndEffects);

        var bundle = EntityCreatorService.CreateCompleteUnit(blueprint);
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
        StatusMessage = $"Created {SelectedEntityArchetype} '{bundle.UnitDescriptorName}' across {bundle.TouchedFiles.Count} NDF file(s) ({bundle.GeneratedAdditiveOperations.Count} clones + {bundle.GeneratedOverrides.Count} overrides).";
    }

    [RelayCommand]
    private void CreateManualList()
    {
        var name = string.IsNullOrWhiteSpace(NewManualListName) ? $"Manual List {ManualLists.Count + 1}" : NewManualListName.Trim();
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
        if (!list.ObjectNames.Contains(SelectedNdfObject.Name, StringComparer.OrdinalIgnoreCase))
        {
            list.ObjectNames.Add(SelectedNdfObject.Name);
            StatusMessage = $"Added '{SelectedNdfObject.Name}' to Manual List '{list.Name}' ({list.ObjectNames.Count} total). Use filter 'List:{list.Name}' in Simple Rules.";
        }
    }

    [RelayCommand]
    private void UseManualListInSimpleRule(ManualObjectList? list)
    {
        if (list is null) return;
        NewRuleFilter = $"List:{list.Name}";
        NewRuleNdfPath = list.RelativeNdfPath;
        IsAdvancedNdfMode = false;
        StatusMessage = $"Set Simple Rule Target Filter to 'List:{list.Name}' ({list.ObjectNames.Count} hand-picked objects).";
    }

    [RelayCommand]
    private void RemoveManualList(ManualObjectList? list)
    {
        if (list is null) return;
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
        StatusMessage = $"Added additive operation ({op.Kind}) targeting '{target}'.";
    }

    [RelayCommand]
    private void RemoveAdditiveOperation(AdditiveOperation? op)
    {
        if (op is null) return;
        Project.Data.AdditiveOperations.Remove(op);
        AdditiveOperations.Remove(op);
        RefreshPlan();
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
        NewRuleNdfPath = preset.RelativeNdfPath;
        NewRuleFilter = preset.TargetFilter;
        NewRuleProperty = preset.PropertyPath;
        NewRuleOperation = preset.Operation;
        NewRuleValueText = preset.Value.ToString(CultureInfo.InvariantCulture);
        StatusMessage = $"Loaded preset '{preset.Name}' into the editor — adjust values or click '+ Add Rule'.";
    }

    [RelayCommand]
    private void RemoveBalanceRule(BalanceRule? rule)
    {
        if (rule is null) return;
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
            var edits = await Task.Run(() => _modBuilder.PreviewDataChanges(_warnoPaths, Project));
            foreach (var edit in edits.Take(150))
            {
                PreviewEdits.Add(edit);
            }

            PreviewSummary = edits.Count == 0
                ? "0 matches found. Check your Target Filter and Property Name."
                : edits.Count > 150
                    ? $"Matched {edits.Count} values across WARNO GameData (showing first 150)."
                    : $"Matched {edits.Count} value(s) across WARNO GameData.";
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

        var path = SelectedNdfFile.Trim();
        NdfBrowserStatus = $"Loading {Path.GetFileName(path)} from WARNO base.zip...";
        FilteredNdfObjects.Clear();
        SelectedObjectProperties.Clear();

        try
        {
            var doc = await Task.Run(() =>
            {
                var text = _vanillaArchive.ReadText(_warnoPaths, path);
                return NdfParser.Parse(text);
            });

            _loadedNdfDocument = doc;
            ApplyNdfObjectFilter();
            NdfBrowserStatus = $"Loaded {doc.Objects.Count} objects from {Path.GetFileName(path)}.";
            StatusMessage = NdfBrowserStatus;
        }
        catch (Exception ex)
        {
            NdfBrowserStatus = $"Could not load NDF file: {ex.Message}";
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
        StatusMessage = $"Added override for {ov.ObjectName}.{ov.PropertyPath}.";
    }

    [RelayCommand]
    private void RemoveNdfOverride(NdfOverride? ov)
    {
        if (ov is null) return;
        Project.Data.NdfOverrides.Remove(ov);
        NdfOverrides.Remove(ov);
        RefreshPlan();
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
        var sourceName = SelectedDiscoveredScenario?.Name ?? "Conq_2x2_Death_Row";
        var newName = SelectedDiscoveredScenario?.SuggestedConvertedName()
                      ?? $"{ScenarioScanner.SwapModeTag(sourceName, NewScenarioMode)}_WS_{Scenarios.Count + 1}";
        var lobby = string.IsNullOrWhiteSpace(NewScenarioLobbyName)
            ? $"{sourceName} ({NewScenarioMode})"
            : NewScenarioLobbyName.Trim();
        var players = int.TryParse(NewScenarioPlayersText, out var p) ? Math.Clamp(p, 2, 20) : 4;
        var scale = double.TryParse(NewScenarioZoneScaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out var sc) ? sc : 100.0;

        var entry = new ScenarioEntry
        {
            SourceScenarioName = sourceName,
            NewScenarioName = newName,
            LobbyDisplayName = lobby,
            TargetMode = NewScenarioMode,
            PlayerSlots = players,
            ZonePointScalePercent = scale,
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

        if (graph.Nodes.Count > 0)
        {
            var prev = graph.Nodes[^1];
            graph.Edges.Add(new LogicEdge { FromNodeId = prev.Id, FromPort = "out", ToNodeId = node.Id, ToPort = "in" });
        }

        graph.Nodes.Add(node);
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
            StatusMessage = $"Imported {imported.SimpleRules.Count} rule(s) and {imported.NdfOverrides.Count} override(s) from {Path.GetFileName(path)}.";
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
        StatusMessage = $"Easy Builder created '{graph.Name}'.";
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

        _projectStore.Save(Project);
        IsBuilding = true;
        BuildLogs.Clear();
        StatusMessage = "Building mod with WARNO SDK...";

        void AppendLog(string line) =>
            Dispatcher.UIThread.Post(() => BuildLogs.Add(line));

        try
        {
            await _modBuilder.BuildAndActivateAsync(_warnoPaths, Project, AppendLog);
            RefreshLoaderStatus();
            StatusMessage = $"Built and activated '{Project.Name}' in WARNO!";
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR: {ex.Message}");
            StatusMessage = $"Build failed: {ex.Message}";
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
            ? _loadedNdfDocument.Objects.Take(200)
            : _loadedNdfDocument.Objects
                .Where(o => o.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            o.TypeName.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(200);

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
        foreach (var prop in obj.Properties)
        {
            var fullProp = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            switch (prop.Value)
            {
                case NdfPrimitiveValue prim:
                    output.Add(new NdfPropertyRow(objectName, fullProp, prim.Raw));
                    break;
                case NdfObjectValue nested:
                    FlattenProperties(objectName, nested.Object, fullProp, output);
                    break;
                case NdfListValue list:
                    var idx = 0;
                    foreach (var item in list.Items)
                    {
                        if (item is NdfObjectValue listObj)
                        {
                            FlattenProperties(objectName, listObj.Object, $"{fullProp}[{idx}]", output);
                        }
                        idx++;
                    }
                    break;
            }
        }
    }

    private void RefreshPlan()
    {
        CurrentPlan = _buildPlanner.Plan(Project);
        OnPropertyChanged(nameof(CompatibilityBadge));
    }
}
