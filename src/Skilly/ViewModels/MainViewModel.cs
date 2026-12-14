using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using Skilly.Skills;
using Skilly.State;
using Skilly.Providers.SkillsCli;
using Skilly.Providers.Apm;
using Skilly.Infrastructure;

namespace Skilly.ViewModels;

public sealed record FilterCount(string Name, int Count);

public record StatusUpdate(string Message, DateTimeOffset Timestamp);

public sealed record ExposureRow(string Harness, string Mode, string ModeKind, string Detail)
{
    public string Abbreviation => Harness switch { "OpenCode" => "OC", "Codex" => "CX", "Claude Code" => "CC", "Antigravity" => "AG", _ => "GH" };
    public string Label => Harness switch { "Claude Code" => "CLAUDE", "GitHub Copilot" => "COPILOT", _ => Harness.ToUpperInvariant() };
    public bool IsExposed => ModeKind is "Tinted" or "Outline";
    public bool HasProblem => ModeKind == "Problem";
}

public sealed class InventoryRow
{
    public InventoryRow(InventoryEntry entry)
    {
        Entry = entry;
        RootLabel = entry.RootKind switch
        {
            RootKind.CanonicalAgents => ".agents\\skills",
            RootKind.ClaudeSkills => ".claude\\skills",
            RootKind.CopilotSkills => ".copilot\\skills",
            RootKind.OpenCodeConfigSkills => ".config\\opencode\\skills",
            RootKind.CodexLegacySkills => ".codex\\skills (legacy)",
            RootKind.AntigravityConfigSkills => ".gemini\\config\\skills",
            RootKind.GeminiSkills => ".gemini\\skills (CLI only)",
            RootKind.AntigravityLegacySkills => ".gemini\\antigravity\\skills (legacy, not read)",
            RootKind.AntigravityCliSkills => ".gemini\\antigravity-cli\\skills (CLI only)",
            _ => entry.RootKind.ToString(),
        };
        ExposuresSummary = $"{entry.Exposures.Values.Count(static value => IsExposed(value.State))} of {HarnessCount} harnesses exposed";
        ExposureDisplay = new Dictionary<string, HarnessExposure>
        {
            ["OpenCode"] = entry.Exposures[Harness.OpenCode],
            ["Codex"] = entry.Exposures[Harness.Codex],
            ["ClaudeCode"] = entry.Exposures[Harness.ClaudeCode],
            ["GitHubCopilot"] = entry.Exposures[Harness.GitHubCopilot],
            ["Antigravity"] = entry.Exposures[Harness.Antigravity],
        };
        (Harness Harness, string Label)[] harnesses =
        [
            (Harness.OpenCode, "OpenCode"),
            (Harness.Codex, "Codex"),
            (Harness.ClaudeCode, "Claude Code"),
            (Harness.GitHubCopilot, "GitHub Copilot"),
            (Harness.Antigravity, "Antigravity"),
        ];
        ExposureCells = [.. harnesses.Select(harness => IsExposed(entry.Exposures[harness.Harness].State))];
        ExposedCount = ExposureCells.Count(static exposed => exposed);
        ExposuresLabel = $"{ExposedCount}/{HarnessCount}";
        ExposureRows = [.. harnesses.Select(harness =>
        {
            var exposure = entry.Exposures[harness.Harness];
            var mode = exposure.State == ExposureState.None ? "Not exposed" : exposure.Display;
            var kind = exposure.State switch
            {
                ExposureState.Canonical or ExposureState.Direct => "Tinted",
                ExposureState.VerifiedJunction => "Outline",
                ExposureState.None => "Plain",
                _ => "Problem",
            };
            return new ExposureRow(harness.Label, mode, kind, exposure.Detail);
        })];
    }

    private static readonly int HarnessCount = Enum.GetValues<Harness>().Length;

    private static bool IsExposed(ExposureState state)
        => state is ExposureState.Canonical or ExposureState.Direct or ExposureState.VerifiedJunction;

    public InventoryEntry Entry { get; }

    public IReadOnlyDictionary<string, HarnessExposure> ExposureDisplay { get; }

    public IReadOnlyList<bool> ExposureCells { get; }

    public int ExposedCount { get; }

    public string ExposuresLabel { get; }

    public IReadOnlyList<ExposureRow> ExposureRows { get; }

    public string Name => Entry.FolderName;

    public string DisplayName => Entry.DisplayName;

    public string RootLabel { get; }
    public bool IsHidden { get; init; }
    public string HideActionLabel => IsHidden ? "Unhide Skill" : "Hide Skill";

