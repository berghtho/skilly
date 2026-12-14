using System.IO;
using System.Text.Json;
using Skilly.Infrastructure;
using Skilly.Providers;
using Skilly.Providers.Apm;
using Skilly.Providers.GitHub;
using Skilly.Skills;
using Skilly.State;

namespace Skilly.Headless;

/// <summary>Exit codes of <c>Skilly.exe --headless</c>.</summary>
public static class HeadlessExitCode
{
    public const int Success = 0;
    public const int UpdateFailures = 1;
    public const int RecoveryRequired = 2;
    public const int AlreadyRunning = 3;
    public const int Fatal = 4;
}

public sealed record HeadlessSkillResult(string Skill, string Path, string Status, string Detail);

public sealed record HeadlessHarnessProblem(string Skill, string Path, string Root, string Problem);

public sealed record HeadlessReport(
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    int ExitCode,
    string Summary,
    IReadOnlyList<string> ProviderReadiness,
    int CheckedCount,
    int CheckFailureCount,
    int Updated,
    int Failed,
    int Blocked,
    IReadOnlyList<HeadlessSkillResult> Skills,
    IReadOnlyList<HeadlessHarnessProblem> HarnessProblems);

/// <summary>Provider operations the headless run needs, so tests can supply fakes.</summary>
public sealed record HeadlessProviders(
    Func<IReadOnlyList<ProviderReadiness>> Readiness,
    Func<CancellationToken, CheckRefreshResult> RefreshChecks,
    Func<InventorySnapshot> Scan,
    Func<ManagementRecord, ProviderResult<UpdatePreview>> PreviewUpdate,
    Func<ManagementRecord, UpdatePreview, CancellationToken, ProviderResult<UpdateResult>> ApplyUpdate,
    Func<string?> RecoveryDiagnostic);

/// <summary>
/// Runs Skilly without a window: refresh update checks, apply every applicable update without
/// review, rescan the Harness roots, record History, and report. Updates a provider reports as
/// blocked carry no applicable change, so they are reported, never applied.
/// </summary>
public sealed class HeadlessRunner(HeadlessProviders providers, RollingLog log, OperationHistoryStore history)
{
    public const string Operation = "Headless update";

