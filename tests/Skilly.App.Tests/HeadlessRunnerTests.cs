using System.IO;
using Skilly.Headless;
using Skilly.Infrastructure;
using Skilly.Providers;
using Skilly.Providers.GitHub;
using Skilly.Skills;
using Skilly.State;

namespace Skilly.App.Tests;

public sealed class HeadlessRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilly-headless-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => PackagedAppFixture.TryDeleteDirectory(_root);

    [Fact]
    public void Applies_every_available_update_without_review_and_records_history()
    {
        var applied = new List<string>();
        var (runner, history) = Runner(
            [Entry("alpha", Record("alpha", UpdateStatus.UpdateAvailable)), Entry("beta", Record("beta", UpdateStatus.Current)), Entry("gamma")],
            apply: (record, _) => { applied.Add(record.InstallationId); return ProviderResult<UpdateResult>.Success(new UpdateResult(record.InstallationId, "v2"), "ok"); });

        var report = runner.Run();

        Assert.Equal(HeadlessExitCode.Success, report.ExitCode);
        Assert.Equal(["install-alpha"], applied);
        Assert.Equal(1, report.Updated);
        Assert.Equal(0, report.Failed);
        var row = Assert.Single(history.Load());
        Assert.Equal(("alpha", "Updated", HeadlessRunner.Operation), (row.Skill, row.Status, row.Operation));
    }

    [Fact]
    public void Blocked_updates_are_reported_and_never_applied()
    {
        var applied = false;
        var (runner, _) = Runner(
            [Entry("alpha", Record("alpha", UpdateStatus.UpdateAvailable))],
            preview: record => ProviderResult<UpdatePreview>.Success(new UpdatePreview(record.InstallationId, "github", [], "Upstream removed the Skill."), "blocked"),
            apply: (_, _) => { applied = true; return ProviderResult<UpdateResult>.Failure("must not run"); });

        var report = runner.Run();

        Assert.False(applied);
        Assert.Equal(HeadlessExitCode.Success, report.ExitCode);
        Assert.Equal(1, report.Blocked);
        Assert.Contains("Upstream removed", Assert.Single(report.Skills).Detail);
    }

    [Fact]
    public void Failed_update_sets_exit_code_and_later_updates_still_run()
    {
        var (runner, _) = Runner(
            [Entry("alpha", Record("alpha", UpdateStatus.UpdateAvailable)), Entry("beta", Record("beta", UpdateStatus.UpdateAvailable))],
            apply: (record, _) => record.InstallationId == "install-alpha"
                ? ProviderResult<UpdateResult>.Failure("network down")
                : ProviderResult<UpdateResult>.Success(new UpdateResult(record.InstallationId, "v2"), "ok"));

        var report = runner.Run();

        Assert.Equal(HeadlessExitCode.UpdateFailures, report.ExitCode);
        Assert.Equal((1, 1), (report.Updated, report.Failed));
    }

    [Fact]
    public void Recovery_required_changes_nothing()
    {
        var checksRan = false;
        var (runner, _) = Runner(
            [Entry("alpha", Record("alpha", UpdateStatus.UpdateAvailable))],
            recovery: () => "Pending operation found.",
            refresh: () => { checksRan = true; return new CheckRefreshResult(0, 0); });

        var report = runner.Run();

        Assert.Equal(HeadlessExitCode.RecoveryRequired, report.ExitCode);
        Assert.False(checksRan);
        Assert.Contains("Pending operation found.", report.Summary);
    }

    [Fact]
    public void Rescan_reports_unhealthy_installations_as_harness_problems()
    {
        var (runner, _) = Runner(
            [Entry("alpha"), Entry("tldraw", health: InstallationHealth.Collision, detail: "A real folder with the same name exists under more than one global root.")]);

        var report = runner.Run();

        Assert.Equal(HeadlessExitCode.Success, report.ExitCode);
        var problem = Assert.Single(report.HarnessProblems);
        Assert.Equal("tldraw", problem.Skill);
        Assert.StartsWith("Collision", problem.Problem);
    }

    [Fact]
    public void Harness_setup_problems_are_reported_before_installation_problems()
    {
        var (runner, _) = Runner(
            [Entry("alpha", health: InstallationHealth.Collision, detail: "Duplicate.")],
            setup: [new HarnessSetupProblem(Harness.Antigravity, @"C:\home\.gemini\config\skills.json", "skills.json is missing.")]);

        var report = runner.Run();

        Assert.Equal(HeadlessExitCode.Success, report.ExitCode);
        Assert.Equal(2, report.HarnessProblems.Count);
        var setup = report.HarnessProblems[0];
        Assert.Equal(("(Antigravity setup)", "Antigravity", "skills.json is missing."), (setup.Skill, setup.Root, setup.Problem));
        Assert.EndsWith("2 harness problem(s).", report.Summary);
    }

    [Fact]
    public void Report_is_written_as_json()
    {
        var (runner, _) = Runner([Entry("alpha")]);
        var path = Path.Combine(_root, "headless-last-run.json");

        HeadlessRunner.WriteReport(runner.Run(), path);

        Assert.Contains("\"ExitCode\": 0", File.ReadAllText(path));
    }

    private (HeadlessRunner Runner, OperationHistoryStore History) Runner(
        InventoryEntry[] entries,
        Func<ManagementRecord, ProviderResult<UpdatePreview>>? preview = null,
        Func<ManagementRecord, UpdatePreview, ProviderResult<UpdateResult>>? apply = null,
        Func<string?>? recovery = null,
        Func<CheckRefreshResult>? refresh = null,
        HarnessSetupProblem[]? setup = null)
    {
        var history = new OperationHistoryStore(Path.Combine(_root, "history.json"));
        var providers = new HeadlessProviders(
            () => [new ProviderReadiness(true, "github", "ready")],
            _ => refresh?.Invoke() ?? new CheckRefreshResult(entries.Count(entry => entry.ManagementRecord is not null), 0),
            () => new InventorySnapshot(entries, DateTimeOffset.Now) { SetupProblems = setup ?? [] },
            preview ?? (record => ProviderResult<UpdatePreview>.Success(new UpdatePreview(record.InstallationId, "github",
                [new SkillUpdatePreview(record.InstallationId, Path.GetFileName(record.CanonicalPath), record.CanonicalPath, "v1", "v2", "h1", "h2", [])]), "ok")),
            (record, plan, _) => apply?.Invoke(record, plan) ?? ProviderResult<UpdateResult>.Success(new UpdateResult(record.InstallationId, "v2"), "ok"),
            recovery ?? (() => null));
        return (new HeadlessRunner(providers, new RollingLog(Path.Combine(_root, "logs")), history), history);
    }

    private static InventoryEntry Entry(string folder, ManagementRecord? record = null,
        InstallationHealth health = InstallationHealth.Healthy, string? detail = null)
        => new()
        {
            FolderName = folder,
            LocalPath = $@"C:\home\.agents\skills\{folder}",
            RootKind = RootKind.CanonicalAgents,
            Kind = EntryKind.RealFolder,
            ManagementStatus = record is null ? ManagementStatus.Unmanaged : ManagementStatus.Managed,
            Health = health,
            HealthDetail = detail,
            Metadata = new SkillMetadata(MetadataReadStatus.Valid, folder, "Test skill.", null),
            Exposures = new Dictionary<Harness, HarnessExposure> { [Harness.Codex] = HarnessExposure.Canonical() },
            ManagementRecord = record,
        };

    private static ManagementRecord Record(string folder, UpdateStatus status)
        => new()
        {
            InstallationId = $"install-{folder}",
            CanonicalPath = $@"C:\home\.agents\skills\{folder}",
            Provenance = new ProvenanceInfo
            {
                SourceProvider = "github",
                OriginalReference = "github.com/acme/toolbox",
                NormalizedSource = "github.com/acme/toolbox",
                Host = "github.com",
                Owner = "acme",
                Repository = "toolbox",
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
            LatestCheck = new CheckSnapshot { Status = status, InstalledRevision = "v1", CheckedAt = DateTimeOffset.Now },
        };
}