    private ManagementRecord? Record => Entry.ManagementRecord ?? Entry.AdoptionEvidence?.ProposedRecord;

    private ProviderAttribution? Attribution => Entry.ProviderAttribution;

    private CheckSnapshot? Check => Record?.LatestCheck;

    public string Provenance => Record is not null
        ? Record.Provenance.SourceProvider switch
        {
            "github" => $"GitHub - {Record.Provenance.Owner}/{Record.Provenance.Repository}",
            "skills" => $"skills@{Record.Provenance.ProviderVersion} - {Record.Provenance.Repository}",
            "apm" => $"Microsoft APM {Record.Provenance.ProviderVersion} - {Record.Provenance.Repository}",
            _ => Record.Provenance.SourceProvider,
        }
        : Attribution?.SourceProvider switch
        {
            "skills" => $"skills@{Attribution.ProviderVersion} - {Attribution.Repository}",
            "apm" => $"Microsoft APM - {Attribution.Repository}",
            _ => "Not recorded",
        };

    public string Source => Record?.Provenance.OriginalReference ?? Attribution?.OriginalReference ?? "Not recorded";

    public string? SourceUrl => Infrastructure.SkillNavigation.SourceUrl(Source);
    public bool CanOpenSource => SourceUrl is not null;
    public bool CanOpenFolder => System.IO.Directory.Exists(Entry.LocalPath);
    public bool CanReadSkillMarkdown => System.IO.File.Exists(System.IO.Path.Combine(Entry.LocalPath, "SKILL.md"));

    public string SourceSkillPath => Record?.Provenance.SourceSkillPath ?? Attribution?.SourceSkillPath ?? "Not recorded";

    public string TrackingRule => Record is not null
        ? $"{Record.Provenance.TrackingRule} ({Record.Provenance.TrackingRuleKind})"
        : Attribution is not null
            ? $"{Attribution.TrackingRule} ({Attribution.TrackingRuleKind})"
            : "Not recorded";