    public HeadlessReport Run(CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.Now;
        var readiness = new List<string>();
        var results = new List<HeadlessSkillResult>();
        CheckRefreshResult checks = new(0, 0);
        var updated = 0;
        var failed = 0;
        var blocked = 0;

        HeadlessReport Finish(int exitCode, string summary, IReadOnlyList<HeadlessHarnessProblem>? problems = null)
        {
            var report = new HeadlessReport(started, DateTimeOffset.Now, exitCode, summary, readiness,
                checks.CheckedCount, checks.FailureCount, updated, failed, blocked, results, problems ?? []);
            (exitCode == HeadlessExitCode.Success ? (Action<string>)log.Info : log.Error)($"Headless run finished with exit code {exitCode}: {summary}");
            return report;
        }

        try
        {
            if (providers.RecoveryDiagnostic() is { } recovery)
                return Finish(HeadlessExitCode.RecoveryRequired, $"Recovery Required; nothing was changed. {recovery}");

            foreach (var item in providers.Readiness())
            {
                var line = $"{item.Provider}: {(item.IsReady ? "ready" : "not ready")}{(item.Version is null ? string.Empty : " " + item.Version)}. {item.Diagnostic}";
                readiness.Add(line);
                log.Info("Headless provider readiness: " + line);
            }

            checks = providers.RefreshChecks(cancellationToken);
            log.Info($"Headless check refresh: {checks.CheckedCount} checked, {checks.FailureCount} failed.");

            var records = providers.Scan().Entries
                .Where(IsUpdatable)
                .Select(entry => entry.ManagementRecord!)
                .ToList();
            // One preview per APM package; every other provider previews per installation.
            var targets = records
                .GroupBy(record => record.Provenance.SourceProvider == ApmClient.ProviderId
                    ? "apm:" + record.Provenance.Repository
                    : record.Provenance.SourceProvider + ":" + record.InstallationId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            var runId = Guid.NewGuid().ToString("N");
            var entries = history.Load().ToList();

            foreach (var record in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(record.CanonicalPath);
                var preview = providers.PreviewUpdate(record);
                if (!preview.Succeeded)
                {
                    failed++;
                    Record(name, record.CanonicalPath, "Preview failed", preview.Diagnostics);
                    continue;
                }

                if (!preview.Value!.CanApply)
                {
                    blocked++;
                    Record(name, record.CanonicalPath, "Blocked", preview.Value.Blocker ?? "No applicable update was found.");
                    continue;
                }

                var applied = providers.ApplyUpdate(record, preview.Value, cancellationToken);
                foreach (var skill in preview.Value.Skills)
                {
                    var revisions = $"{skill.InstalledRevision} → {skill.TargetRevision}";
                    if (applied.Succeeded)
                    {
                        updated++;
                        Record(skill.Name, skill.LocalPath, "Updated", revisions + "\nProvider postconditions verified; applied without review by headless mode.");
                    }
                    else
                    {
                        failed++;
                        Record(skill.Name, skill.LocalPath, "Failed", revisions + "\n" + applied.Diagnostics);
                    }
                }

                if (!applied.Succeeded && providers.RecoveryDiagnostic() is { } entered)
                {
                    Save();
                    return Finish(HeadlessExitCode.RecoveryRequired, $"Recovery Required after a failed update; remaining updates were not run. {entered}");
                }
            }

            Save();
            var rescan = providers.Scan();
            var problems = rescan.SetupProblems
                .Select(static setup => new HeadlessHarnessProblem($"({setup.Harness} setup)", setup.Path, setup.Harness.ToString(), setup.Problem))
                .Concat(rescan.Entries.SelectMany(HarnessProblems))
                .ToList();
            foreach (var problem in problems)
                log.Error($"Headless harness problem: {problem.Skill} ({problem.Root}) {problem.Problem}");

            var summary = $"Checked {checks.CheckedCount} managed Skill(s) ({checks.CheckFailureText()}); updated {updated}, failed {failed}, blocked {blocked}; {problems.Count} harness problem(s).";
            return Finish(failed > 0 ? HeadlessExitCode.UpdateFailures : HeadlessExitCode.Success, summary, problems);

            void Record(string skill, string path, string status, string detail)
            {
                results.Add(new HeadlessSkillResult(skill, path, status, detail));
                entries.Insert(0, new OperationEntry(runId, started, Operation, skill, path, status, detail, DateTimeOffset.Now));
                log.Info($"Headless {status}: {skill} — {detail.ReplaceLineEndings(" ")}");
            }

            void Save()
            {
                history.Save(entries);
                if (history.Notice is { } notice) log.Error(notice);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Finish(HeadlessExitCode.Fatal, $"Cancelled after {updated} update(s).");
        }
        catch (Exception exception)
        {
            log.Error("Headless run failed.", exception);
            return Finish(HeadlessExitCode.Fatal, $"Stopped after {updated} update(s): {exception.Message}");
        }
    }

    // Matches the window's Update all eligibility (InventoryRow.CanUpdate).
    private static bool IsUpdatable(InventoryEntry entry)
        => entry is { Health: InstallationHealth.Healthy, ManagementRecord.LatestCheck: { Status: UpdateStatus.UpdateAvailable, IsStale: false, Failure: null } };

    // Same rule the window uses to flag a row: anything but Healthy (collisions, links the
    // Harnesses skip, missing or modified installations, broken metadata, exposure problems).
    private static IEnumerable<HeadlessHarnessProblem> HarnessProblems(InventoryEntry entry)
    {
        if (entry.Health is not InstallationHealth.Healthy)
            yield return new(entry.FolderName, entry.LocalPath, entry.RootKind.ToString(), $"{entry.Health}: {entry.HealthDetail}");
    }

    public static void WriteReport(HeadlessReport report, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, overwrite: true);
    }
}

internal static class CheckRefreshResultText
{
    public static string CheckFailureText(this CheckRefreshResult result)
        => result.FailureCount == 0 ? "all checks succeeded" : $"{result.FailureCount} check(s) failed";
}
