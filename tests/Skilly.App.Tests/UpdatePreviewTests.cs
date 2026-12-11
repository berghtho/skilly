using System.IO;
using Skilly.Infrastructure;
using Skilly.Providers;
using Skilly.Providers.Apm;
using Skilly.Providers.GitHub;
using Skilly.Providers.SkillsCli;
using Skilly.Skills;
using Skilly.State;

namespace Skilly.App.Tests;

public sealed class UpdatePreviewTests
{
    [Fact]
    public void GitHub_preview_compares_scripts_and_markdown_without_mutation_then_applies_reviewed_payload()
    {
        using var fixture = new GitHubProviderFixture();
        var inspection = fixture.Provider.Inspect(fixture.Reference).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        File.AppendAllText(Path.Combine(fixture.FixtureRoot, "files", "skills", "alpha", "SKILL.md"), "\nNew instruction.\n");
        File.WriteAllText(Path.Combine(fixture.FixtureRoot, "files", "skills", "alpha", "scripts", "run.ps1"), "'new script'\n");
        fixture.SetCommit(GitHubProviderFixture.LaterCommitSha);
        new ProviderCheckRunner(fixture.Provider, fixture.StateStore).Refresh();
        var record = fixture.StateStore.Load().Records.Single();
        var stateBytes = File.ReadAllBytes(fixture.StatePath);
        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        var skill = Assert.Single(preview.Skills);
        Assert.Contains(skill.Files, file => file.Path == "scripts/run.ps1" && file.AfterText.Contains("new script"));
        Assert.Contains(skill.Files, file => file.Path == "SKILL.md" && file.Diff.Contains("+ New instruction."));
        Assert.Equal(stateBytes, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(record.InstalledPayloadHash, PayloadHasher.HashFolder(record.CanonicalPath));
        fixture.Provider.Update(record, preview: preview).ValueOrThrow();
        Assert.Equal(skill.TargetHash, PayloadHasher.HashFolder(record.CanonicalPath));
    }

    [Fact]
    public void Reviewed_GitHub_update_refuses_local_changes_before_any_mutation()
    {
        using var fixture = new GitHubProviderFixture();
        var inspection = fixture.Provider.Inspect(fixture.Reference).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        File.AppendAllText(Path.Combine(fixture.FixtureRoot, "files", "skills", "alpha", "SKILL.md"), "\nChanged upstream.\n");
        fixture.SetCommit(GitHubProviderFixture.LaterCommitSha);
        new ProviderCheckRunner(fixture.Provider, fixture.StateStore).Refresh();
        var record = fixture.StateStore.Load().Records.Single();
        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        var file = Path.Combine(record.CanonicalPath, "SKILL.md");
        File.AppendAllText(file, "Local work");
        var expected = File.ReadAllBytes(file);
        Assert.False(fixture.Provider.Update(record, preview: preview).Succeeded);
        Assert.Equal(expected, File.ReadAllBytes(file));
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Skills_preview_is_read_only_and_update_rejects_drift_after_review(bool drift)
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        fixture.WriteSkill("alpha", "Alpha from skills provider.", "Reviewed change");
        var state = fixture.StateStore.Load();
        var record = state.Records.Single();
        record.LatestCheck = Snapshot(fixture.Provider.Check(record).ValueOrThrow());
        fixture.StateStore.Save(state);
        var before = File.ReadAllBytes(fixture.StatePath);
        var providerLock = File.ReadAllBytes(fixture.ProviderLockPath);
        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(providerLock, File.ReadAllBytes(fixture.ProviderLockPath));
        Assert.Contains("Reviewed change", Assert.Single(Assert.Single(preview.Skills).Files).AfterText);
        if (drift) fixture.WriteSkill("alpha", "Alpha from skills provider.", "Unreviewed change");
        var result = fixture.Provider.Update(record, preview: preview);
        Assert.Equal(!drift, result.Succeeded);
        Assert.Equal(drift ? record.InstalledPayloadHash : preview.Skills[0].TargetHash, PayloadHasher.HashFolder(record.CanonicalPath));
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apm_preview_includes_whole_package_and_rejects_unreviewed_payload(bool drift)
    {
        List<string>? journalIds = null;
        using var fixture = new ApmProviderFixture(state =>
        {
            if (state.PendingOperation is { OperationType: MutationType.Update } pending)
                journalIds = pending.AffectedInstallationIds.ToList();
        });
        var inspection = fixture.Provider.Inspect(ApmProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        fixture.WriteSkill("alpha", "Alpha from APM.", "Reviewed package change");
        var state = fixture.StateStore.Load();
        var record = state.Records.Single(record => Path.GetFileName(record.CanonicalPath) == "alpha");
        record.LatestCheck = Snapshot(fixture.Provider.Check(record).ValueOrThrow());
        fixture.StateStore.Save(state);
        var before = File.ReadAllBytes(fixture.StatePath);
        var manifest = File.ReadAllBytes(fixture.ManifestPath);
        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        Assert.Equal(2, preview.Skills.Count);
        Assert.True(preview.CanApply);
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(manifest, File.ReadAllBytes(fixture.ManifestPath));
        if (drift) fixture.WriteSkill("alpha", "Alpha from APM.", "Unreviewed package change");
        Assert.Equal(!drift, fixture.Provider.Update(record, preview: preview).Succeeded);
        Assert.Equal(preview.Skills.Select(skill => skill.InstallationId).Order(), journalIds!.Order());
        foreach (var skill in preview.Skills)
            Assert.Equal(drift ? skill.StartingHash : skill.TargetHash, PayloadHasher.HashFolder(skill.LocalPath));
    }

    [Fact]
    public void Apm_update_adds_Skills_the_library_now_ships()
    {
        using var fixture = new ApmProviderFixture();
        Directory.Delete(Path.Combine(fixture.SourceRoot, "skills", "beta"), true);
        var inspection = fixture.Provider.Inspect(ApmProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        fixture.WriteSkill("beta", "New package member.");
        var record = CheckedApmRecord(fixture);

        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        Assert.True(preview.CanApply);
        Assert.Contains(preview.Skills, skill => skill.Name == "beta" && skill.Files.All(file => file.Change == "Added"));
        fixture.Provider.Update(record, preview: preview).ValueOrThrow();

        var state = fixture.StateStore.Load();
        Assert.Equal(["alpha", "beta"], state.Records.Select(item => Path.GetFileName(item.CanonicalPath)).Order());
        Assert.All(state.Records, item => Assert.Equal(UpdateStatus.Current, item.LatestCheck!.Status));
        Assert.True(Junction.IsJunctionTo(fixture.Claude("beta"), fixture.Canonical("beta")));
        Assert.Null(state.PendingOperation);
    }

    [Fact]
    public void Apm_update_removes_Skills_the_library_no_longer_ships()
    {
        using var fixture = new ApmProviderFixture();
        var inspection = fixture.Provider.Inspect(ApmProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        Directory.Delete(Path.Combine(fixture.SourceRoot, "skills", "beta"), true);
        fixture.WriteSkill("alpha", "Alpha v2.", "changed");
        var record = CheckedApmRecord(fixture, "alpha");

        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        Assert.True(preview.CanApply);
        Assert.Equal("Removed", preview.Skills.Single(skill => skill.Name == "beta").TargetRevision);
        fixture.Provider.Update(record, preview: preview).ValueOrThrow();

        var kept = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal("alpha", Path.GetFileName(kept.CanonicalPath));
        Assert.Contains("changed", File.ReadAllText(Path.Combine(fixture.Canonical("alpha"), "SKILL.md")));
        Assert.False(Directory.Exists(fixture.Canonical("beta")));
        Assert.False(Directory.Exists(fixture.Claude("beta")));
    }

    [Fact]
    public void Apm_update_that_adds_a_Skill_over_an_existing_folder_stays_blocked()
    {
        using var fixture = new ApmProviderFixture();
        Directory.Delete(Path.Combine(fixture.SourceRoot, "skills", "beta"), true);
        var inspection = fixture.Provider.Inspect(ApmProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        fixture.WriteSkill("beta", "New package member.");
        Directory.CreateDirectory(fixture.Canonical("beta"));
        File.WriteAllText(Path.Combine(fixture.Canonical("beta"), "SKILL.md"), "---\nname: beta\ndescription: Someone else's beta.\n---\n");
        var record = CheckedApmRecord(fixture);
        var before = File.ReadAllBytes(fixture.StatePath);

        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        Assert.False(preview.CanApply);
        Assert.Contains("beta", preview.Blocker);
        Assert.Contains("Move or rename", preview.Blocker);
        Assert.False(fixture.Provider.Update(record, preview: preview).Succeeded);
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
        Assert.Contains("Someone else's beta", File.ReadAllText(Path.Combine(fixture.Canonical("beta"), "SKILL.md")));
    }

    [Fact]
    public void Failed_APM_membership_update_restores_the_previous_package()
    {
        using var fixture = new ApmProviderFixture();
        Directory.Delete(Path.Combine(fixture.SourceRoot, "skills", "beta"), true);
        var inspection = fixture.Provider.Inspect(ApmProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        fixture.WriteSkill("beta", "New package member.");
        var record = CheckedApmRecord(fixture);
        var preview = fixture.Provider.PreviewUpdate(record).ValueOrThrow();
        var manifest = File.ReadAllBytes(fixture.ManifestPath);
        var alpha = PayloadHasher.HashFolder(fixture.Canonical("alpha"));

        fixture.Set("FAKE_APM_FAIL_OPERATION", "install");
        var result = fixture.Provider.Update(record, preview: preview);

        Assert.False(result.Succeeded);
        Assert.Contains("restored", result.Diagnostics);
        var state = fixture.StateStore.Load();
        Assert.Null(state.PendingOperation);
        Assert.Equal("alpha", Path.GetFileName(Assert.Single(state.Records).CanonicalPath));
        Assert.Equal(manifest, File.ReadAllBytes(fixture.ManifestPath));
        Assert.Equal(alpha, PayloadHasher.HashFolder(fixture.Canonical("alpha")));
        Assert.True(Junction.IsJunctionTo(fixture.Claude("alpha"), fixture.Canonical("alpha")));
        Assert.False(Directory.Exists(fixture.Canonical("beta")));
    }

    private static ManagementRecord CheckedApmRecord(ApmProviderFixture fixture, string? folder = null)
    {
        var state = fixture.StateStore.Load();
        foreach (var item in state.Records) item.LatestCheck = Snapshot(fixture.Provider.Check(item).ValueOrThrow());
        fixture.StateStore.Save(state);
        return state.Records.First(item => folder is null || Path.GetFileName(item.CanonicalPath) == folder);
    }

    [Fact]
    public void File_preview_reports_add_remove_and_binary_changes_without_executing_content()
    {
        var old = new[] { new PreviewFile("removed.md", 3, "old", "old"), new PreviewFile("image.png", 4, "binary-old", null) };
        var next = new[] { new PreviewFile("new.ps1", 7, "new", "exit 99"), new PreviewFile("image.png", 5, "binary-new", null) };
        var changes = PreviewFiles.Compare(old, next);
        Assert.Contains(changes, file => file.Path == "removed.md" && file.Change == "Removed");
        Assert.Contains(changes, file => file.Path == "new.ps1" && file.Change == "Added" && file.Diff.Contains("+ exit 99"));
        Assert.Contains(changes, file => file.Path == "image.png" && file.Diff.Contains("binary-new"));
    }

    [Fact]
    public void History_preserves_results_and_marks_interruption_without_retries()
    {
        var root = Path.Combine(Path.GetTempPath(), "skilly-history-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "history.json");
        try
        {
            var store = new OperationHistoryStore(path);
            store.Save([new OperationEntry("run", DateTimeOffset.Now, "Update all", "alpha", "C:/skills/alpha", "Running", "token=private-value"),
                new OperationEntry("run", DateTimeOffset.Now, "Update all", "beta", "C:/skills/beta", "Updated", "Verified")]);
            Assert.Null(store.Notice);
            Assert.DoesNotContain("private-value", File.ReadAllText(path));
            var loaded = store.Load();
            Assert.Equal("Interrupted", loaded[0].Status);
            Assert.Equal("Updated", loaded[1].Status);
            store.Save(Enumerable.Range(0, 1000).Select(index => new OperationEntry("large", DateTimeOffset.Now, "Update all",
                "skill" + index, "C:/skills/alpha", "Updated", new string('\u00e4', 4000))));
            Assert.True(new FileInfo(path).Length <= 4 * 1024 * 1024);
            Assert.NotEmpty(store.Load());
            File.WriteAllText(path, "broken-json");
            Assert.Empty(store.Load());
            Assert.NotNull(store.Notice);
        }
        finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(root)) Directory.Delete(root); }
    }

    private static CheckSnapshot Snapshot(CheckResult check) => new()
    {
        Status = check.Status, InstalledRevision = check.InstalledRevision, AvailableRevision = check.AvailableRevision,
        AvailablePayloadHash = check.AvailablePayloadHash, AvailableContentIdentity = check.AvailableContentIdentity, CheckedAt = check.CheckedAt,
    };
}