    // Skill Library identity: one key per (Source Provider, source). GitHub records need the
    // normalized source because Repository alone is ambiguous across owners; skills/APM records
    // use Repository so managed records and lock-file attributions of the same source align.
    public string? LibraryKey => Record is not null
        ? $"{Record.Provenance.SourceProvider}|{(string.Equals(Record.Provenance.SourceProvider, "github", StringComparison.Ordinal)
            ? Record.Provenance.NormalizedSource
            : Record.Provenance.Repository)}"
        : Attribution is not null
            ? $"{Attribution.SourceProvider}|{Attribution.Repository}"
            : null;

    public string LibraryLabel => Record is not null
        ? string.Equals(Record.Provenance.SourceProvider, "github", StringComparison.Ordinal)
            ? $"{Record.Provenance.Owner}/{Record.Provenance.Repository}"
            : Record.Provenance.Repository
        : Attribution?.Repository ?? "No recorded Skill Library";

    public string LibraryProviderLabel => (Record?.Provenance.SourceProvider ?? Attribution?.SourceProvider) switch
    {
        "github" => "GitHub",
        "skills" => "skills",
        "apm" => "Microsoft APM",
        _ => string.Empty,
    };

    public string Management => Entry.ManagementStatus switch
    {
        ManagementStatus.Managed => "Managed",
        ManagementStatus.VerifiedAdoptionAvailable => "Verified Adoption Available",
        ManagementStatus.Unmanaged => "Unmanaged",
        _ => Entry.ManagementStatus.ToString(),
    };

    public string ManagementShort => Entry.ManagementStatus == ManagementStatus.VerifiedAdoptionAvailable
        ? "Verified Adoption"
        : Management;

    public bool HealthIsHealthy => Entry.Health == InstallationHealth.Healthy;

    public string UpdateKind => StatusUpdateText switch
    {
        "Update Available" => "Available",
        "Not checked" => "Faint",
        "Source Unavailable" or "Check Failed" => "Outline",
        _ => "Muted",
    };

    // Stale results remain visible as failed checks, never as a clean dash.
    public string StatusUpdateText => Check?.IsStale == true ? "Check Failed"
        : Check?.Status == State.UpdateStatus.SourceUnavailable ? "Source Unavailable"
        : Check?.Failure is not null ? "Check Failed" : UpdateStatus;
    public bool HasUpdateDeviation => UpdateKind is "Available" or "Outline";
    public bool HasStatusDeviation => !HealthIsHealthy || HasUpdateDeviation;
    public int StatusPriority => !HealthIsHealthy ? 0 : UpdateKind == "Available" ? 1 : UpdateKind == "Outline" ? 2 : 3;
    public string LibraryDetail => string.IsNullOrEmpty(LibraryProviderLabel) ? LibraryLabel : $"{LibraryLabel} · {LibraryProviderLabel}";

    public string Health => Entry.Health switch
    {
        InstallationHealth.Healthy => "Healthy",
        InstallationHealth.LocallyModified => "Locally Modified",
        InstallationHealth.Missing => "Missing",
        InstallationHealth.ExposureProblem => "Exposure Problem",
        InstallationHealth.InvalidMetadata => "Invalid Metadata",
        InstallationHealth.Collision => "Collision",
        _ => Entry.Health.ToString(),
    };

    public string UpdateStatus
    {
        get
        {
            if (Entry.Health == InstallationHealth.LocallyModified)
            {
                return "Not available (locally modified)";
            }

            var value = Check?.Status switch
            {
                State.UpdateStatus.Current => "Current",
                State.UpdateStatus.UpdateAvailable => "Update Available",
                State.UpdateStatus.Pinned => "Pinned",
                State.UpdateStatus.SourceUnavailable => "Source Unavailable",
                State.UpdateStatus.CheckFailed => "Check Failed",
                _ => "Not checked",
            };
            return Check?.IsStale == true ? "Check Failed (previous result: " + value + ")" : value;
        }
    }

    public string InstalledRevision => FormatRevision(
        Check?.InstalledRevision ?? Record?.InstalledRevision,
        Check?.InstalledRevisionDate);

    public string AvailableRevision => FormatRevision(Check?.AvailableRevision, Check?.AvailableRevisionDate);

    public string LastChecked => Check is null ? "Not checked" : Check.CheckedAt.ToString("yyyy-MM-dd HH:mm:ss zzz");

    public string CheckNotice => Check?.Failure ?? Check?.Warning ?? string.Empty;

    public bool HasCheckNotice => CheckNotice.Length > 0;

    public bool CanUpdate => Entry.Health == InstallationHealth.Healthy
                             && Check?.Status == State.UpdateStatus.UpdateAvailable
                             && !Check.IsStale
                               && Check.Failure is null;

    public bool CanAdopt => Entry.ManagementStatus == ManagementStatus.VerifiedAdoptionAvailable
                            && Entry.Health == InstallationHealth.Healthy
                            && Entry.AdoptionEvidence is not null;

    public bool CanManagedReinstall => Record?.Provenance.SourceProvider is "github" or "skills" or ApmClient.ProviderId
                                       && Entry.ManagementStatus == ManagementStatus.Managed
                                       && Entry.Health is InstallationHealth.Healthy or InstallationHealth.LocallyModified or InstallationHealth.ExposureProblem;

    public bool CanReplaceFromRow => CanManagedReinstall
        && (Check?.IsStale == true || Check?.Status is State.UpdateStatus.CheckFailed or State.UpdateStatus.SourceUnavailable);

    public bool CanUninstall => Entry.ManagementStatus == ManagementStatus.Managed
                                && Entry.Health == InstallationHealth.Healthy;

    public bool CanRemoveLocalFolder => Entry.ManagementStatus == ManagementStatus.Unmanaged
                                        && Entry.Kind == EntryKind.RealFolder;

    public string ActionState => Entry.Health switch
    {
        InstallationHealth.Collision => $"Compare the conflicting paths listed above. Keep the intended Skill Installation and move the conflicting folder manually, then Refresh checks. Skilly will not overwrite it. Local path: {Entry.LocalPath}",
        InstallationHealth.ExposureProblem => CanManagedReinstall
            ? "Use Replace install to restore source content and exposures after reviewing the replacement paths. Local edits will be replaced."
            : "Inspect the affected Harness Exposure and its target above. Resolve the missing or conflicting reference manually, then Refresh checks.",
        InstallationHealth.InvalidMetadata => $"Read SKILL.md and the metadata error above. Correct the file outside Skilly, then Refresh checks. Local path: {Entry.LocalPath}",
        InstallationHealth.Missing => $"Restore the recorded installation from your backup, then Refresh checks. Skilly cannot safely update a missing installation. Expected path: {Entry.LocalPath}",
        _ => CanAdopt
            ? "Direct Adoption is available. It records verified Provenance and preserves Skill content."
            : CanUpdate
            ? "A verified direct update is available."
            : Entry.Health == InstallationHealth.LocallyModified && CanManagedReinstall
            ? "Local edits detected. Use Replace install to fetch a clean copy from the recorded source; review the replacement paths first."
            : Entry.Health == InstallationHealth.LocallyModified
            ? "Normal update is blocked because this Skill Installation is Locally Modified. Its owning provider does not support Managed Reinstall."
                : Entry.ManagementStatus == ManagementStatus.Unmanaged
                    ? "Inspect the original Skill Library to check for verified Adoption. Skilly needs matching source content before it can manage this installation."
                    : Check?.Status == State.UpdateStatus.SourceUnavailable
                        ? "See the source diagnostic above. Use Uninstall to remove this installation, Hide Skill to keep your local copy out of the list, or Update Library to choose available Skills."
                        : Check?.Status == State.UpdateStatus.CheckFailed
                            ? "Retry Refresh checks, or use Replace install to fetch a clean copy from the recorded source. Installed content is unchanged."
                            : Check?.IsStale == true
                                ? "Retry Refresh checks, or use Replace install to fetch a clean copy from the recorded source."
                            : Check?.Status == State.UpdateStatus.Pinned
                                ? "This installation tracks an immutable revision. No moving-source update is expected."
                                : Check is null ? "Run Refresh checks to compare this installation with its source."
                                    : "No direct update is available.",
    };

    public string ExposuresSummary { get; }

    public bool MatchesSearch(string searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText))
        {
            return true;
        }

        var entry = Entry;
        return entry.FolderName.Contains(searchText, StringComparison.OrdinalIgnoreCase)
               || entry.LocalPath.Contains(searchText, StringComparison.OrdinalIgnoreCase)
               || entry.DisplayName.Contains(searchText, StringComparison.OrdinalIgnoreCase)
               || (entry.Metadata.Description?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string FormatRevision(string? revision, DateTimeOffset? date)
    {
        if (string.IsNullOrWhiteSpace(revision))
        {
            return "Not available";
        }

        var shortRevision = revision.Length > 12 ? revision[..12] : revision;
        return date is null ? shortRevision : $"{shortRevision} - {date:yyyy-MM-dd HH:mm:ss zzz}";
    }
}

