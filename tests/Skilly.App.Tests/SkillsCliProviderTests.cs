using System.IO;
using System.Text.Json;
using Skilly.Infrastructure;
using Skilly.Providers;
using Skilly.Providers.Apm;
using Skilly.Providers.GitHub;
using Skilly.Providers.SkillsCli;
using Skilly.Skills;
using Skilly.State;
using Skilly.ViewModels;

namespace Skilly.App.Tests;

public sealed class SkillsCliProviderFixture : IDisposable
{
    private readonly Dictionary<string, string?> _environment;

    public SkillsCliProviderFixture(Action<SkillyState>? beforeStateSave = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "skilly-skills-cli-" + Guid.NewGuid().ToString("N"));
        Home = Path.Combine(Root, "home");
        SourceRoot = Path.Combine(Root, "source");
        StatePath = Path.Combine(Root, "local-app-data", "Skilly", "state.json");
        ProviderLockPath = Path.Combine(Root, "provider-state", "skills", ".skill-lock.json");
        InvocationsPath = Path.Combine(Root, "invocations.jsonl");
        Directory.CreateDirectory(Home);
        WriteSkill("alpha", "Alpha from skills provider.");
        WriteSkill("beta", "Beta from skills provider.");

        var fake = Path.Combine(
            PackagedAppFixture.FindRepoRoot(),
            "tests",
            "FakeSkills",
            "bin",
            BuildConfiguration,
            "net10.0-windows",
            "FakeSkills.exe");
        Assert.True(File.Exists(fake), $"FakeSkills was not built at '{fake}'.");
        _environment = new Dictionary<string, string?>
        {
            ["USERPROFILE"] = Home,
            ["HOME"] = Home,
            ["XDG_STATE_HOME"] = Path.Combine(Root, "provider-state"),
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(Home, ".claude"),
            ["FAKE_SKILLS_SOURCE_ROOT"] = SourceRoot,
            ["FAKE_SKILLS_INVOCATIONS"] = InvocationsPath,
        };
        Log = new RollingLog(Path.Combine(Root, "logs"));
        StateStore = new StateStore(Log, StatePath, beforeStateSave);
        var runner = new ProcessRunner(Log, _environment);
        Client = new SkillsCliClient(runner, fake, fake, fake, fake);
        Provider = new SkillsCliProvider(Client, StateStore, Log, Home, ProviderLockPath);
    }

    public const string Source = "https://example.test/acme/library.git";

    public string Root { get; }
    public string Home { get; }
    public string SourceRoot { get; }
    public string StatePath { get; }
    public string ProviderLockPath { get; }
    public string InvocationsPath { get; }
    public RollingLog Log { get; }
    public StateStore StateStore { get; }
    public SkillsCliClient Client { get; }
    public SkillsCliProvider Provider { get; }

    public string Canonical(string name) => Path.Combine(Home, ".agents", "skills", name);
    public string Claude(string name) => Path.Combine(Home, ".claude", "skills", name);

    private static string BuildConfiguration => new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;

    public void WriteSkill(string name, string description, string extra = "")
    {
        var path = Path.Combine(SourceRoot, "skills", name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n{extra}");
    }

    public void Set(string name, string? value) => _environment[name] = value;

    public IReadOnlyList<string[]> Invocations()
        => File.ReadAllLines(InvocationsPath)
            .Select(line => JsonSerializer.Deserialize<string[]>(line)!)
            .ToList();

    public void Dispose() => PackagedAppFixture.TryDeleteDirectory(Root);
}

public sealed class SkillsCliProviderTests
{
    [Fact]
    public void Uninstall_accepts_verified_removal_after_cli_shutdown_crash_even_when_source_is_retired()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        var state = fixture.StateStore.Load();
        var records = state.Records;
        var record = records.Single(record => record.Provenance.ProviderSkillName == "alpha");
        var sibling = records.Single(record => record.Provenance.ProviderSkillName == "beta");
        var siblingEvidence = new SkillsCliLock(fixture.ProviderLockPath).Read()["beta"].Evidence;
        Directory.Delete(Path.Combine(fixture.SourceRoot, "skills", "alpha"), recursive: true);
        record.LatestCheck = new CheckSnapshot { Status = UpdateStatus.SourceUnavailable,
            InstalledRevision = record.InstalledRevision, CheckedAt = DateTimeOffset.Now, Warning = "No longer listed by the source." };
        fixture.StateStore.Save(state);
        var row = new InventoryRow(new InventoryScanner().Scan(fixture.Home, state).Entries.Single(entry => entry.LocalPath == record.CanonicalPath));
        Assert.True(row.CanUninstall);
        Assert.Contains("Update Library", row.ActionState);
        fixture.Set("FAKE_SKILLS_REMOVE_FAILURE", "after-complete");

        var result = fixture.Provider.Uninstall(record);

