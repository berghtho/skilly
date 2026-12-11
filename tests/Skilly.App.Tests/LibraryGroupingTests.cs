using Skilly.Skills;
using Skilly.State;
using Skilly.ViewModels;
using Skilly.Infrastructure;
using System.IO;

namespace Skilly.App.Tests;

public sealed class LibraryGroupingTests
{
    [Theory]
    [InlineData("github")]
    [InlineData("skills")]
    [InlineData("apm")]
    public void Failed_check_offers_replacement_and_uninstall_for_a_healthy_managed_skill(string provider)
    {
        var record = Record(provider, "acme", "toolbox", "source", "alpha");
        record.LatestCheck = new CheckSnapshot { Status = UpdateStatus.Current, InstalledRevision = "v1", CheckedAt = DateTimeOffset.Now, IsStale = true, Failure = "Malformed provider response" };
        var row = new InventoryRow(Entry("alpha", record));
        Assert.True(row.CanManagedReinstall);
        Assert.True(row.CanReplaceFromRow);
        Assert.True(row.CanUninstall);
        Assert.False(row.CanUpdate);
        Assert.Contains("Replace install", row.ActionState);
        Assert.StartsWith("Check Failed", row.UpdateStatus);
    }

    [Fact]
    public void Hidden_skills_survive_reload_and_restart_and_show_hidden_defaults_off()
    {
        var root = Path.Combine(Path.GetTempPath(), "skilly-hidden-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new HiddenSkillsStore(Path.Combine(root, "hidden.json"));
            var model = new MainViewModel(store) { GroupByLibrary = true };
            var snapshot = Snapshot(Entry("alpha"), Entry("beta"));
            model.LoadInventory(snapshot);
            ExpandAll(model);
            model.SelectedRow = model.Rows.OfType<InventoryRow>().Single(row => row.Name == "alpha");
            model.ToggleHidden(model.SelectedRow);
            Assert.Null(model.SelectedRow);
            Assert.Equal("beta", Assert.Single(model.Rows.OfType<InventoryRow>()).Name);
            Assert.Equal(1, model.Filters[0].Count);
            Assert.Equal(2, model.AllEntries.Count);
            model.LoadInventory(snapshot);
            Assert.Single(model.Rows.OfType<InventoryRow>());
            var restarted = new MainViewModel(store) { GroupByLibrary = false };
            restarted.LoadInventory(snapshot);
            Assert.False(restarted.ShowHidden);
            Assert.Single(restarted.Rows);
            restarted.ShowHidden = true;
            Assert.Equal(2, restarted.Rows.Count);
            var hidden = restarted.Rows.OfType<InventoryRow>().Single(row => row.Name == "alpha");
            Assert.True(hidden.IsHidden);
            Assert.Equal("Unhide Skill", hidden.HideActionLabel);
            restarted.ToggleHidden(hidden);
            restarted.ShowHidden = false;
            Assert.Equal(2, restarted.Rows.Count);
            Assert.Empty(store.Load());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Status_sort_prioritizes_health_then_updates_and_keeps_stale_checks_visible()
    {
        var current = Record("github", "acme", "toolbox", "github.com/acme/toolbox", "current");
        current.LatestCheck = new CheckSnapshot { Status = UpdateStatus.Current, InstalledRevision = "v1", CheckedAt = DateTimeOffset.Now };
        var update = Record("github", "acme", "toolbox", "github.com/acme/toolbox", "update");
        update.LatestCheck = new CheckSnapshot { Status = UpdateStatus.UpdateAvailable, InstalledRevision = "v1", CheckedAt = DateTimeOffset.Now };
        var stale = Record("github", "acme", "toolbox", "github.com/acme/toolbox", "stale");
        stale.LatestCheck = new CheckSnapshot { Status = UpdateStatus.Current, InstalledRevision = "v1", CheckedAt = DateTimeOffset.Now, IsStale = true, Failure = "Network unavailable" };
        var model = new MainViewModel { GroupByLibrary = false };
        model.LoadInventory(Snapshot(Entry("current", current), Entry("update", update), Entry("stale", stale), Entry("broken", health: InstallationHealth.ExposureProblem)));
        model.SortBy(InventorySortColumn.Status);
        Assert.Equal(["broken", "update", "stale", "current"], model.Rows.Cast<InventoryRow>().Select(row => row.Name));
        Assert.False(model.Rows.Cast<InventoryRow>().Single(row => row.Name == "current").HasStatusDeviation);
        var staleRow = model.Rows.Cast<InventoryRow>().Single(row => row.Name == "stale");
        Assert.Equal("Outline", staleRow.UpdateKind);
        Assert.Equal("Check Failed", staleRow.StatusUpdateText);
        Assert.False(staleRow.CanUpdate);
        stale.LatestCheck.IsStale = false;
        stale.LatestCheck.Status = UpdateStatus.SourceUnavailable;
        Assert.Equal("Source Unavailable", staleRow.StatusUpdateText);
        model.SortBy(InventorySortColumn.Status);
        Assert.Equal("current", ((InventoryRow)model.Rows[0]).Name);
    }

    [Fact]
    public void Reload_refreshes_selected_segment_count_and_update_all_count_without_losing_filter()
    {
        var model = new MainViewModel { GroupByLibrary = false };
        model.LoadInventory(Snapshot(Entry("alpha")));
        model.SelectedFilter = model.Filters.Single(filter => filter.Name == "Healthy");
        model.LoadInventory(Snapshot(Entry("alpha"), Entry("beta")));
        Assert.Same(model.Filters.Single(filter => filter.Name == "Healthy"), model.SelectedFilter);
        Assert.Equal(2, model.SelectedFilter.Count);
        Assert.Equal(0, model.UpdatableCount);
    }

    [Fact]
    public void Library_key_uses_normalized_source_for_github_and_repository_for_other_providers()
    {
        var github = new InventoryRow(Entry("alpha", Record("github", "acme", "toolbox", "github.com/acme/toolbox", "alpha")));
        var managedSkills = new InventoryRow(Entry("beta", Record("skills", "acme", "acme/library", "https://example.test/acme/library", "beta")));
        var attributedSkills = new InventoryRow(Entry(
            "gamma",
            attribution: new ProviderAttribution("skills", "1.5.23", "acme/library", "acme/library", "gamma", "latest", default)));
        var unattributed = new InventoryRow(Entry("delta"));

        Assert.Equal("github|github.com/acme/toolbox", github.LibraryKey);
        Assert.Equal("acme/toolbox", github.LibraryLabel);
        Assert.Equal("GitHub", github.LibraryProviderLabel);
        Assert.Equal("skills|acme/library", managedSkills.LibraryKey);
        Assert.Equal(managedSkills.LibraryKey, attributedSkills.LibraryKey);
        Assert.Null(unattributed.LibraryKey);
    }

    [Fact]
    public void Grouped_view_lists_each_library_header_before_its_members_and_unattributed_last()
    {
        var viewModel = new MainViewModel { GroupByLibrary = true };
        viewModel.LoadInventory(Snapshot(
            Entry("alpha", Record("github", "acme", "toolbox", "github.com/acme/toolbox", "alpha")),
            Entry("beta", Record("github", "acme", "toolbox", "github.com/acme/toolbox", "beta")),
            Entry("gamma", Record("apm", "contoso", "contoso.pack", "contoso.pack", "gamma")),
            Entry("delta")));
        ExpandAll(viewModel);

        var rows = viewModel.Rows.ToList();
        Assert.Equal(7, rows.Count);
        var githubHeader = Assert.IsType<LibraryGroupRow>(rows[0]);
        Assert.Equal("acme/toolbox", githubHeader.Label);
        Assert.Equal(2, githubHeader.Members.Count);
        Assert.Equal(["alpha", "beta"], rows.Skip(1).Take(2).Cast<InventoryRow>().Select(static row => row.Name));
        var apmHeader = Assert.IsType<LibraryGroupRow>(rows[3]);
        Assert.Equal("contoso.pack", apmHeader.Label);
        Assert.Equal("Microsoft APM", apmHeader.ProviderLabel);
        var unattributedHeader = Assert.IsType<LibraryGroupRow>(rows[5]);
        Assert.Equal("No recorded Skill Library", unattributedHeader.Label);
        Assert.Null(unattributedHeader.Key);
        Assert.False(unattributedHeader.CanUpdateLibrary);
    }

    [Theory]
    [InlineData("github")]
    [InlineData("skills")]
    [InlineData("apm")]
    public void Current_library_can_refresh_to_choose_new_source_skills(string provider)
    {
        var record = Record(provider, "acme", "toolbox", "github.com/acme/toolbox", "alpha");
        record.LatestCheck = new CheckSnapshot
        {
            Status = UpdateStatus.Current,
            InstalledRevision = record.InstalledRevision,
            CheckedAt = DateTimeOffset.Now,
        };
        var model = new MainViewModel { GroupByLibrary = true };
        model.LoadInventory(Snapshot(Entry("alpha", record)));

        var library = Assert.IsType<LibraryGroupRow>(model.Rows[0]);
        Assert.Equal(0, library.UpdatableCount);
        Assert.True(library.CanUpdateLibrary);
    }

    [Fact]
    public void Library_refresh_is_disabled_during_inspection_maintenance_and_recovery()
    {
        var model = new MainViewModel { GroupByLibrary = false };
        Assert.True(model.CanMaintainLibraries);
        model.InspectionInProgress = true;
        Assert.False(model.CanMaintainLibraries);
        model.InspectionInProgress = false;
        model.MaintenanceBusy = true;
        Assert.False(model.CanMaintainLibraries);
        model.MaintenanceBusy = false;
        Assert.True(model.CanMaintainLibraries);
        model.EnterRecoveryRequired("Recovery Required");
        Assert.False(model.CanMaintainLibraries);
    }

    [Fact]
    public void New_view_model_groups_by_library_with_every_library_collapsed_and_skips_update_review()
    {
        var viewModel = new MainViewModel();
        viewModel.LoadInventory(Snapshot(
            Entry("alpha", Record("github", "acme", "toolbox", "github.com/acme/toolbox", "alpha")),
            Entry("gamma", Record("apm", "contoso", "contoso.pack", "contoso.pack", "gamma")),
            Entry("delta")));

        Assert.True(viewModel.GroupByLibrary);
        Assert.False(viewModel.ReviewUpdatesFirst);
        Assert.Equal(3, viewModel.Rows.Count);
        Assert.All(viewModel.Rows, static row => Assert.False(Assert.IsType<LibraryGroupRow>(row).IsExpanded));
    }

    [Fact]
    public void Expanding_a_library_shows_member_rows_and_survives_inventory_reload()
    {
        var viewModel = new MainViewModel();
        InventoryEntry[] entries =
        [
            Entry("alpha", Record("github", "acme", "toolbox", "github.com/acme/toolbox", "alpha")),
            Entry("beta", Record("github", "acme", "toolbox", "github.com/acme/toolbox", "beta")),
        ];
        viewModel.LoadInventory(Snapshot(entries));

        var header = Assert.IsType<LibraryGroupRow>(Assert.Single(viewModel.Rows));
        header.IsExpanded = true;
        Assert.Equal(3, viewModel.Rows.Count);

        viewModel.LoadInventory(Snapshot(entries));
        var reloadedHeader = Assert.IsType<LibraryGroupRow>(viewModel.Rows[0]);
        Assert.True(reloadedHeader.IsExpanded);
        Assert.Equal(3, viewModel.Rows.Count);

        reloadedHeader.IsExpanded = false;
        Assert.IsType<LibraryGroupRow>(Assert.Single(viewModel.Rows));
    }

    private static void ExpandAll(MainViewModel viewModel)
    {
        foreach (var header in viewModel.Rows.OfType<LibraryGroupRow>().ToList())
        {
            header.IsExpanded = true;
        }
    }

    [Fact]
    public void Ungrouped_view_stays_flat()
    {
        var viewModel = new MainViewModel { GroupByLibrary = false };
        viewModel.LoadInventory(Snapshot(
            Entry("alpha", Record("github", "acme", "toolbox", "github.com/acme/toolbox", "alpha")),
            Entry("delta")));

        Assert.All(viewModel.Rows, static row => Assert.IsType<InventoryRow>(row));
        Assert.Equal(2, viewModel.Rows.Count);
    }

    [Fact]
    public void Library_change_diff_reports_added_removed_and_missing_members()
    {
        List<LibraryMemberState> before =
        [
            new(@"C:\home\.agents\skills\alpha", "alpha", Present: true),
            new(@"C:\home\.agents\skills\beta", "beta", Present: true),
            new(@"C:\home\.agents\skills\gamma", "gamma", Present: true),
        ];
        List<LibraryMemberState> after =
        [
            new(@"C:\HOME\.agents\skills\ALPHA", "alpha", Present: true),
            new(@"C:\home\.agents\skills\gamma", "gamma", Present: false),
            new(@"C:\home\.agents\skills\delta", "delta", Present: true),
        ];

        var changes = LibraryChangeDiff.Compute(before, after);

        Assert.True(changes.HasChanges);
        Assert.Equal(["delta"], changes.AddedSkills);
        Assert.Equal(["beta", "gamma"], changes.RemovedSkills);
    }

    [Fact]
    public void Library_change_diff_reports_no_changes_for_identical_membership()
    {
        List<LibraryMemberState> members = [new(@"C:\home\.agents\skills\alpha", "alpha", Present: true)];

        var changes = LibraryChangeDiff.Compute(members, members);

        Assert.False(changes.HasChanges);
        Assert.Empty(changes.AddedSkills);
        Assert.Empty(changes.RemovedSkills);
    }

    private static InventorySnapshot Snapshot(params InventoryEntry[] entries)
        => new(entries, DateTimeOffset.Now);

    private static InventoryEntry Entry(
        string folder,
        ManagementRecord? record = null,
        ProviderAttribution? attribution = null,
        InstallationHealth health = InstallationHealth.Healthy)
        => new()
        {
            FolderName = folder,
            LocalPath = $@"C:\home\.agents\skills\{folder}",
            RootKind = RootKind.CanonicalAgents,
            Kind = EntryKind.RealFolder,
            ManagementStatus = record is null ? ManagementStatus.Unmanaged : ManagementStatus.Managed,
            Health = health,
            Metadata = new SkillMetadata(MetadataReadStatus.Valid, folder, "Test skill.", null),
            Exposures = new Dictionary<Harness, HarnessExposure>
            {
                [Harness.OpenCode] = HarnessExposure.Canonical(),
                [Harness.Codex] = HarnessExposure.Canonical(),
                [Harness.ClaudeCode] = HarnessExposure.Canonical(),
                [Harness.GitHubCopilot] = HarnessExposure.Canonical(),
                [Harness.Antigravity] = HarnessExposure.Canonical(),
            },
            ManagementRecord = record,
            ProviderAttribution = attribution,
        };

    private static ManagementRecord Record(
        string provider,
        string owner,
        string repository,
        string normalizedSource,
        string folder)
        => new()
        {
            InstallationId = $"install-{folder}",
            CanonicalPath = $@"C:\home\.agents\skills\{folder}",
            Provenance = new ProvenanceInfo
            {
                SourceProvider = provider,
                OriginalReference = normalizedSource,
                NormalizedSource = normalizedSource,
                Host = "github.com",
                Owner = owner,
                Repository = repository,
                SourceSkillPath = folder,
                TrackingRule = "main",
                ResolvedCommit = "abcdef1234567890",
                SelectedContentIdentity = "content-identity",
                ProviderVersion = "1.0.0",
            },
            InstalledRevision = "abcdef1234567890",
            InstalledPayloadHash = "payload-hash",
            InstalledFileCount = 1,
            ProviderEvidence = "evidence",
        };
}