public enum InventorySortColumn
{
    Name,
    Root,
    Provenance,
    Management,
    Health,
    UpdateStatus,
    Status,
    Exposures,
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private static readonly IReadOnlyList<string> FilterNames =
    [
        "All Skills",
        "Updates",
        "Attention",
        "Unmanaged",
        "Healthy",
    ];

    private string _sourceText = string.Empty;
    private string _selectedSourceProvider = "GitHub";
    private string _searchText = string.Empty;
    private FilterCount _selectedFilter;
    private InventoryRow? _selectedRow;
    private IReadOnlyList<InventoryRow> _selectedRows = [];
    private InventorySortColumn _sortColumn = InventorySortColumn.Name;
    private bool _sortDescending;
    private IReadOnlyList<FilterCount> _filters;
    private bool _recoveryRequired;
    private string _recoveryDiagnostic = string.Empty;
    private string _githubReadiness = "GitHub readiness has not been checked.";
    private string _skillsReadiness = $"{SkillsCliClient.Package} readiness has not been checked.";
    private bool _githubReadinessProblem;
    private bool _skillsReadinessProblem;
    private string _apmReadiness = "Microsoft APM readiness has not been checked.";
    private bool _apmReadinessProblem;
    private bool _hasProviderReadinessProblem;
    private bool _inspectionInProgress;
    private bool _groupByLibrary = true;
    // Libraries start collapsed; only the ones the user opens are remembered.
    private readonly HashSet<string> _expandedLibraries = new(StringComparer.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _maintenanceBusy;
    private bool _showDetails = true;
    private double _detailsWidth = 352;
    private string _operationProgress = string.Empty;
    private int _progressValue;
    private int _progressMaximum = 1;
    private GridLength _skillColumnWidth = new(1, GridUnitType.Star);
    private double _managementWidth = 150, _statusWidth = 180, _exposuresWidth = 100, _actionWidth = 96;
    public ObservableCollection<Infrastructure.OperationEntry> OperationHistory { get; } = [];
    public bool ReviewUpdatesFirst { get; set; }
    public bool MaintenanceBusy
    {
        get => _maintenanceBusy;
        set
        {
            if (!SetProperty(ref _maintenanceBusy, value)) return;
            OnPropertyChanged(nameof(MutationsAllowed)); OnPropertyChanged(nameof(CanUpdateAll)); OnPropertyChanged(nameof(CanInspectSource));
            OnPropertyChanged(nameof(CanShareSets)); OnPropertyChanged(nameof(CanExportSet));
            OnPropertyChanged(nameof(CanMaintainLibraries));
        }
    }
    public string OperationProgress { get => _operationProgress; set => SetProperty(ref _operationProgress, value); }
    public int ProgressValue { get => _progressValue; set => SetProperty(ref _progressValue, value); }
    public int ProgressMaximum { get => _progressMaximum; set => SetProperty(ref _progressMaximum, value); }
    public bool ShowDetails
    {
        get => _showDetails;
        set { if (!SetProperty(ref _showDetails, value)) return; OnPropertyChanged(nameof(DetailsWidth)); OnPropertyChanged(nameof(DetailsGap)); }
    }
    public GridLength DetailsWidth => new(ShowDetails ? _detailsWidth : 0);
    public GridLength DetailsGap => new(ShowDetails ? 12 : 0);
    public void ResizeDetails(double delta) { _detailsWidth = Math.Clamp(_detailsWidth - delta, 260, 600); OnPropertyChanged(nameof(DetailsWidth)); }
    public GridLength SkillColumnWidth => _skillColumnWidth;
    public double ManagementWidth => _managementWidth;
    public double StatusWidth => _statusWidth;
    public double ActionWidth => _actionWidth;
    public double ExposuresWidth => _exposuresWidth;
    public double InventoryMinimumWidth => (_skillColumnWidth.IsStar ? 160 : _skillColumnWidth.Value) + _managementWidth + _statusWidth + _exposuresWidth + _actionWidth + 28;
    public void ResizeColumn(int index, double actualWidth, double delta)
    {
        var width = Math.Clamp(actualWidth + delta, index == 0 ? 160 : 85, 650);
        switch (index)
        {
            case 0: _skillColumnWidth = new GridLength(width); break;
            case 1: _managementWidth = width; break;
            case 2: _statusWidth = width; break;
            case 3: _exposuresWidth = width; break;
            case 4: _actionWidth = width; break;
        }
        foreach (var property in new[] { nameof(SkillColumnWidth), nameof(ManagementWidth), nameof(StatusWidth), nameof(ActionWidth), nameof(ExposuresWidth), nameof(InventoryMinimumWidth) }) OnPropertyChanged(property);
    }

    private readonly HiddenSkillsStore? _hiddenSkillsStore;
    private HashSet<string> _hiddenPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _showHidden;

    public MainViewModel(HiddenSkillsStore? hiddenSkillsStore = null)
    {
        _hiddenSkillsStore = hiddenSkillsStore;
        string? preferenceFailure = null;
        try { _hiddenPaths.UnionWith(hiddenSkillsStore?.Load() ?? []); }
        catch (Exception exception) { preferenceFailure = "Hidden Skills preferences could not be read: " + exception.Message; }
        _filters = BuildFilters([]);
        _selectedFilter = Filters[0];
        InspectSourceCommand = new RelayCommand(_ => SetStatus("Source inspection is not available yet. Nothing changed."));
        Status = new StatusUpdate("Ready. Nothing changed.", DateTimeOffset.Now);
        if (preferenceFailure is not null) SetStatus(preferenceFailure);
    }

    public IReadOnlyList<FilterCount> Filters
    {
        get => _filters;
        private set
        {
            if (SetProperty(ref _filters, value))
            {
                _selectedFilter = value.FirstOrDefault(filter => filter.Name == _selectedFilter.Name) ?? value[0];
                OnPropertyChanged(nameof(SelectedFilter));
            }
        }
    }

    public ObservableCollection<object> Rows { get; } = [];

    public bool ShowHidden
    {
        get => _showHidden;
        set { if (SetProperty(ref _showHidden, value)) RefreshVisibility(); }
    }

    public void ToggleHidden(InventoryRow row)
    {
        var next = new HashSet<string>(_hiddenPaths, StringComparer.OrdinalIgnoreCase);
        if (row.IsHidden) next.Remove(row.Entry.LocalPath);
        else next.Add(row.Entry.LocalPath);
        try { _hiddenSkillsStore?.Save(next); }
        catch (Exception exception) { SetStatus("Hidden Skills preferences could not be saved: " + exception.Message); return; }
        _hiddenPaths = next;
        SelectedRows = [];
        _allRows = [.. _allRows.Select(item => new InventoryRow(item.Entry) { IsHidden = _hiddenPaths.Contains(item.Entry.LocalPath) })];
        RefreshVisibility();
        SelectedRow = Rows.OfType<InventoryRow>().FirstOrDefault(item => string.Equals(item.Entry.LocalPath, row.Entry.LocalPath, StringComparison.OrdinalIgnoreCase));
        SetStatus(row.IsHidden ? $"{row.Name} shown again. Files unchanged." : $"{row.Name} hidden. Use Show hidden to see it again. Files unchanged.");
    }

    private IEnumerable<InventoryRow> VisibleRows => _allRows.Where(row => ShowHidden || !row.IsHidden);

    private void RefreshVisibility()
    {
        Filters = BuildFilters(VisibleRows.ToList());
        ApplyView();
    }

    public bool GroupByLibrary
    {
        get => _groupByLibrary;
        set
        {
            if (SetProperty(ref _groupByLibrary, value))
            {
                OnPropertyChanged(nameof(MemberIndent));
                ApplyView();
            }
        }
    }

    // Indents Skill rows under their Skill Library headers in the grouped view.
    public Thickness MemberIndent => _groupByLibrary ? new Thickness(24, 0, 0, 0) : default;

    public FilterCount SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (value is not null && SetProperty(ref _selectedFilter, value))
            {
                ApplyView();
            }
        }
    }

    public InventoryRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (SetProperty(ref _selectedRow, value))
            {
                OnPropertyChanged(nameof(DetailsHeader));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(HasNoSelection));
            }
        }
    }

    public IReadOnlyList<InventoryRow> SelectedRows
    {
        get => _selectedRows;
        set
        {
            if (SetProperty(ref _selectedRows, value))
            {
                OnPropertyChanged(nameof(CanAdoptSelection));
            }
        }
    }

    public bool CanAdoptSelection => _selectedRows.Any(static row => row.CanAdopt);

    public IReadOnlyList<InventoryRow> UpdatableRows =>
        [.. _allRows.Where(static row => row.CanUpdate && row.Entry.ManagementRecord is not null)];

    public int UpdatableCount => UpdatableRows.Count;

    public bool CanUpdateAll => MutationsAllowed && UpdatableRows.Count > 0;

    public string SourceText
    {
        get => _sourceText;
        set
        {
            if (SetProperty(ref _sourceText, value))
            {
                OnPropertyChanged(nameof(CanInspectSource));
            }
        }
    }

    public bool InspectionInProgress
    {
        get => _inspectionInProgress;
        set
        {
            if (SetProperty(ref _inspectionInProgress, value))
            {
                OnPropertyChanged(nameof(CanInspectSource));
                OnPropertyChanged(nameof(CanShareSets)); OnPropertyChanged(nameof(CanExportSet));
                OnPropertyChanged(nameof(CanMaintainLibraries));
            }
        }
    }

    public bool CanInspectSource => !MaintenanceBusy && !_inspectionInProgress && !string.IsNullOrWhiteSpace(_sourceText);

    public IReadOnlyList<string> SourceProviders { get; } = ["GitHub", SkillsCliClient.Package, ApmClient.Provider];

    public string SelectedSourceProvider
    {
        get => _selectedSourceProvider;
        set => SetProperty(ref _selectedSourceProvider, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyView();
            }
        }
    }

    public StatusUpdate Status { get; private set; }

    public bool RecoveryRequired => _recoveryRequired;

    public bool MutationsAllowed => !_recoveryRequired && !MaintenanceBusy;

    public bool CanMaintainLibraries => MutationsAllowed && !InspectionInProgress;

    public bool CanShareSets => MutationsAllowed && !InspectionInProgress;
    public bool CanExportSet => CanShareSets && _allRows.Any(row => row.Entry.Kind == EntryKind.RealFolder && row.CanReadSkillMarkdown);
    public IReadOnlyList<InventoryEntry> AllEntries => _allRows.Select(row => row.Entry).ToList();

    public string RecoveryDiagnostic => _recoveryDiagnostic;

    public string GitHubReadiness => _githubReadiness;

    public string SkillsReadiness => _skillsReadiness;

    public string ApmReadiness => _apmReadiness;

    public string ProviderReadiness => string.Join(Environment.NewLine,
        new[] { _githubReadinessProblem ? _githubReadiness : null, _skillsReadinessProblem ? _skillsReadiness : null, _apmReadinessProblem ? _apmReadiness : null }
            .Where(static value => value is not null));

    public bool HasProviderReadinessProblem => _hasProviderReadinessProblem;

    public bool HasSkills => Rows.Count > 0;

    public bool HasNoSkills => _allRows.Count == 0;

    public bool HasNoMatches => _allRows.Count > 0 && Rows.Count == 0;

    public string ListSummary
    {
        get
        {
            var visible = VisibleRows.ToList();
            var attention = visible.Count(static row => row.Entry.NeedsAttention);
            var hidden = _allRows.Count(static row => row.IsHidden);
            var hiddenNote = hidden > 0 ? $" · {hidden} hidden" : string.Empty;
            return attention == 0
                ? $"{visible.Count} installations{hiddenNote}"
                : $"{visible.Count} installations · {attention} need attention{hiddenNote}";
        }
    }

    public bool HasSelection => SelectedRow is not null;

    public bool HasNoSelection => SelectedRow is null;

    public string DetailsHeader => HasSelection ? "Skill details" : "Skill details — select a Skill";

    public ICommand InspectSourceCommand { get; }

    public void Announce(string message) => SetStatus(message);

    public void SetGitHubReadiness(Providers.ProviderReadiness readiness)
    {
        _githubReadiness = readiness.Diagnostic;
        _githubReadinessProblem = !readiness.IsReady;
        _hasProviderReadinessProblem = _githubReadinessProblem || _skillsReadinessProblem || _apmReadinessProblem;
        OnPropertyChanged(nameof(GitHubReadiness));
        OnPropertyChanged(nameof(ProviderReadiness));
        OnPropertyChanged(nameof(HasProviderReadinessProblem));
    }

    public void SetSkillsReadiness(Providers.ProviderReadiness readiness)
    {
        _skillsReadiness = readiness.Diagnostic;
        _skillsReadinessProblem = !readiness.IsReady;
        _hasProviderReadinessProblem = _githubReadinessProblem || _skillsReadinessProblem || _apmReadinessProblem;
        OnPropertyChanged(nameof(SkillsReadiness));
        OnPropertyChanged(nameof(ProviderReadiness));
        OnPropertyChanged(nameof(HasProviderReadinessProblem));
    }

    public void SetApmReadiness(Providers.ProviderReadiness readiness)
    {
        _apmReadiness = readiness.Diagnostic;
        _apmReadinessProblem = !readiness.IsReady;
        _hasProviderReadinessProblem = _githubReadinessProblem || _skillsReadinessProblem || _apmReadinessProblem;
        OnPropertyChanged(nameof(ApmReadiness));
        OnPropertyChanged(nameof(ProviderReadiness));
        OnPropertyChanged(nameof(HasProviderReadinessProblem));
    }

    public void EnterRecoveryRequired(string diagnostic)
    {
        _recoveryRequired = true;
        _recoveryDiagnostic = diagnostic;
        OnPropertyChanged(nameof(RecoveryRequired));
        OnPropertyChanged(nameof(MutationsAllowed));
        OnPropertyChanged(nameof(RecoveryDiagnostic));
        OnPropertyChanged(nameof(CanUpdateAll));
        OnPropertyChanged(nameof(CanMaintainLibraries));
        SetStatus(diagnostic);
        OnPropertyChanged(nameof(CanShareSets)); OnPropertyChanged(nameof(CanExportSet));
    }

    public void LoadInventory(InventorySnapshot snapshot)
    {
        var selectedPath = SelectedRow?.Entry.LocalPath;
        _allRows = [.. snapshot.Entries.Select(entry => new InventoryRow(entry) { IsHidden = _hiddenPaths.Contains(entry.LocalPath) })];
        Filters = BuildFilters(VisibleRows.ToList());
        OnPropertyChanged(nameof(CanUpdateAll));
        OnPropertyChanged(nameof(UpdatableCount));
        OnPropertyChanged(nameof(CanExportSet));
        ApplyView();
        if (selectedPath is not null)
        {
            SelectedRow = Rows.OfType<InventoryRow>().FirstOrDefault(row =>
                string.Equals(row.Entry.LocalPath, selectedPath, StringComparison.OrdinalIgnoreCase));
        }
        SetStatus(
            $"Inventory refreshed: {snapshot.Entries.Count} installation(s), "
            + $"{snapshot.AttentionCount} need attention. Read-only scan; nothing changed."
            + string.Concat(snapshot.SetupProblems.Select(static setup => $" {setup.Harness} setup problem: {setup.Problem}")));
    }

    private List<InventoryRow> _allRows = [];

    public string NameHeader => SortHeader("SKILL", InventorySortColumn.Name);
    public string ManagementHeader => SortHeader("MANAGEMENT", InventorySortColumn.Management);
    public string StatusHeader => SortHeader("STATUS", _sortColumn is InventorySortColumn.Health or InventorySortColumn.UpdateStatus ? _sortColumn : InventorySortColumn.Status);
    public string ExposuresHeader => SortHeader("EXPOSURES", InventorySortColumn.Exposures);
    private string SortHeader(string label, InventorySortColumn column)
        => _sortColumn == column ? $"{label} {(_sortDescending ? "▼" : "▲")}" : label;

    public void SortBy(InventorySortColumn column)
    {
        if (_sortColumn == column)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            _sortDescending = false;
        }

        OnPropertyChanged(nameof(NameHeader));
        OnPropertyChanged(nameof(ManagementHeader));
        OnPropertyChanged(nameof(StatusHeader));
        OnPropertyChanged(nameof(ExposuresHeader));
        ApplyView();
    }

    private void ApplyView()
    {
        var filtered = VisibleRows.Where(row => MatchesFilter(row) && row.MatchesSearch(SearchText));
        var sorted = _sortDescending ? filtered.OrderByDescending(KeyFor(_sortColumn)) : filtered.OrderBy(KeyFor(_sortColumn));
        var materialized = sorted.ToList();

        var previouslySelected = SelectedRow;
        Rows.Clear();
        if (GroupByLibrary)
        {
            foreach (var group in materialized
                         .GroupBy(static row => row.LibraryKey ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                         .OrderBy(static group => group.Key.Length == 0 ? 1 : 0)
                         .ThenBy(static group => group.First().LibraryLabel, StringComparer.OrdinalIgnoreCase))
            {
                var members = group.ToList();
                var header = new LibraryGroupRow(
                    group.Key.Length == 0 ? null : group.Key,
                    members,
                    _expandedLibraries.Contains(group.Key),
                    OnLibraryExpansionChanged);
                Rows.Add(header);
                if (header.IsExpanded)
                {
                    foreach (var row in members)
                    {
                        Rows.Add(row);
                    }
                }
            }
        }
        else
        {
            foreach (var row in materialized)
            {
                Rows.Add(row);
            }
        }

        if (previouslySelected is not null && !Rows.Contains(previouslySelected))
        {
            SelectedRow = null;
        }

        OnPropertyChanged(nameof(HasSkills));
        OnPropertyChanged(nameof(HasNoSkills));
        OnPropertyChanged(nameof(HasNoMatches));
        OnPropertyChanged(nameof(ListSummary));
    }

    private void OnLibraryExpansionChanged(LibraryGroupRow group)
    {
        var key = group.Key ?? string.Empty;
        if (group.IsExpanded)
        {
            _expandedLibraries.Add(key);
        }
        else
        {
            _expandedLibraries.Remove(key);
        }

        ApplyView();
    }

    public IReadOnlyList<InventoryRow> LibraryMembers(string? key)
        => key is null
            ? []
            : [.. _allRows.Where(row => string.Equals(row.LibraryKey, key, StringComparison.OrdinalIgnoreCase))];

    private bool MatchesFilter(InventoryRow row)
    {
        return SelectedFilter.Name switch
        {
            "Updates" => row.CanUpdate,
            "Attention" => row.Entry.NeedsAttention,
            "Unmanaged" => row.Entry.ManagementStatus == ManagementStatus.Unmanaged,
            "Healthy" => row.Entry.Health == InstallationHealth.Healthy,
            _ => true,
        };
    }

    private static Func<InventoryRow, object> KeyFor(InventorySortColumn column) => column switch
    {
        InventorySortColumn.Root => static row => row.RootLabel,
        InventorySortColumn.Provenance => static row => row.Provenance,
        InventorySortColumn.Management => static row => row.Management,
        InventorySortColumn.Health => static row => row.Health,
        InventorySortColumn.Status => static row => row.StatusPriority,
        InventorySortColumn.UpdateStatus => static row => row.UpdateStatus,
        InventorySortColumn.Exposures => static row => row.ExposuresSummary,
        _ => static row => row.Name,
    };

    private static IReadOnlyList<FilterCount> BuildFilters(IReadOnlyList<InventoryRow> allRows)
    {
        List<FilterCount> filters =
        [
            new("All Skills", allRows.Count),
            new("Updates", allRows.Count(static row => row.CanUpdate)),
            new("Attention", allRows.Count(static row => row.Entry.NeedsAttention)),
            new("Unmanaged", allRows.Count(static row => row.Entry.ManagementStatus == ManagementStatus.Unmanaged)),
            new("Healthy", allRows.Count(static row => row.Entry.Health == InstallationHealth.Healthy)),
        ];
        return filters;
    }

    private void SetStatus(string message)
    {
        Status = new StatusUpdate(DiagnosticText.SingleLine(message), DateTimeOffset.Now);
        OnPropertyChanged(nameof(Status));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public sealed class RelayCommand(Action<object?> execute) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => execute(parameter);
}