        Assert.True(result.Succeeded, result.Diagnostics);
        Assert.False(Directory.Exists(record.CanonicalPath));
        Assert.False(Directory.Exists(record.IntendedClaudeJunctionPath));
        Assert.Equal(sibling.InstallationId, Assert.Single(fixture.StateStore.Load().Records).InstallationId);
        Assert.Null(fixture.StateStore.Load().PendingOperation);
        var evidence = Assert.Single(new SkillsCliLock(fixture.ProviderLockPath).Read());
        Assert.Equal("beta", evidence.Key);
        Assert.Equal(siblingEvidence, evidence.Value.Evidence);
        Assert.Equal(sibling.InstalledPayloadHash, PayloadHasher.HashFolder(sibling.CanonicalPath));
        Assert.True(Junction.IsJunctionTo(sibling.IntendedClaudeJunctionPath!, sibling.CanonicalPath));
        Assert.DoesNotContain(new InventoryScanner().Scan(fixture.Home, fixture.StateStore.Load()).Entries,
            entry => string.Equals(entry.LocalPath, record.CanonicalPath, StringComparison.OrdinalIgnoreCase));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(fixture.StatePath)!, "recovery")));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after-exposure")]
    [InlineData("after-content")]
    public void Incomplete_uninstall_failure_restores_payload_exposure_lock_and_authority(string failure)
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        var records = fixture.StateStore.Load().Records;
        var record = records.Single(record => record.Provenance.ProviderSkillName == "alpha");
        var lockBefore = File.ReadAllBytes(fixture.ProviderLockPath);
        fixture.Set("FAKE_SKILLS_FAIL_OPERATION", failure == "before" ? "remove" : null);
        fixture.Set("FAKE_SKILLS_REMOVE_FAILURE", failure == "before" ? null : failure);

        var result = fixture.Provider.Uninstall(record);

        Assert.False(result.Succeeded);
        Assert.Equal(lockBefore, File.ReadAllBytes(fixture.ProviderLockPath));
        Assert.Equal(records.Select(record => record.InstallationId).Order(), fixture.StateStore.Load().Records.Select(record => record.InstallationId).Order());
        Assert.Null(fixture.StateStore.Load().PendingOperation);
        Assert.All(records, record =>
        {
            Assert.Equal(record.InstalledPayloadHash, PayloadHasher.HashFolder(record.CanonicalPath));
            Assert.True(Junction.IsJunctionTo(record.IntendedClaudeJunctionPath!, record.CanonicalPath));
        });
    }

    [Fact]
    public void Managed_reinstall_accepts_verified_removal_after_cli_shutdown_crash()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(fixture.StateStore.Load().Records);
        fixture.WriteSkill("alpha", "Fresh replacement.");
        var plan = fixture.Provider.PlanManagedReinstall(record).ValueOrThrow();
        fixture.Set("FAKE_SKILLS_REMOVE_FAILURE", "after-complete");

        fixture.Provider.ManagedReinstall(plan).ValueOrThrow();

        var replacement = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal(plan.PayloadHash, PayloadHasher.HashFolder(replacement.CanonicalPath));
        Assert.Equal(OperationOutcome.Reinstalled, replacement.LastOperationOutcome);
        Assert.True(Junction.IsJunctionTo(replacement.IntendedClaudeJunctionPath!, replacement.CanonicalPath));
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Fact]
    public void Removed_skill_replacement_is_concise_and_preserves_local_installation_and_authority()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills.Single(skill => skill.Name == "alpha")]).ValueOrThrow();
        var record = fixture.StateStore.Load().Records.Single();
        var stateBefore = File.ReadAllBytes(fixture.StatePath);
        var lockBefore = File.ReadAllBytes(fixture.ProviderLockPath);
        var hashBefore = PayloadHasher.HashFolder(record.CanonicalPath);
        Directory.Delete(Path.Combine(fixture.SourceRoot, "skills", "alpha"), recursive: true);

        var result = fixture.Provider.PlanManagedReinstall(record);

        Assert.False(result.Succeeded);
        Assert.Contains("no longer offers", result.Diagnostics);
        Assert.Contains("alpha", result.Diagnostics);
        Assert.Contains("Uninstall", result.Diagnostics);
        Assert.Contains("Hide Skill", result.Diagnostics);
        Assert.Contains("Update Library", result.Diagnostics);
        Assert.DoesNotContain("Cloning", result.Diagnostics);
        Assert.DoesNotContain('\u001b', result.Diagnostics);
        Assert.DoesNotContain('\n', result.Diagnostics);
        Assert.Equal(stateBefore, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(lockBefore, File.ReadAllBytes(fixture.ProviderLockPath));
        Assert.Equal(hashBefore, PayloadHasher.HashFolder(record.CanonicalPath));
        Assert.True(Junction.IsJunctionTo(record.IntendedClaudeJunctionPath!, record.CanonicalPath));
    }

    [Fact]
    public void Replace_install_fetches_fresh_source_content_after_a_failed_check()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var state = fixture.StateStore.Load();
        var record = Assert.Single(state.Records);
        var startingHash = record.InstalledPayloadHash;
        record.LatestCheck = new CheckSnapshot { Status = UpdateStatus.CheckFailed, InstalledRevision = record.InstalledRevision,
            CheckedAt = DateTimeOffset.Now, Failure = "Invalid response from provider", IsStale = true };
        fixture.StateStore.Save(state);
        fixture.WriteSkill("alpha", "Clean replacement.");
        Assert.True(new InventoryRow(Assert.Single(new InventoryScanner().Scan(fixture.Home, state).Entries)).CanManagedReinstall);
        var plan = fixture.Provider.PlanManagedReinstall(record).ValueOrThrow();
        Assert.Equal(startingHash, PayloadHasher.HashFolder(record.CanonicalPath));
        fixture.Provider.ManagedReinstall(plan).ValueOrThrow();
        var replaced = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal(OperationOutcome.Reinstalled, replaced.LastOperationOutcome);
        Assert.Equal(UpdateStatus.Current, replaced.LatestCheck!.Status);
        Assert.Contains("Clean replacement", File.ReadAllText(Path.Combine(record.CanonicalPath, "SKILL.md")));
        Assert.True(Junction.IsJunctionTo(record.IntendedClaudeJunctionPath!, record.CanonicalPath));
    }

    [Fact]
    public void Removed_upstream_skill_is_explained_without_blocking_other_library_members_or_deleting_files()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        var records = fixture.StateStore.Load().Records;
        Directory.Delete(Path.Combine(fixture.SourceRoot, "skills", "alpha"), recursive: true);
        fixture.WriteSkill("beta", "Updated beta.");
        var results = fixture.Provider.CheckLibrary(records);
        var missing = results[records.Single(record => record.Provenance.ProviderSkillName == "alpha").InstallationId].ValueOrThrow();
        Assert.Equal(UpdateStatus.SourceUnavailable, missing.Status);
        Assert.Contains("no longer listed", missing.Warning);
        Assert.Contains("Uninstall", missing.Warning);
        var beta = results[records.Single(record => record.Provenance.ProviderSkillName == "beta").InstallationId].ValueOrThrow();
        Assert.Equal(UpdateStatus.UpdateAvailable, beta.Status);
        Assert.True(Directory.Exists(fixture.Canonical("alpha")));
        Assert.Equal(2, fixture.StateStore.Load().Records.Count);
    }

    [Fact]
    public void Update_succeeds_when_the_cli_switches_its_folder_hash_form_between_check_preview_and_update()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var state = fixture.StateStore.Load();
        var alpha = Assert.Single(state.Records);
        fixture.WriteSkill("alpha", "Updated upstream.");

        // Check sees the GitHub tree SHA form; preview and update fall back to the local hash form, as when rate limited.
        fixture.Set("FAKE_SKILLS_FOLDER_HASH", "tree");
        alpha.LatestCheck = Snapshot(fixture.Provider.Check(alpha).ValueOrThrow());
        fixture.StateStore.Save(state);
        Assert.Equal(40, alpha.LatestCheck.AvailableRevision!.Length);
        fixture.Set("FAKE_SKILLS_FOLDER_HASH", null);
        var preview = fixture.Provider.PreviewUpdate(alpha).ValueOrThrow();
        Assert.True(preview.CanApply);

        var result = fixture.Provider.Update(alpha, default, preview);

        Assert.True(result.Succeeded, result.Diagnostics);
        var updated = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal(UpdateStatus.Current, updated.LatestCheck!.Status);
        Assert.Equal(alpha.LatestCheck.AvailablePayloadHash, PayloadHasher.HashFolder(updated.CanonicalPath));
        Assert.Equal(new SkillsCliLock(fixture.ProviderLockPath).Read()["alpha"].SkillFolderHash, updated.InstalledRevision);
        Assert.Contains("Updated upstream", File.ReadAllText(Path.Combine(updated.CanonicalPath, "SKILL.md")));
    }

    [Fact]
    public void Skills_recorded_under_the_previous_pin_still_check_and_update_and_move_to_the_current_pin()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var state = fixture.StateStore.Load();
        var alpha = Assert.Single(state.Records);
        var entry = new SkillsCliLock(fixture.ProviderLockPath).Read()["alpha"];
        alpha.Provenance.ProviderVersion = "1.5.23";
        alpha.ProviderEvidence = entry.EvidenceFor("1.5.23");
        fixture.StateStore.Save(state);
        fixture.WriteSkill("alpha", "Updated upstream.");

        alpha.LatestCheck = Snapshot(fixture.Provider.Check(alpha).ValueOrThrow());
        fixture.StateStore.Save(state);
        Assert.Equal(UpdateStatus.UpdateAvailable, alpha.LatestCheck.Status);
        var result = fixture.Provider.Update(alpha, default, fixture.Provider.PreviewUpdate(alpha).ValueOrThrow());

        Assert.True(result.Succeeded, result.Diagnostics);
        var updated = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal(SkillsCliClient.Version, updated.Provenance.ProviderVersion);
        Assert.StartsWith($"skills@{SkillsCliClient.Version}:alpha:", updated.ProviderEvidence);
    }

    [Fact]
    public void Evidence_claiming_an_unknown_provider_version_still_blocks_Check()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var state = fixture.StateStore.Load();
        var alpha = Assert.Single(state.Records);
        var entry = new SkillsCliLock(fixture.ProviderLockPath).Read()["alpha"];
        alpha.Provenance.ProviderVersion = "0.9.0";
        alpha.ProviderEvidence = entry.EvidenceFor("0.9.0");
        fixture.StateStore.Save(state);

        var check = fixture.Provider.Check(alpha);

        Assert.False(check.Succeeded);
        Assert.Contains("no longer matches recorded Provenance", check.Diagnostics);
    }

    [Fact]
    public void Global_inventory_ignores_lock_entries_the_cli_lists_as_missing()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        var beta = fixture.StateStore.Load().Records.Single(record => record.Provenance.ProviderSkillName == "beta");
        Directory.Delete(beta.IntendedClaudeJunctionPath!);
        Directory.Delete(beta.CanonicalPath, recursive: true);
        var alpha = fixture.StateStore.Load().Records.Single(record => record.Provenance.ProviderSkillName == "alpha");

        var check = fixture.Provider.Check(alpha);

        Assert.True(check.Succeeded, check.Diagnostics);
    }

    [Fact]
    public void Update_uses_the_recorded_source_when_the_cli_update_silently_skips_a_skill()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        var state = fixture.StateStore.Load();
        var alpha = state.Records.Single(record => record.Provenance.ProviderSkillName == "alpha");
        var betaHash = PayloadHasher.HashFolder(fixture.Canonical("beta"));
        var betaEvidence = new SkillsCliLock(fixture.ProviderLockPath).Read()["beta"].Evidence;
        fixture.WriteSkill("alpha", "Updated upstream.");
        alpha.LatestCheck = Snapshot(fixture.Provider.Check(alpha).ValueOrThrow());
        fixture.StateStore.Save(state);
        fixture.Set("FAKE_SKILLS_SKIP_UPDATE", "1");

        var result = fixture.Provider.Update(alpha);

        Assert.True(result.Succeeded, result.Diagnostics);
        Assert.Equal(alpha.LatestCheck.AvailablePayloadHash, PayloadHasher.HashFolder(alpha.CanonicalPath));
        Assert.Equal(betaHash, PayloadHasher.HashFolder(fixture.Canonical("beta")));
        Assert.Equal(betaEvidence, new SkillsCliLock(fixture.ProviderLockPath).Read()["beta"].Evidence);
        Assert.DoesNotContain(fixture.Invocations(), args => args[2] == "update");
    }

    [Fact]
    public void All_five_operations_use_the_exact_pin_and_reconcile_content_lock_state_and_exposure()
    {
        using var fixture = new SkillsCliProviderFixture();
        Assert.True(fixture.Provider.GetReadiness().IsReady);

        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        Assert.Equal(["alpha", "beta"], inspection.Skills.Select(static skill => skill.Name));
        Assert.False(File.Exists(fixture.StatePath));
        Assert.False(File.Exists(fixture.ProviderLockPath));

        var installed = fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        Assert.Equal(1, installed.SucceededCount);
        Assert.True(Junction.IsJunctionTo(fixture.Claude("alpha"), fixture.Canonical("alpha")));
        var record = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal("skills", record.Provenance.SourceProvider);
        Assert.Equal("1.11.0", record.Provenance.ProviderVersion);
        Assert.Equal("alpha", record.Provenance.ProviderSkillName);
        Assert.Contains("skills@1.11.0", record.ProviderEvidence);

        var installedHash = PayloadHasher.HashFolder(record.CanonicalPath);
        var stateBeforeCheck = File.ReadAllBytes(fixture.StatePath);
        var lockBeforeCheck = File.ReadAllBytes(fixture.ProviderLockPath);
        var current = fixture.Provider.Check(record).ValueOrThrow();
        Assert.Equal(UpdateStatus.Current, current.Status);
        Assert.Equal(installedHash, PayloadHasher.HashFolder(record.CanonicalPath));
        Assert.Equal(stateBeforeCheck, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(lockBeforeCheck, File.ReadAllBytes(fixture.ProviderLockPath));

        fixture.WriteSkill("alpha", "Alpha from skills provider.", "\nChanged upstream.\n");
        var available = fixture.Provider.Check(record).ValueOrThrow();
        Assert.Equal(UpdateStatus.UpdateAvailable, available.Status);
        Assert.Equal(installedHash, PayloadHasher.HashFolder(record.CanonicalPath));
        Assert.Equal(stateBeforeCheck, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(lockBeforeCheck, File.ReadAllBytes(fixture.ProviderLockPath));
        record = Assert.Single(fixture.StateStore.Load().Records);
        record.LatestCheck = Snapshot(available);
        var state = fixture.StateStore.Load();
        state.Records.Single().LatestCheck = Snapshot(available);
        fixture.StateStore.Save(state);

        var updated = fixture.Provider.Update(state.Records.Single()).ValueOrThrow();
        Assert.Equal(available.AvailableRevision, updated.InstalledRevision);
        Assert.Contains("Changed upstream", File.ReadAllText(Path.Combine(fixture.Canonical("alpha"), "SKILL.md")));
        Assert.True(Junction.IsJunctionTo(fixture.Claude("alpha"), fixture.Canonical("alpha")));
        var persisted = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal(OperationOutcome.Updated, persisted.LastOperationOutcome);
        Assert.Equal(UpdateStatus.Current, persisted.LatestCheck!.Status);

        fixture.Provider.Uninstall(persisted).ValueOrThrow();
        Assert.False(Directory.Exists(fixture.Canonical("alpha")));
        Assert.False(Directory.Exists(fixture.Claude("alpha")));
        Assert.Empty(fixture.StateStore.Load().Records);
        Assert.Empty(new SkillsCliLock(fixture.ProviderLockPath).Read());

        var invocations = fixture.Invocations();
        Assert.All(invocations.Where(static args => args.Length > 1), static args =>
        {
            Assert.Equal("--yes", args[0]);
            Assert.Equal("skills@1.11.0", args[1]);
            Assert.DoesNotContain("skills@latest", args);
        });
        var exactAdd = new[]
        {
            "--yes", "skills@1.11.0", "add", SkillsCliProviderFixture.Source, "--global", "--yes", "--skill", "alpha",
            "--agent", "opencode", "--agent", "codex", "--agent", "claude-code", "--agent", "github-copilot",
        };
        Assert.Contains(invocations, args => args.SequenceEqual(exactAdd));
        Assert.DoesNotContain(invocations, static args => args.Length > 2 && args[2] == "check");
        Assert.DoesNotContain(invocations, static args => args.Length > 2 && args[2] == "update");
        Assert.Contains(invocations, static args => args.Length > 2 && args[2] == "remove");
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("lock")]
    [InlineData("zero")]
    public void Install_false_success_is_rejected_and_restored(string mode)
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Set("FAKE_SKILLS_COPY_FALLBACK", mode == "copy" ? "1" : null);
        fixture.Set("FAKE_SKILLS_LOCK_FAILURE", mode == "lock" ? "1" : null);
        fixture.Set("FAKE_SKILLS_FALSE_SUCCESS_OPERATION", mode == "zero" ? "add" : null);

        var result = fixture.Provider.Install(inspection, [inspection.Skills[0]]);

        Assert.False(result.Succeeded);
        Assert.False(Directory.Exists(fixture.Canonical("alpha")));
        Assert.False(Directory.Exists(fixture.Claude("alpha")));
        Assert.Empty(fixture.StateStore.Load().Records);
        Assert.Null(fixture.StateStore.Load().PendingOperation);
        Assert.False(File.Exists(fixture.ProviderLockPath));
    }

    [Fact]
    public void Update_and_uninstall_zero_exit_no_ops_are_not_success()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        fixture.WriteSkill("alpha", "Alpha changed.", "\nnew\n");
        var state = fixture.StateStore.Load();
        state.Records.Single().LatestCheck = Snapshot(fixture.Provider.Check(state.Records.Single()).ValueOrThrow());
        fixture.StateStore.Save(state);
        var before = PayloadHasher.HashFolder(state.Records.Single().CanonicalPath);
        fixture.Set("FAKE_SKILLS_FALSE_SUCCESS_OPERATION", "add");

        var update = fixture.Provider.Update(state.Records.Single());

        Assert.False(update.Succeeded);
        Assert.Equal(before, PayloadHasher.HashFolder(fixture.Canonical("alpha")));
        Assert.True(Junction.IsJunctionTo(fixture.Claude("alpha"), fixture.Canonical("alpha")));
        Assert.Single(fixture.StateStore.Load().Records);
        fixture.Set("FAKE_SKILLS_FALSE_SUCCESS_OPERATION", "remove");

        var uninstall = fixture.Provider.Uninstall(fixture.StateStore.Load().Records.Single());

        Assert.False(uninstall.Succeeded);
        Assert.Equal(before, PayloadHasher.HashFolder(fixture.Canonical("alpha")));
        Assert.True(Junction.IsJunctionTo(fixture.Claude("alpha"), fixture.Canonical("alpha")));
        Assert.Single(fixture.StateStore.Load().Records);
    }

    [Fact]
    public void Managed_Reinstall_dispatches_to_skills_provider_replaces_without_merge_and_reconciles_every_postcondition()
    {
        using var fixture = new SkillsCliProviderFixture();
        using var github = new GitHubProviderFixture();
        using var apm = new ApmProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(fixture.StateStore.Load().Records);
        File.WriteAllText(Path.Combine(record.CanonicalPath, "local-only.txt"), "must not merge");
        fixture.WriteSkill("alpha", "Alpha replacement.", "\nprovider replacement\n");
        var dispatcher = new ManagedReinstallDispatcher(github.Provider, fixture.Provider, apm.Provider);
        Assert.True(new InventoryRow(Assert.Single(new InventoryScanner().Scan(fixture.Home, fixture.StateStore.Load()).Entries)).CanManagedReinstall);

        var plan = Assert.IsType<SkillsCliManagedReinstallPlan>(dispatcher.Plan(record).ValueOrThrow());

        Assert.Equal(record.CanonicalPath, plan.ExactPath);
        Assert.Equal(PayloadHasher.HashFolder(record.CanonicalPath), plan.StartingPayloadHash);
        Assert.NotEqual(record.InstalledRevision, plan.Revision);
        dispatcher.Execute(plan).ValueOrThrow();

        Assert.False(File.Exists(Path.Combine(record.CanonicalPath, "local-only.txt")));
        Assert.Contains("provider replacement", File.ReadAllText(Path.Combine(record.CanonicalPath, "SKILL.md")));
        Assert.True(Junction.IsJunctionTo(record.IntendedClaudeJunctionPath!, record.CanonicalPath));
        var persisted = Assert.Single(fixture.StateStore.Load().Records);
        Assert.Equal(OperationOutcome.Reinstalled, persisted.LastOperationOutcome);
        Assert.Equal(plan.PayloadHash, plan.Revision);
        Assert.Equal(plan.PayloadHash, PayloadHasher.HashFolder(persisted.CanonicalPath));
        Assert.Null(fixture.StateStore.Load().PendingOperation);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(fixture.StatePath)!, "recovery")));
        var invocations = fixture.Invocations();
        Assert.Contains(invocations, args => args.Length > 3 && args[2] == "remove" && args[3] == "alpha");
        Assert.True(invocations.Count(args => args.Length > 3 && args[2] == "add" && args.Contains("alpha")) >= 3);
    }

    [Fact]
    public void Skills_Managed_Reinstall_false_success_restores_local_content_provider_lock_exposure_and_authority()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(fixture.StateStore.Load().Records);
        var localFile = Path.Combine(record.CanonicalPath, "local-only.txt");
        File.WriteAllText(localFile, "preserve on failure");
        var startingHash = PayloadHasher.HashFolder(record.CanonicalPath);
        var startingLock = File.ReadAllBytes(fixture.ProviderLockPath);
        var plan = fixture.Provider.PlanManagedReinstall(record).ValueOrThrow();
        fixture.Set("FAKE_SKILLS_FALSE_SUCCESS_OPERATION", "add");

        var result = fixture.Provider.ManagedReinstall(plan);

        Assert.False(result.Succeeded);
        Assert.Equal("preserve on failure", File.ReadAllText(localFile));
        Assert.Equal(startingHash, PayloadHasher.HashFolder(record.CanonicalPath));
        Assert.Equal(startingLock, File.ReadAllBytes(fixture.ProviderLockPath));
        Assert.True(Junction.IsJunctionTo(record.IntendedClaudeJunctionPath!, record.CanonicalPath));
        Assert.Single(fixture.StateStore.Load().Records);
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Fact]
    public void Managed_Reinstall_refuses_local_changes_made_after_the_explicit_plan()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(fixture.StateStore.Load().Records);
        File.AppendAllText(Path.Combine(record.CanonicalPath, "SKILL.md"), "\nfirst confirmed local edit\n");
        var plan = fixture.Provider.PlanManagedReinstall(record).ValueOrThrow();
        var removesBefore = fixture.Invocations().Count(args => args.Length > 2 && args[2] == "remove");
        File.AppendAllText(Path.Combine(record.CanonicalPath, "SKILL.md"), "\nchanged after confirmation\n");

        var result = fixture.Provider.ManagedReinstall(plan);

        Assert.False(result.Succeeded);
        Assert.Contains("changed after", result.Diagnostics, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("changed after confirmation", File.ReadAllText(Path.Combine(record.CanonicalPath, "SKILL.md")));
        Assert.Equal(removesBefore, fixture.Invocations().Count(args => args.Length > 2 && args[2] == "remove"));
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Fact]
    public void Readiness_and_source_failures_are_provider_scoped()
    {
        using var fixture = new SkillsCliProviderFixture();
        fixture.Set("FAKE_SKILLS_NODE_VERSION", "v22.19.0");
        var unsupported = fixture.Provider.GetReadiness();
        Assert.False(unsupported.IsReady);
        Assert.Contains("22.20.0", unsupported.Diagnostic);

        fixture.Set("FAKE_SKILLS_NODE_VERSION", null);
        fixture.Set("FAKE_SKILLS_FAIL_OPERATION", "add");
        var failed = fixture.Provider.Inspect(SkillsCliProviderFixture.Source);
        Assert.False(failed.Succeeded);
        Assert.Contains("exit code 17", failed.Diagnostics);
        Assert.False(File.Exists(fixture.StatePath));
        Assert.False(Directory.Exists(Path.Combine(fixture.Home, ".agents")));
    }

    [Fact]
    public void Readiness_redacts_malformed_provider_version_output()
    {
        using var fixture = new SkillsCliProviderFixture();
        fixture.Set("FAKE_SKILLS_PROVIDER_VERSION", "password: plain-secret-canary");

        var readiness = fixture.Provider.GetReadiness();

        Assert.False(readiness.IsReady);
        Assert.Contains("<redacted>", readiness.Diagnostic);
        Assert.DoesNotContain("plain-secret-canary", readiness.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_lock_write_and_authority_commit_failures_never_report_success()
    {
        var armed = false;
        var rejected = false;
        using var fixture = new SkillsCliProviderFixture(state =>
        {
            if (armed && !rejected && state.PendingOperation is null && state.Records.Count == 1)
            {
                rejected = true;
                throw new IOException("injected authority commit failure");
            }
        });
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        armed = true;

        var result = fixture.Provider.Install(inspection, [inspection.Skills[0]]);

        Assert.False(result.Succeeded);
        Assert.False(Directory.Exists(fixture.Canonical("alpha")));
        Assert.False(Directory.Exists(fixture.Claude("alpha")));
        Assert.Empty(fixture.StateStore.Load().Records);
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Fact]
    public void Lookalike_provider_source_suffix_does_not_match_recorded_Skill_Library()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(fixture.StateStore.Load().Records);
        var before = PayloadHasher.HashFolder(record.CanonicalPath);
        var lockText = File.ReadAllText(fixture.ProviderLockPath)
            .Replace("https://example.test/acme/library.git", "https://evil.test/example.test/acme/library.git", StringComparison.Ordinal);
        File.WriteAllText(fixture.ProviderLockPath, lockText);

        Assert.False(fixture.Provider.Check(record).Succeeded);
        Assert.False(fixture.Provider.PlanManagedReinstall(record).Succeeded);
        Assert.Equal(before, PayloadHasher.HashFolder(record.CanonicalPath));
        Assert.True(Junction.IsJunctionTo(record.IntendedClaudeJunctionPath!, record.CanonicalPath));
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Fact]
    public void Interrupted_provider_install_is_restored_on_restart_without_mutating_retry()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var interrupted = fixture.Provider.Install(inspection, [inspection.Skills[0]], cancellation.Token);

        Assert.False(interrupted.Succeeded);
        Assert.NotNull(fixture.StateStore.Load().PendingOperation);
        var invocationCount = fixture.Invocations().Count;

        var recovered = fixture.Provider.RecoverPendingOperation();

        Assert.Equal(Skilly.Providers.GitHub.RecoveryDisposition.Restored, recovered.Disposition);
        Assert.Null(fixture.StateStore.Load().PendingOperation);
        Assert.False(Directory.Exists(fixture.Canonical("alpha")));
        Assert.Equal(invocationCount, fixture.Invocations().Count);
    }

    [Fact]
    public void Skills_readiness_problem_does_not_hide_inventory_or_other_provider_state()
    {
        using var fixture = new SkillsCliProviderFixture();
        Directory.CreateDirectory(fixture.Canonical("local"));
        File.WriteAllText(Path.Combine(fixture.Canonical("local"), "SKILL.md"), "---\nname: local\ndescription: Local inventory.\n---\n");
        fixture.Set("FAKE_SKILLS_NODE_VERSION", "v22.19.0");
        var viewModel = new Skilly.ViewModels.MainViewModel();
        viewModel.LoadInventory(new InventoryScanner().Scan(fixture.Home));
        viewModel.SetGitHubReadiness(new Skilly.Providers.ProviderReadiness(true, "GitHub", "GitHub ready."));
        viewModel.SetSkillsReadiness(fixture.Provider.GetReadiness());

        Assert.True(viewModel.HasProviderReadinessProblem);
        Assert.Contains("skills@1.11.0 provider unavailable", viewModel.ProviderReadiness);
        Assert.Single(viewModel.Rows);
        Assert.True(viewModel.MutationsAllowed);
    }

    [Fact]
    public void Check_and_mutation_are_blocked_when_provider_lock_no_longer_matches_Provenance()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(fixture.StateStore.Load().Records);
        var installedHash = PayloadHasher.HashFolder(record.CanonicalPath);
        File.WriteAllText(
            fixture.ProviderLockPath,
            File.ReadAllText(fixture.ProviderLockPath).Replace("example.test/acme", "evil.test/other", StringComparison.Ordinal));

        var check = fixture.Provider.Check(record);
        var uninstall = fixture.Provider.Uninstall(record);

        Assert.False(check.Succeeded);
        Assert.False(uninstall.Succeeded);
        Assert.Contains("requested normalized Skill Library", check.Diagnostics);
        Assert.Equal(installedHash, PayloadHasher.HashFolder(record.CanonicalPath));
        Assert.True(Junction.IsJunctionTo(record.IntendedClaudeJunctionPath!, record.CanonicalPath));
        Assert.Single(fixture.StateStore.Load().Records);
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Fact]
    public void Refresh_acquires_a_shared_Skill_Library_once_and_checks_each_installation()
    {
        using var fixture = new SkillsCliProviderFixture();
        using var github = new GitHubProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        var before = fixture.StateStore.Load().Records.ToDictionary(record => record.InstallationId,
            record => PayloadHasher.HashFolder(record.CanonicalPath));
        var lockBefore = File.ReadAllBytes(fixture.ProviderLockPath);
        fixture.WriteSkill("beta", "Changed upstream.");
        var baseline = fixture.Invocations().Count;

        var result = new ProviderCheckRunner(github.Provider, fixture.StateStore, fixture.Provider).Refresh();

        Assert.Equal(new CheckRefreshResult(2, 0), result);
        var records = fixture.StateStore.Load().Records;
        Assert.Equal(UpdateStatus.Current, records.Single(record => record.Provenance.ProviderSkillName == "alpha").LatestCheck!.Status);
        Assert.Equal(UpdateStatus.UpdateAvailable, records.Single(record => record.Provenance.ProviderSkillName == "beta").LatestCheck!.Status);
        Assert.All(records, record => Assert.Equal(before[record.InstallationId], PayloadHasher.HashFolder(record.CanonicalPath)));
        Assert.Equal(lockBefore, File.ReadAllBytes(fixture.ProviderLockPath));
        var calls = fixture.Invocations().Skip(baseline).ToList();
        var acquisition = Assert.Single(calls, args => args.Length > 2 && args[2] == "add");
        Assert.Contains("alpha", acquisition);
        Assert.Contains("beta", acquisition);
        Assert.Equal(2, calls.Count(args => args.Length > 2 && args[2] == "list"));
    }

    [Fact]
    public void A_bad_Skill_in_a_shared_library_does_not_fail_other_checks()
    {
        using var fixture = new SkillsCliProviderFixture();
        using var github = new GitHubProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        fixture.Provider.Install(inspection, inspection.Skills).ValueOrThrow();
        File.WriteAllText(Path.Combine(fixture.SourceRoot, "skills", "alpha", "SKILL.md"), "Invalid upstream metadata.");
        fixture.WriteSkill("beta", "Updated upstream.");

        var result = new ProviderCheckRunner(github.Provider, fixture.StateStore, fixture.Provider).Refresh();

        Assert.Equal(new CheckRefreshResult(2, 1), result);
        var records = fixture.StateStore.Load().Records;
        Assert.Equal(UpdateStatus.CheckFailed, records.Single(record => record.Provenance.ProviderSkillName == "alpha").LatestCheck!.Status);
        Assert.Equal(UpdateStatus.UpdateAvailable, records.Single(record => record.Provenance.ProviderSkillName == "beta").LatestCheck!.Status);
        Assert.All(records, record => Assert.Equal(record.InstalledPayloadHash, PayloadHasher.HashFolder(record.CanonicalPath)));
        Assert.Null(fixture.StateStore.Load().PendingOperation);
    }

    [Fact]
    public void Inspection_parses_clack_output_with_blank_frame_lines_and_wrapped_descriptions()
    {
        using var fixture = new SkillsCliProviderFixture();
        var output = string.Join('\n',
            "◇  Found 2 skills",
            "│",
            "◇  Available Skills",
            "Mattpocock Skills",
            "│",
            "│    ask-matt",
            "│",
            "│      Ask which skill or flow fits your situation.",
            "│      A router over the skills in this repo.",
            "│",
            "│    code-review",
            "│",
            "│      Review the changes since a fixed point.",
            "│",
            "└  Use --skill <name> to install specific skills",
            "");

        var inspection = fixture.Client.ParseInspection("mattpocock/skills", new ProcessResult(0, output, string.Empty));

        Assert.Equal(["ask-matt", "code-review"], inspection.Skills.Select(static skill => skill.Name));
        Assert.Equal(
            "Ask which skill or flow fits your situation. A router over the skills in this repo.",
            inspection.Skills[0].Description);
        Assert.Equal("Review the changes since a fixed point.", inspection.Skills[1].Description);
    }

    [Fact]
    public void Inspection_marks_installed_skills_which_show_checked_and_disabled()
    {
        using var fixture = new SkillsCliProviderFixture();
        var inspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        Assert.All(inspection.Skills, static skill => Assert.False(skill.AlreadyInstalled));
        fixture.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();

        var reinspection = fixture.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();

        Assert.Equal(["alpha", "beta"], reinspection.Skills.Select(static skill => skill.Name));
        Assert.True(reinspection.Skills[0].AlreadyInstalled);
        Assert.False(reinspection.Skills[1].AlreadyInstalled);

        var viewModel = new SkillsCliSourceInspectionViewModel(reinspection);
        var alpha = viewModel.Skills[0];
        Assert.True(alpha.IsChecked);
        Assert.False(alpha.CanToggle);
        Assert.Equal("Installed", alpha.Installability);
        alpha.IsChecked = false;
        Assert.True(alpha.IsChecked);
        viewModel.SelectAll(true);
        Assert.Equal(1, viewModel.SelectedCount);
        Assert.False(alpha.IsSelected);
        Assert.True(viewModel.Skills[1].IsSelected);
        viewModel.ExactSelection = "alpha";
        Assert.False(viewModel.SelectExact());
        Assert.Contains("already installed", viewModel.Status);
    }

    private static CheckSnapshot Snapshot(Skilly.Providers.GitHub.CheckResult check) => new()
    {
        Status = check.Status,
        InstalledRevision = check.InstalledRevision,
        AvailableRevision = check.AvailableRevision,
        AvailableRevisionDate = check.AvailableRevisionDate,
        AvailablePayloadHash = check.AvailablePayloadHash,
        AvailableContentIdentity = check.AvailableContentIdentity,
        CheckedAt = check.CheckedAt,
        Warning = check.Warning,
    };
}
