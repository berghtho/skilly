using System.IO;
using Skilly.Infrastructure;
using Skilly.Providers.GitHub;
using Skilly.Skills;
using Skilly.State;

namespace Skilly.Providers.SkillsCli;

public sealed class SkillsCliProvider(
    SkillsCliClient client,
    StateStore stateStore,
    RollingLog log,
    string home,
    string? providerLockPath = null)
{
    private readonly SkillsCliLock _lock = new(providerLockPath ?? ResolveLockPath(home));

    public ProviderReadiness GetReadiness() => client.GetReadiness();

    public bool RecoveryRequired => stateStore.RecoveryRequired || TryLoadPending() is not null;

    public string RecoveryDiagnostic => stateStore.RecoveryDiagnostic
                                        ?? "A pending skills provider mutation requires restart recovery.";

    // A mutation left pending by a previous pin is still this provider's to restore.
    public bool OwnsPendingOperation(PendingOperation? pending)
        => pending?.TargetProviderEvidence is { } target
           && target.StartsWith("skills@", StringComparison.Ordinal)
           && SkillsCliClient.IsKnownVersion(target["skills@".Length..]);

    public RecoveryResult RecoverPendingOperation()
    {
        SkillyState state;
        try
        {
            state = stateStore.Load();
        }
        catch (RecoveryRequiredException exception)
        {
            return new RecoveryResult(RecoveryDisposition.RecoveryRequired, exception.Message);
        }
        var pending = state.PendingOperation;
        if (!OwnsPendingOperation(pending))
        {
            return new RecoveryResult(RecoveryDisposition.None, "No pending skills provider mutation requires recovery.");
        }
        var paths = pending!.StartingPaths.Take(pending.StartingPaths.Count - 1).Chunk(2)
            .Select(pair => new MutationPaths(pair[0], pair[1])).ToList();
        var snapshot = ProviderSnapshot.Open(
            pending.RecoveryDirectory!,
            _lock.Path,
            pending.StartingPathStates.LastOrDefault() == PathState.File,
            paths,
            pending.StartingPathStates,
            log);
        if (!snapshot.Restore())
        {
            var diagnostic = "Recovery Required: the pending skills provider mutation could not be restored from verified snapshots.";
            stateStore.EnterRecoveryRequired(diagnostic);
            return new RecoveryResult(RecoveryDisposition.RecoveryRequired, diagnostic);
        }
        state.PendingOperation = null;
        state.LastOperationNote = "Safely restored the pending skills provider mutation without retrying it.";
        stateStore.Save(state);
        snapshot.Cleanup();
        return new RecoveryResult(RecoveryDisposition.Restored, state.LastOperationNote);
    }

    public void RequestMutationCancellation()
    {
        var state = stateStore.Load();
        if (!OwnsPendingOperation(state.PendingOperation)) return;
        state.PendingOperation!.CancellationRequested = true;
        state.LastOperationNote = "Cancellation requested; pending skills provider recovery data retained.";
        stateStore.Save(state);
    }

    public ProviderResult<SkillsCliInspection> Inspect(string source)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                throw new ProviderFailure("A skills provider source reference is required.");
            }

            ValidateCredentialFreeReference(source);

            var before = ReadOnlyFingerprint();
            var result = client.Inspect(source.Trim());
            var inspection = client.ParseInspection(source.Trim(), result);
            inspection = inspection with { Skills = MarkAlreadyInstalled(inspection.Skills) };
            if (!string.Equals(before, ReadOnlyFingerprint(), StringComparison.Ordinal))
            {
                throw new ProviderFailure("Read-only provider inspection changed global Skill content or provider lock state.");
            }
            return ProviderResult<SkillsCliInspection>.Success(
                inspection,
                $"Read-only {SkillsCliClient.Package} inspection found {inspection.Skills.Count} Source Skill(s); nothing changed.");
        }
        catch (Exception exception)
        {
            return ProviderResult<SkillsCliInspection>.Failure(exception.Message);
        }
    }

    // Mirrors the InstallCore collision checks so the inspector can disable
    // Source Skills that a provider install would refuse anyway.
    private IReadOnlyList<SkillsCliSourceSkill> MarkAlreadyInstalled(IReadOnlyList<SkillsCliSourceSkill> skills)
    {
        var canonicalRoot = HarnessRoot.Create(RootKind.CanonicalAgents, home).FullPath;
        var claudeRoot = HarnessRoot.Create(RootKind.ClaudeSkills, home).FullPath;
        var lockEntries = _lock.Read();
        return skills.Select(skill => skill with
        {
            AlreadyInstalled = skill.MetadataValid
                && (PathEntryExists(Path.Combine(canonicalRoot, skill.FolderName))
                    || PathEntryExists(Path.Combine(claudeRoot, skill.FolderName))
                    || lockEntries.Keys.Any(name =>
                        string.Equals(SkillsCliClient.SanitizeName(name), skill.FolderName, StringComparison.OrdinalIgnoreCase))),
        }).ToList();
    }

    public ProviderResult<SkillsCliInstallResult> Install(
        SkillsCliInspection inspection,
        IReadOnlyList<SkillsCliSourceSkill> selected,
        CancellationToken cancellationToken = default)
        => Wrap(() => InstallCore(inspection, selected, cancellationToken), "Installed through the pinned skills provider and verified every postcondition.");

    public ProviderResult<CheckResult> Check(ManagementRecord record)
        => CheckLibrary([record])[record.InstallationId];

    public IReadOnlyDictionary<string, ProviderResult<CheckResult>> CheckLibrary(
        IReadOnlyList<ManagementRecord> records, CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, ProviderResult<CheckResult>>();
        var verified = new List<(ManagementRecord Record, string InstalledHash)>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (records.Count == 0) return results;
            var sources = records.Select(record => record.Provenance.OriginalReference).Distinct(StringComparer.Ordinal).ToList();
            if (sources.Count != 1) throw new ProviderFailure("A library Check requires one exact recorded source reference.");
            var currentLock = _lock.Read();
            var currentInventory = client.ListGlobal(cancellationToken: cancellationToken);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var current = RequireManagedRecord(record.InstallationId, requireHealthy: true);
                    if (current.Provenance.OriginalReference != sources[0])
                        throw new ProviderFailure("The recorded Skill Library changed before Check.");
                    VerifyCurrentProviderEvidence(current, currentLock, currentInventory);
                    verified.Add((current, PayloadHasher.HashFolder(current.CanonicalPath)));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    results[record.InstallationId] = ProviderResult<CheckResult>.Failure(exception.Message);
                }
            }
            if (verified.Count == 0) return results;
            var temporaryRoot = Path.Combine(Path.GetDirectoryName(stateStore.FilePath)!, "provider-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporaryRoot);
            try
            {
                var environment = IsolatedEnvironment(temporaryRoot);
                var names = verified.Select(item => item.Record.Provenance.ProviderSkillName ?? Path.GetFileName(item.Record.CanonicalPath))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var process = client.AcquireForCheck(sources[0], names, environment, cancellationToken);
                IReadOnlyList<SkillsCliSourceSkill>? sourceSkills = null;
                void MarkMissingSkills()
                {
                    sourceSkills ??= client.ParseInspection(sources[0], client.Inspect(sources[0], cancellationToken)).Skills;
                    foreach (var (current, _) in verified.ToList())
                    {
                        var name = current.Provenance.ProviderSkillName ?? Path.GetFileName(current.CanonicalPath);
                        if (sourceSkills.Any(skill => skill.Name.Equals(name, StringComparison.Ordinal))) continue;
                        var warning = $"Skill '{name}' is no longer listed by the recorded source '{sources[0]}'. It may have been removed or renamed upstream. "
                            + "Your installed copy was kept. Use Uninstall to remove it, or Hide Skill to keep it out of the list. Update Library to choose available Skills.";
                        results[current.InstallationId] = ProviderResult<CheckResult>.Success(new CheckResult(
                            UpdateStatus.SourceUnavailable, current.InstalledRevision, null, null, null, null, DateTimeOffset.Now, warning), warning);
                        verified.RemoveAll(item => item.Record.InstallationId == current.InstallationId);
                    }
                }
                if (!process.Succeeded)
                {
                    MarkMissingSkills();
                    if (verified.Count == 0) return results;
                    var remaining = verified.Select(item => item.Record.Provenance.ProviderSkillName ?? Path.GetFileName(item.Record.CanonicalPath)).ToList();
                    if (remaining.Count != names.Count)
                        process = client.AcquireForCheck(sources[0], remaining, environment, cancellationToken);
                }
                SkillsCliClient.RequireExit(process, "Read-only isolated provider acquisition");
                var temporaryLock = new SkillsCliLock(Path.Combine(temporaryRoot, "state", "skills", ".skill-lock.json"));
                var availableLock = temporaryLock.Read();
                if (verified.Any(item => !availableLock.Values.Any(entry =>
                    entry.Name.Equals(item.Record.Provenance.ProviderSkillName ?? Path.GetFileName(item.Record.CanonicalPath), StringComparison.OrdinalIgnoreCase))))
                    MarkMissingSkills();
                var availableInventory = client.ListGlobal(environment, cancellationToken);
                foreach (var (current, installedHash) in verified)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var selectionName = current.Provenance.ProviderSkillName ?? Path.GetFileName(current.CanonicalPath);
                        var availableCanonical = Path.Combine(temporaryRoot, ".agents", "skills", Path.GetFileName(current.CanonicalPath));
                        var availableClaude = Path.Combine(temporaryRoot, ".claude", "skills", Path.GetFileName(current.CanonicalPath));
                        var evidence = FindLockEntry(availableLock, selectionName, Path.GetFileName(current.CanonicalPath));
                        VerifySourceEvidence(current.Provenance.OriginalReference, evidence);
                        VerifyCanonicalAndExposure(availableCanonical, availableClaude);
                        VerifyListedSkill(availableInventory, availableCanonical);
                        var availableHash = PayloadHasher.HashFolder(availableCanonical);
                        var pinned = current.Provenance.TrackingRuleKind is TrackingRuleKind.Tag or TrackingRuleKind.Commit;
                        var status = pinned ? UpdateStatus.Pinned
                            : string.Equals(availableHash, installedHash, StringComparison.OrdinalIgnoreCase)
                                ? UpdateStatus.Current : UpdateStatus.UpdateAvailable;
                        results[current.InstallationId] = ProviderResult<CheckResult>.Success(new CheckResult(
                            status, current.InstalledRevision, null, evidence.SkillFolderHash,
                            evidence.UpdatedAt ?? evidence.InstalledAt, availableHash, DateTimeOffset.Now,
                            pinned && !string.Equals(evidence.SkillFolderHash, current.InstalledRevision, StringComparison.Ordinal)
                                ? "The pinned provider ref resolves to different content; Skilly will not update it automatically." : null,
                            AvailableContentIdentity: evidence.SkillFolderHash),
                            $"Read-only {SkillsCliClient.Package} library comparison completed in an isolated temporary home; installed content was not changed.");
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        results[current.InstallationId] = ProviderResult<CheckResult>.Failure(exception.Message);
                    }
                }
            }
            finally
            {
                DeleteDirectorySafe(temporaryRoot);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            foreach (var record in records)
                results.TryAdd(record.InstallationId, ProviderResult<CheckResult>.Failure(exception.Message));
        }
        return results;
    }

    public ProviderResult<UpdatePreview> PreviewUpdate(ManagementRecord requested)
        => Wrap(() =>
        {
            var record = RequireManagedRecord(requested.InstallationId, requireHealthy: true);
            RequireFreshUpdate(record);
            VerifyCurrentProviderEvidence(record);
            var target = AcquireReplacement(record, includePreview: true);
            // Compare content only. The CLI records skillFolderHash as a GitHub tree SHA when its
            // anonymous tree request succeeds and as a local SHA-256 when it is rate limited, so
            // the same content can carry either form from one call to the next.
            if (!string.Equals(target.PayloadHash, record.LatestCheck!.AvailablePayloadHash, StringComparison.OrdinalIgnoreCase))
                throw new ProviderFailure("Source content changed after Check. Refresh checks before preview.");
            return new UpdatePreview("skills:" + record.InstallationId, "skills",
                // Pin the preview to the checked revision so a later Check still invalidates it.
                [PreviewFiles.ForSkill(record, record.LatestCheck.AvailableRevision!, target.PayloadHash, target.Files!)]);
        }, "Read-only update preview ready.");

    public ProviderResult<SkillsCliUpdateResult> Update(ManagementRecord record, CancellationToken cancellationToken = default, UpdatePreview? preview = null)
        => Wrap(() => UpdateCore(record, cancellationToken, preview), "Updated through the pinned skills provider and reconciled provider and Skilly authority.");

    public ProviderResult<SkillsCliManagedReinstallPlan> PlanManagedReinstall(ManagementRecord record)
        => Wrap(() => PlanManagedReinstallCore(record), "Verified the exact skills provider replacement path and revision. Nothing changed.");

    public ProviderResult<LifecycleResult> ManagedReinstall(
        SkillsCliManagedReinstallPlan plan,
        CancellationToken cancellationToken = default)
        => Wrap(() => ManagedReinstallCore(plan, cancellationToken), "Managed Reinstall replaced content through the pinned skills provider and verified every postcondition.");

    public ProviderResult<LifecycleResult> Uninstall(ManagementRecord record, CancellationToken cancellationToken = default)
        => Wrap(() => UninstallCore(record, cancellationToken), "Uninstalled through the pinned skills provider and verified absence before authority removal.");

    private SkillsCliInstallResult InstallCore(
        SkillsCliInspection inspection,
        IReadOnlyList<SkillsCliSourceSkill> selected,
        CancellationToken cancellationToken)
    {
        if (selected.Count == 0)
        {
            throw new ProviderFailure("No Source Skills are selected; installation is unavailable.");
        }
        if (selected.Any(static skill => !skill.MetadataValid))
        {
            throw new ProviderFailure("Every selected Source Skill must have a valid provider identity.");
        }
        var duplicateFolders = selected.GroupBy(static skill => skill.FolderName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicateFolders is not null)
        {
            throw new ProviderFailure($"Multiple Source Skills resolve to canonical folder '{duplicateFolders.Key}'.");
        }

        var state = RequireWritableState();
        var canonicalRoot = HarnessRoot.Create(RootKind.CanonicalAgents, home).FullPath;
        var claudeRoot = HarnessRoot.Create(RootKind.ClaudeSkills, home).FullPath;
        var paths = selected.Select(skill => new MutationPaths(
            Path.Combine(canonicalRoot, skill.FolderName),
            Path.Combine(claudeRoot, skill.FolderName))).ToList();
        var existingLock = _lock.Read();
        foreach (var path in paths)
        {
            if (PathEntryExists(path.Canonical) || PathEntryExists(path.Claude))
            {
                throw new ProviderFailure($"'{path.Canonical}' or its Claude destination already exists. Collision blocks provider installation.");
            }
            if (existingLock.Keys.Any(name => string.Equals(SkillsCliClient.SanitizeName(name), Path.GetFileName(path.Canonical), StringComparison.OrdinalIgnoreCase)))
            {
                throw new ProviderFailure($"The provider lock already contains '{Path.GetFileName(path.Canonical)}' without matching canonical content.");
            }
        }

        var pending = CreatePending(MutationType.Install, [], paths, paths.Select(static _ => (string?)null).ToList());
        pending.TargetProviderEvidence = SkillsCliClient.Package;
        state.PendingOperation = pending;
        stateStore.Save(state);
        var snapshot = ProviderSnapshot.Create(pending.RecoveryDirectory!, _lock.Path, paths, log);
        try
        {
            SavePhase(state, pending, PendingOperationPhase.SnapshotReady);
            foreach (var skill in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SavePhase(state, pending, PendingOperationPhase.MutationStarted);
                var process = client.Install(inspection.OriginalReference, skill.Name);
                SkillsCliClient.RequireExit(process, $"Install of '{skill.Name}'");
                cancellationToken.ThrowIfCancellationRequested();
            }

            var lockEntries = _lock.Read();
            var listed = client.ListGlobal();
            var records = new List<ManagementRecord>();
            for (var index = 0; index < selected.Count; index++)
            {
                var skill = selected[index];
                var path = paths[index];
                VerifyCanonicalAndExposure(path.Canonical, path.Claude);
                VerifyListedSkill(listed, path.Canonical);
                var evidence = FindLockEntry(lockEntries, skill.Name, skill.FolderName);
                records.Add(CreateRecord(inspection, skill, path, evidence));
            }

            pending.AffectedInstallationIds = records.Select(static record => record.InstallationId).ToList();
            pending.TargetPayloadHash = string.Join(';', records.Select(static record => record.InstalledPayloadHash));
            SavePhase(state, pending, PendingOperationPhase.Verified);
            state.Records.AddRange(records);
            state.PendingOperation = null;
            state.LastOperationNote = $"installed {records.Count} Skill(s) through {SkillsCliClient.Package}";
            stateStore.Save(state);
            VerifyPersisted(records.Select(static record => record.InstallationId));
            snapshot.Cleanup();
            return new SkillsCliInstallResult(records.Select(record => new SkillsCliInstalledSkill(
                record.Provenance.SourceSkillPath,
                record.CanonicalPath)).ToList());
        }
        catch (OperationCanceledException)
        {
            RetainCancellation(state, pending);
            throw;
        }
        catch (Exception exception)
        {
            FailAndRestore(state, pending, snapshot, exception, "Install", []);
            throw;
        }
    }

    private SkillsCliUpdateResult UpdateCore(ManagementRecord requested, CancellationToken cancellationToken, UpdatePreview? preview = null)
    {
        var state = RequireWritableState();
        var record = FindRecord(state, requested.InstallationId);
        var startingRecord = CloneRecord(record);
        RequireFreshUpdate(record);
        VerifyManagedTopology(record);
        VerifyCurrentProviderEvidence(record);
        var check = record.LatestCheck!;
        preview?.VerifyStarting(record);
        preview?.VerifyTarget(record.CanonicalPath, check.AvailablePayloadHash!);
        var paths = new List<MutationPaths> { new(record.CanonicalPath, record.IntendedClaudeJunctionPath!) };
        var pending = CreatePending(MutationType.Update, [record.InstallationId], paths, [record.InstalledPayloadHash]);
        pending.TargetPayloadHash = check.AvailablePayloadHash;
        pending.TargetRevision = check.AvailableRevision;
        pending.TargetContentIdentity = check.AvailableContentIdentity;
        pending.TargetProviderEvidence = SkillsCliClient.Package;
        state.PendingOperation = pending;
        stateStore.Save(state);
        var snapshot = ProviderSnapshot.Create(pending.RecoveryDirectory!, _lock.Path, paths, log);
        try
        {
            SavePhase(state, pending, PendingOperationPhase.SnapshotReady);
            cancellationToken.ThrowIfCancellationRequested();
            VerifyManagedTopology(record);
            SavePhase(state, pending, PendingOperationPhase.MutationStarted);
            var name = record.Provenance.ProviderSkillName ?? Path.GetFileName(record.CanonicalPath);
            // The CLI's update command may silently skip a Skill and also removes
            // missing siblings from the same source. Re-add only this recorded
            // selection, exactly as Check and preview acquired it.
            var process = client.Install(record.Provenance.OriginalReference, name);
            SkillsCliClient.RequireExit(process, $"Update of '{name}'");
            cancellationToken.ThrowIfCancellationRequested();

            VerifyCanonicalAndExposure(record.CanonicalPath, record.IntendedClaudeJunctionPath!);
            VerifyListedSkill(client.ListGlobal(), record.CanonicalPath);
            var evidence = FindLockEntry(_lock.Read(), name, Path.GetFileName(record.CanonicalPath));
            VerifySourceEvidence(record.Provenance.OriginalReference, evidence);
            var actualHash = PayloadHasher.HashFolder(record.CanonicalPath);
            // Payload only: skillFolderHash may switch between tree-SHA and SHA-256 form for unchanged content.
            if (!string.Equals(actualHash, check.AvailablePayloadHash, StringComparison.OrdinalIgnoreCase))
            {
                var unchanged = string.Equals(actualHash, startingRecord.InstalledPayloadHash, StringComparison.OrdinalIgnoreCase);
                throw new ProviderFailure("Provider update did not produce the exact payload verified by Check. "
                    + (unchanged ? "The provider left the installed content unchanged. " : "The downloaded content differed from the checked version. ")
                    + $"Expected content {check.AvailablePayloadHash}; provider produced {actualHash}. "
                    + "Refresh checks and review the update again, or use Replace install to fetch a clean copy. This is not evidence that the Skill was removed upstream.");
            }

            SavePhase(state, pending, PendingOperationPhase.Verified);
            ApplyEvidence(record, evidence, actualHash, OperationOutcome.Updated);
            record.LatestCheck = new CheckSnapshot
            {
                Status = UpdateStatus.Current,
                InstalledRevision = evidence.SkillFolderHash,
                AvailableRevision = evidence.SkillFolderHash,
                AvailablePayloadHash = actualHash,
                AvailableContentIdentity = evidence.SkillFolderHash,
                CheckedAt = DateTimeOffset.Now,
            };
            state.PendingOperation = null;
            state.LastOperationNote = $"updated skills provider Skill '{record.Provenance.SourceSkillPath}'";
            stateStore.Save(state);
            VerifyPersisted([record.InstallationId]);
            snapshot.Cleanup();
            return new SkillsCliUpdateResult(record.InstallationId, record.InstalledRevision);
        }
        catch (OperationCanceledException)
        {
            RetainCancellation(state, pending);
            throw;
        }
        catch (Exception exception)
        {
            FailAndRestore(state, pending, snapshot, exception, "Update", [startingRecord]);
            throw;
        }
    }

    private SkillsCliManagedReinstallPlan PlanManagedReinstallCore(ManagementRecord requested)
    {
        var state = RequireWritableState();
        var record = FindRecord(state, requested.InstallationId);
        var startingHash = VerifyReinstallableTopology(record);
        VerifyCurrentProviderEvidence(record);
        var target = AcquireReplacement(record);
        return new SkillsCliManagedReinstallPlan(
            record.InstallationId,
            record.CanonicalPath,
            target.PayloadHash,
            target.PayloadHash,
            startingHash,
            target.Evidence.Evidence,
            record.Provenance.ProviderSkillName ?? Path.GetFileName(record.CanonicalPath),
            record.Provenance.OriginalReference);
    }

    private LifecycleResult ManagedReinstallCore(SkillsCliManagedReinstallPlan plan, CancellationToken cancellationToken)
    {
        var state = RequireWritableState();
        var record = FindRecord(state, plan.InstallationId);
        if (!PathsEqual(record.CanonicalPath, plan.ExactPath))
        {
            throw new ProviderFailure("The exact Managed Reinstall path changed after confirmation.");
        }
        var startingHash = VerifyReinstallableTopology(record);
        if (!string.Equals(startingHash, plan.StartingPayloadHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderFailure("The local Skill content changed after the Managed Reinstall plan was confirmed; prepare a new plan.");
        }
        VerifyCurrentProviderEvidence(record);
        var target = AcquireReplacement(record);
        if (!string.Equals(target.PayloadHash, plan.PayloadHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderFailure("The skills provider replacement payload changed after confirmation; prepare a new Managed Reinstall plan.");
        }

        var startingRecord = CloneRecord(record);
        var paths = new List<MutationPaths> { new(record.CanonicalPath, record.IntendedClaudeJunctionPath!) };
        var pending = CreatePending(MutationType.ManagedReinstall, [record.InstallationId], paths, [startingHash]);
        pending.TargetPayloadHash = plan.PayloadHash;
        pending.TargetRevision = plan.Revision;
        pending.TargetContentIdentity = plan.Revision;
        pending.TargetProviderEvidence = SkillsCliClient.Package;
        state.PendingOperation = pending;
        stateStore.Save(state);
        var snapshot = ProviderSnapshot.Create(pending.RecoveryDirectory!, _lock.Path, paths, log);
        try
        {
            SavePhase(state, pending, PendingOperationPhase.SnapshotReady);
            cancellationToken.ThrowIfCancellationRequested();
            SavePhase(state, pending, PendingOperationPhase.MutationStarted);

            RemoveAndVerify(record, plan.ProviderSkillName, cancellationToken);
            SkillsCliClient.RequireExit(client.Install(plan.Source, plan.ProviderSkillName), $"Managed Reinstall acquisition of '{plan.ProviderSkillName}'");
            cancellationToken.ThrowIfCancellationRequested();

            VerifyCanonicalAndExposure(record.CanonicalPath, record.IntendedClaudeJunctionPath!);
            VerifyListedSkill(client.ListGlobal(), record.CanonicalPath);
            var evidence = FindLockEntry(_lock.Read(), plan.ProviderSkillName, Path.GetFileName(record.CanonicalPath));
            VerifySourceEvidence(plan.Source, evidence);
            var actualHash = PayloadHasher.HashFolder(record.CanonicalPath);
            if (!string.Equals(actualHash, plan.PayloadHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderFailure("Managed Reinstall did not reproduce the confirmed payload hash.");
            }

            SavePhase(state, pending, PendingOperationPhase.Verified);
            ApplyEvidence(record, evidence, actualHash, OperationOutcome.Reinstalled);
            record.LatestCheck = new CheckSnapshot
            {
                Status = UpdateStatus.Current,
                InstalledRevision = evidence.SkillFolderHash,
                AvailableRevision = evidence.SkillFolderHash,
                AvailablePayloadHash = actualHash,
                AvailableContentIdentity = evidence.SkillFolderHash,
                CheckedAt = DateTimeOffset.Now,
            };
            state.PendingOperation = null;
            state.LastOperationNote = $"reinstalled skills provider Skill '{record.Provenance.SourceSkillPath}' without merging files";
            stateStore.Save(state);
            VerifyPersisted([record.InstallationId]);
            snapshot.Cleanup();
            return new LifecycleResult(record.CanonicalPath, "Managed Reinstall completed through the pinned skills provider without merging files.");
        }
        catch (OperationCanceledException)
        {
            RetainCancellation(state, pending);
            throw;
        }
        catch (Exception exception)
        {
            FailAndRestore(state, pending, snapshot, exception, "Managed Reinstall", [startingRecord]);
            throw;
        }
    }

    private LifecycleResult UninstallCore(ManagementRecord requested, CancellationToken cancellationToken)
    {
        var state = RequireWritableState();
        var record = FindRecord(state, requested.InstallationId);
        var startingRecord = CloneRecord(record);
        VerifyManagedTopology(record);
        VerifyCurrentProviderEvidence(record);
        var paths = new List<MutationPaths> { new(record.CanonicalPath, record.IntendedClaudeJunctionPath!) };
        var pending = CreatePending(MutationType.Uninstall, [record.InstallationId], paths, [record.InstalledPayloadHash]);
        pending.TargetProviderEvidence = SkillsCliClient.Package;
        state.PendingOperation = pending;
        stateStore.Save(state);
        var snapshot = ProviderSnapshot.Create(pending.RecoveryDirectory!, _lock.Path, paths, log);
        try
        {
            SavePhase(state, pending, PendingOperationPhase.SnapshotReady);
            cancellationToken.ThrowIfCancellationRequested();
            VerifyManagedTopology(record);
            SavePhase(state, pending, PendingOperationPhase.MutationStarted);
            var name = record.Provenance.ProviderSkillName ?? Path.GetFileName(record.CanonicalPath);
            RemoveAndVerify(record, name, cancellationToken);

            SavePhase(state, pending, PendingOperationPhase.Verified);
            state.Records.Remove(record);
            state.PendingOperation = null;
            state.LastOperationNote = $"uninstalled skills provider Skill '{record.Provenance.SourceSkillPath}'";
            stateStore.Save(state);
            if (stateStore.Load().Records.Any(candidate => candidate.InstallationId == record.InstallationId))
            {
                throw new ProviderFailure("Durable state retained authority after verified provider uninstall.");
            }
            snapshot.Cleanup();
            return new LifecycleResult(record.CanonicalPath, "Healthy Managed provider uninstall completed and reconciled.");
        }
        catch (OperationCanceledException)
        {
            RetainCancellation(state, pending);
            throw;
        }
        catch (Exception exception)
        {
            FailAndRestore(state, pending, snapshot, exception, "Uninstall", [startingRecord]);
            throw;
        }
    }

    private ManagementRecord CreateRecord(
        SkillsCliInspection inspection,
        SkillsCliSourceSkill skill,
        MutationPaths paths,
        SkillsCliLockEntry evidence)
    {
        var hash = PayloadHasher.HashFolder(paths.Canonical);
        VerifySourceEvidence(inspection.OriginalReference, evidence);
        var metadata = SkillMdReader.Read(paths.Canonical, skill.FolderName);
        if (metadata.Status != MetadataReadStatus.Valid)
        {
            throw new ProviderFailure($"Installed SKILL.md is invalid: {metadata.Error}");
        }
        var record = new ManagementRecord
        {
            InstallationId = Guid.NewGuid().ToString("N"),
            CanonicalPath = Path.GetFullPath(paths.Canonical),
            Provenance = new ProvenanceInfo
            {
                SourceProvider = "skills",
                OriginalReference = inspection.OriginalReference,
                NormalizedSource = evidence.NormalizedSource,
                Host = Uri.TryCreate(evidence.SourceUrl, UriKind.Absolute, out var uri) ? uri.Host : string.Empty,
                Owner = string.Empty,
                Repository = evidence.Source,
                SourceSkillPath = evidence.SourceSkillPath,
                TrackingRule = evidence.TrackingRule,
                TrackingRuleKind = evidence.TrackingRuleKind,
                ResolvedCommit = evidence.SkillFolderHash,
                SelectedContentIdentity = evidence.SkillFolderHash,
                ProviderVersion = SkillsCliClient.Version,
                ProviderSkillName = skill.Name,
            },
            IntendedClaudeJunctionPath = Path.GetFullPath(paths.Claude),
            InstalledRevision = evidence.SkillFolderHash,
            InstalledPayloadHash = hash,
            InstalledFileCount = Directory.EnumerateFiles(paths.Canonical, "*", SearchOption.AllDirectories).Count(),
            ProviderEvidence = evidence.Evidence,
            LastOperationOutcome = OperationOutcome.Installed,
        };
        return record;
    }

    private void ApplyEvidence(ManagementRecord record, SkillsCliLockEntry evidence, string payloadHash, OperationOutcome outcome)
    {
        record.InstalledRevision = evidence.SkillFolderHash;
        record.InstalledPayloadHash = payloadHash;
        record.InstalledFileCount = Directory.EnumerateFiles(record.CanonicalPath, "*", SearchOption.AllDirectories).Count();
        record.ProviderEvidence = evidence.Evidence;
        record.Provenance.NormalizedSource = evidence.NormalizedSource;
        record.Provenance.SourceSkillPath = evidence.SourceSkillPath;
        record.Provenance.TrackingRule = evidence.TrackingRule;
        record.Provenance.TrackingRuleKind = evidence.TrackingRuleKind;
        record.Provenance.ResolvedCommit = evidence.SkillFolderHash;
        record.Provenance.SelectedContentIdentity = evidence.SkillFolderHash;
        record.Provenance.ProviderVersion = SkillsCliClient.Version;
        record.LastOperationOutcome = outcome;
    }

    private ManagementRecord RequireManagedRecord(string installationId, bool requireHealthy)
    {
        var state = stateStore.Load();
        if (state.PendingOperation is not null)
        {
            throw new ProviderFailure("Checks are unavailable while a mutation is pending.");
        }
        var record = FindRecord(state, installationId);
        if (requireHealthy)
        {
            VerifyManagedTopology(record);
        }
        return record;
    }

    private static ManagementRecord FindRecord(SkillyState state, string installationId)
    {
        var record = state.Records.SingleOrDefault(candidate => candidate.InstallationId == installationId);
        if (record is null || !string.Equals(record.Provenance.SourceProvider, "skills", StringComparison.Ordinal))
        {
            throw new ProviderFailure("The selected installation has no current skills provider Management Record.");
        }
        return record;
    }

    private SkillyState RequireWritableState()
    {
        if (stateStore.RecoveryRequired)
        {
            throw new ProviderFailure(stateStore.RecoveryDiagnostic ?? "Recovery Required; Skilly is read-only.");
        }
        var state = stateStore.Load();
        if (state.PendingOperation is not null)
        {
            throw new ProviderFailure("Another mutation is pending. Skilly remains read-only until recovery reconciles it.");
        }
        return state;
    }

    private PendingOperation? TryLoadPending()
    {
        try
        {
            return stateStore.Load().PendingOperation;
        }
        catch (RecoveryRequiredException)
        {
            return null;
        }
    }

    private static void RequireFreshUpdate(ManagementRecord record)
    {
        var check = record.LatestCheck;
        if (check?.Status != UpdateStatus.UpdateAvailable || check.IsStale || check.Failure is not null
            || string.IsNullOrWhiteSpace(check.AvailableRevision)
            || string.IsNullOrWhiteSpace(check.AvailablePayloadHash)
            || string.IsNullOrWhiteSpace(check.AvailableContentIdentity))
        {
            throw new ProviderFailure("A fresh read-only Check reporting Update Available is required before provider update.");
        }
    }

    private static void VerifyManagedTopology(ManagementRecord record)
    {
        if (!Directory.Exists(record.CanonicalPath)
            || File.GetAttributes(record.CanonicalPath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new ProviderFailure("The canonical Skill Installation is missing or has conflicting topology.");
        }
        var hash = PayloadHasher.HashFolder(record.CanonicalPath);
        if (!string.Equals(hash, record.InstalledPayloadHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderFailure("The Skill Installation is Locally Modified; provider mutation is blocked.");
        }
        if (record.IntendedClaudeJunctionPath is null
            || !Junction.IsJunctionTo(record.IntendedClaudeJunctionPath, record.CanonicalPath))
        {
            throw new ProviderFailure("The intended Claude Harness Exposure is not a verified junction.");
        }
    }

    private static string VerifyReinstallableTopology(ManagementRecord record)
    {
        if (!Directory.Exists(record.CanonicalPath)
            || File.GetAttributes(record.CanonicalPath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new ProviderFailure("The canonical Skill Installation is missing or has conflicting topology.");
        }
        if (record.IntendedClaudeJunctionPath is null)
        {
            throw new ProviderFailure("The Management Record has no intended Claude Harness Exposure.");
        }
        if (PathEntryExists(record.IntendedClaudeJunctionPath)
            && !Junction.IsJunctionTo(record.IntendedClaudeJunctionPath, record.CanonicalPath))
        {
            throw new ProviderFailure("The intended Claude destination has conflicting topology; Managed Reinstall is blocked as a Collision.");
        }
        return PayloadHasher.HashFolder(record.CanonicalPath);
    }

    private void VerifyCurrentProviderEvidence(ManagementRecord record)
        => VerifyCurrentProviderEvidence(record, _lock.Read(), client.ListGlobal());

    private static void VerifyCurrentProviderEvidence(ManagementRecord record,
        IReadOnlyDictionary<string, SkillsCliLockEntry> entries, IReadOnlyList<SkillsCliListedSkill> inventory)
    {
        var name = record.Provenance.ProviderSkillName ?? Path.GetFileName(record.CanonicalPath);
        var evidence = FindLockEntry(entries, name, Path.GetFileName(record.CanonicalPath));
        VerifySourceEvidence(record.Provenance.OriginalReference, evidence);
        if (!evidence.MatchesRecorded(record.Provenance.ProviderVersion, record.ProviderEvidence)
            || !string.Equals(evidence.SkillFolderHash, record.InstalledRevision, StringComparison.Ordinal))
        {
            throw new ProviderFailure("Current provider lock evidence no longer matches recorded Provenance; mutation and Check are blocked.");
        }
        VerifyListedSkill(inventory, record.CanonicalPath);
    }

    private void RemoveAndVerify(ManagementRecord record, string providerName, CancellationToken cancellationToken)
    {
        var process = client.Uninstall(providerName);
        cancellationToken.ThrowIfCancellationRequested();
        if (!process.Succeeded)
            log.Error($"Provider removal of '{providerName}' exited with code {process.ExitCode}. {DiagnosticText.Clean(process.CombinedOutput)}");
        try
        {
            VerifyProviderAbsence(record, providerName);
        }
        catch (Exception exception) when (!process.Succeeded && exception is not OperationCanceledException)
        {
            SkillsCliClient.RequireExit(process, $"Removal of '{providerName}'");
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
        // The Windows CLI can crash during shutdown after completing removal. Its exit code
        // cannot override independently verified absence of content, exposure, lock and inventory.
        if (!process.Succeeded)
            log.Info($"Completed removal of '{providerName}' despite provider exit code {process.ExitCode}; content, Claude exposure, provider lock and inventory absence were verified.");
    }

    private void VerifyProviderAbsence(ManagementRecord record, string providerName)
    {
        if (PathEntryExists(record.CanonicalPath) || PathEntryExists(record.IntendedClaudeJunctionPath!))
        {
            throw new ProviderFailure("Provider removal left canonical content or the Claude Harness Exposure behind.");
        }
        if (_lock.Read().Values.Any(entry => string.Equals(entry.Name, providerName, StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(SkillsCliClient.SanitizeName(entry.Name), Path.GetFileName(record.CanonicalPath), StringComparison.OrdinalIgnoreCase))
            || client.ListGlobal().Any(skill => PathsEqual(skill.Path, record.CanonicalPath)))
        {
            throw new ProviderFailure("Provider removal left lock or inventory ownership behind.");
        }
    }

    private ReplacementAcquisition AcquireReplacement(ManagementRecord record, bool includePreview = false)
    {
        var temporaryRoot = Path.Combine(Path.GetDirectoryName(stateStore.FilePath)!, "provider-reinstall-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            var environment = IsolatedEnvironment(temporaryRoot);
            var name = record.Provenance.ProviderSkillName ?? Path.GetFileName(record.CanonicalPath);
            var acquisition = client.Install(record.Provenance.OriginalReference, name, environment);
            if (!acquisition.Succeeded)
            {
                log.Error($"Replacement acquisition failed for '{name}'. {DiagnosticText.Clean(acquisition.CombinedOutput)}");
                if (SkillsCliClient.ReportsMissingSkill(acquisition, name))
                    throw new ProviderFailure($"The source no longer offers '{name}'. Local copy kept. Use Uninstall, Hide Skill, or Update Library to choose another Skill.");
            }
            SkillsCliClient.RequireExit(acquisition, "Replacement acquisition");
            var canonical = Path.Combine(temporaryRoot, ".agents", "skills", Path.GetFileName(record.CanonicalPath));
            var claude = Path.Combine(temporaryRoot, ".claude", "skills", Path.GetFileName(record.CanonicalPath));
            var temporaryLock = new SkillsCliLock(Path.Combine(temporaryRoot, "state", "skills", ".skill-lock.json"));
            VerifyCanonicalAndExposure(canonical, claude);
            VerifyListedSkill(client.ListGlobal(environment), canonical);
            var evidence = FindLockEntry(temporaryLock.Read(), name, Path.GetFileName(record.CanonicalPath));
            VerifySourceEvidence(record.Provenance.OriginalReference, evidence);
            var hash = PayloadHasher.HashFolder(canonical);
            return new ReplacementAcquisition(evidence, hash, includePreview ? PreviewFiles.ReadVerifiedFolder(canonical, hash) : null);
        }
        finally
        {
            DeleteDirectorySafe(temporaryRoot);
        }
    }

    private static void VerifyCanonicalAndExposure(string canonical, string claude)
    {
        if (!Directory.Exists(canonical) || File.GetAttributes(canonical).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new ProviderFailure("Provider output did not contain one real canonical Skill folder.");
        }
        if (!Junction.IsJunctionTo(claude, canonical))
        {
            throw new ProviderFailure("The provider's Claude output is not a junction to canonical content; copy fallback is a failed operation.");
        }
        if (SkillMdReader.Read(canonical, Path.GetFileName(canonical)).Status != MetadataReadStatus.Valid)
        {
            throw new ProviderFailure("Provider output does not contain valid canonical SKILL.md metadata.");
        }
    }

    private static void VerifyListedSkill(IReadOnlyList<SkillsCliListedSkill> listed, string canonical)
    {
        var matches = listed.Where(skill => PathsEqual(skill.Path, canonical)).ToList();
        if (matches.Count != 1 || !string.Equals(matches[0].Scope, "global", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderFailure("Provider global inventory does not identify exactly one canonical installation.");
        }
    }

    private static SkillsCliLockEntry FindLockEntry(
        IReadOnlyDictionary<string, SkillsCliLockEntry> entries,
        string providerName,
        string folderName)
    {
        var matches = entries.Values.Where(entry =>
            string.Equals(entry.Name, providerName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(SkillsCliClient.SanitizeName(entry.Name), folderName, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1
            ? matches[0]
            : throw new ProviderFailure("Provider lock did not contain exactly one complete entry for the resulting canonical Skill.");
    }

    private static void VerifySourceEvidence(string requestedSource, SkillsCliLockEntry evidence)
    {
        var requested = ComparableSource(requestedSource);
        var candidates = new[] { evidence.Source, evidence.SourceUrl }
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(value => ComparableSource(value!));
        if (!candidates.Any(candidate => string.Equals(candidate, requested, StringComparison.OrdinalIgnoreCase)
                                         || requested.StartsWith(candidate + '/', StringComparison.OrdinalIgnoreCase)))
        {
            throw new ProviderFailure("Provider lock source evidence does not match the requested normalized Skill Library.");
        }
    }

    private static string ComparableSource(string source)
    {
        var normalized = source.Trim().Replace('\\', '/');
        var fragment = normalized.IndexOf('#');
        if (fragment >= 0) normalized = normalized[..fragment];
        var selector = normalized.LastIndexOf('@');
        if (!normalized.StartsWith("git@", StringComparison.OrdinalIgnoreCase)
            && selector > normalized.LastIndexOf('/'))
        {
            normalized = normalized[..selector];
        }
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && segments.Length >= 2)
            {
                return $"github.com/{segments[0]}/{TrimGitSuffix(segments[1])}";
            }
            normalized = uri.Host + "/" + uri.AbsolutePath.Trim('/');
        }
        normalized = TrimGitSuffix(normalized.TrimEnd('/'));
        var shorthandSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return !normalized.Contains(':') && shorthandSegments.Length >= 2 && !shorthandSegments[0].Contains('.')
            ? $"github.com/{shorthandSegments[0]}/{shorthandSegments[1]}"
            : normalized;
    }

    private static string TrimGitSuffix(string value)
        => value.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? value[..^4] : value;

    private static void ValidateCredentialFreeReference(string source)
    {
        if (Uri.TryCreate(source.Trim(), UriKind.Absolute, out var uri)
            && (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)))
        {
            throw new ProviderFailure(
                "skills provider source references must not embed credentials; use the provider's existing authentication.");
        }
    }

    private PendingOperation CreatePending(
        MutationType type,
        List<string> installationIds,
        IReadOnlyList<MutationPaths> paths,
        List<string?> hashes)
    {
        var operationId = Guid.NewGuid().ToString("N");
        return new PendingOperation
        {
            OperationId = operationId,
            OperationType = type,
            AffectedInstallationIds = installationIds,
            StartingPaths = paths.SelectMany(static path => new[] { path.Canonical, path.Claude }).Append(_lock.Path).ToList(),
            StartingHashes = hashes,
            StartingPathStates = paths.SelectMany(path => new[]
            {
                PathEntryExists(path.Canonical) ? PathState.Directory : PathState.Missing,
                PathEntryExists(path.Claude) ? PathState.Junction : PathState.Missing,
            }).Append(File.Exists(_lock.Path) ? PathState.File : PathState.Missing).ToList(),
            RecoveryDirectory = Path.Combine(Path.GetDirectoryName(stateStore.FilePath)!, "recovery", operationId),
            Phase = PendingOperationPhase.Journaled,
            StartedAt = DateTimeOffset.Now,
        };
    }

    private void SavePhase(SkillyState state, PendingOperation pending, PendingOperationPhase phase)
    {
        pending.Phase = phase;
        state.PendingOperation = pending;
        stateStore.Save(state);
    }

    private void RetainCancellation(SkillyState state, PendingOperation pending)
    {
        pending.CancellationRequested = true;
        state.PendingOperation = pending;
        state.LastOperationNote = $"{SkillsCliClient.Package} mutation cancellation requested; pending recovery data retained.";
        stateStore.Save(state);
    }

    private void FailAndRestore(
        SkillyState state,
        PendingOperation pending,
        ProviderSnapshot snapshot,
        Exception exception,
        string operation,
        IReadOnlyList<ManagementRecord> startingRecords)
    {
        var restored = snapshot.Restore();
        state = stateStore.Load();
        state.Records.RemoveAll(record => pending.AffectedInstallationIds.Contains(record.InstallationId));
        state.Records.AddRange(startingRecords);
        state.PendingOperation = restored ? null : pending;
        state.LastOperationNote = restored
            ? $"{operation} failed and prior provider/content state was restored: {exception.Message}"
            : $"{operation} failed and restoration could not be proven. Recovery Required: {exception.Message}";
        if (!restored)
        {
            stateStore.EnterRecoveryRequired(state.LastOperationNote);
            throw new ProviderFailure(state.LastOperationNote);
        }
        stateStore.Save(state);
        snapshot.Cleanup();
        throw new ProviderFailure($"{operation} failed; prior state was safely restored. {exception.Message}");
    }

    private void VerifyPersisted(IEnumerable<string> installationIds)
    {
        var ids = installationIds.ToHashSet(StringComparer.Ordinal);
        var persisted = stateStore.Load();
        if (persisted.PendingOperation is not null)
        {
            throw new ProviderFailure("Durable state retained a pending operation after provider reconciliation.");
        }
        foreach (var record in persisted.Records.Where(record => ids.Contains(record.InstallationId)))
        {
            VerifyManagedTopology(record);
            var name = record.Provenance.ProviderSkillName ?? Path.GetFileName(record.CanonicalPath);
            var evidence = FindLockEntry(_lock.Read(), name, Path.GetFileName(record.CanonicalPath));
            if (!string.Equals(record.ProviderEvidence, evidence.Evidence, StringComparison.Ordinal)
                || !string.Equals(record.InstalledRevision, evidence.SkillFolderHash, StringComparison.Ordinal))
            {
                throw new ProviderFailure("Durable Provenance does not match reconciled provider lock evidence.");
            }
        }
        if (ids.Count > 0 && persisted.Records.Count(record => ids.Contains(record.InstallationId)) != ids.Count)
        {
            throw new ProviderFailure("Durable state did not retain every verified provider installation.");
        }
    }

    private string ReadOnlyFingerprint()
    {
        var canonical = HarnessRoot.Create(RootKind.CanonicalAgents, home).FullPath;
        var claude = HarnessRoot.Create(RootKind.ClaudeSkills, home).FullPath;
        var lockHash = File.Exists(_lock.Path) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_lock.Path))) : "missing";
        return FingerprintRoot(canonical) + "|" + FingerprintRoot(claude) + "|" + lockHash;
    }

    private static string FingerprintRoot(string root)
    {
        if (!Directory.Exists(root)) return "missing";
        return string.Join('|', Directory.EnumerateDirectories(root).OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                var info = new DirectoryInfo(path);
                if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return info.Name + ":" + PayloadHasher.HashFolder(path);
                }
                var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? "broken";
                return info.Name + ":link:" + target;
            }));
    }

    private static IReadOnlyDictionary<string, string?> IsolatedEnvironment(string root)
        => new Dictionary<string, string?>
        {
            ["USERPROFILE"] = root,
            ["HOME"] = root,
            ["XDG_STATE_HOME"] = Path.Combine(root, "state"),
            ["XDG_CONFIG_HOME"] = Path.Combine(root, "config"),
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(root, ".claude"),
            ["CODEX_HOME"] = Path.Combine(root, ".codex"),
        };

    private static ManagementRecord CloneRecord(ManagementRecord record)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(record);
        return System.Text.Json.JsonSerializer.Deserialize<ManagementRecord>(json)!;
    }

    private static string ResolveLockPath(string userHome)
        => SkillsCliLock.ResolvePath(userHome);

    private static bool PathsEqual(string? left, string right)
        => left is not null && string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool PathEntryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void DeleteDirectorySafe(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        {
            Directory.Delete(path, recursive: false);
            return;
        }
        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.TopDirectoryOnly))
        {
            if (Directory.Exists(entry))
            {
                DeleteDirectorySafe(entry);
            }
            else
            {
                File.Delete(entry);
            }
        }
        Directory.Delete(path, recursive: false);
    }

    private ProviderResult<T> Wrap<T>(Func<T> operation, string success)
    {
        try
        {
            return ProviderResult<T>.Success(operation(), success);
        }
        catch (Exception exception)
        {
            return ProviderResult<T>.Failure(exception.Message);
        }
    }

    private sealed record MutationPaths(string Canonical, string Claude);

    private sealed record ReplacementAcquisition(SkillsCliLockEntry Evidence, string PayloadHash, IReadOnlyList<PreviewFile>? Files = null);

    private sealed record SnapshotPath(
        string Canonical,
        string Claude,
        string CanonicalSnapshot,
        bool CanonicalExisted,
        bool ClaudeExisted);

    private sealed class ProviderSnapshot(
        string root,
        string lockPath,
        bool lockExisted,
        IReadOnlyList<SnapshotPath> paths,
        RollingLog log)
    {
        public static ProviderSnapshot Open(
            string root,
            string lockPath,
            bool lockExisted,
            IReadOnlyList<MutationPaths> mutationPaths,
            IReadOnlyList<PathState> states,
            RollingLog log)
        {
            var snapshots = mutationPaths.Select((path, index) => new SnapshotPath(
                path.Canonical,
                path.Claude,
                Path.Combine(root, $"canonical-{index}"),
                states.ElementAtOrDefault(index * 2) == PathState.Directory,
                states.ElementAtOrDefault(index * 2 + 1) == PathState.Junction)).ToList();
            return new ProviderSnapshot(root, lockPath, lockExisted, snapshots, log);
        }

        public static ProviderSnapshot Create(
            string root,
            string lockPath,
            IReadOnlyList<MutationPaths> mutationPaths,
            RollingLog log)
        {
            Directory.CreateDirectory(root);
            var snapshots = new List<SnapshotPath>();
            for (var index = 0; index < mutationPaths.Count; index++)
            {
                var path = mutationPaths[index];
                var canonicalExisted = Directory.Exists(path.Canonical);
                var claudeExisted = PathEntryExists(path.Claude);
                var canonicalSnapshot = Path.Combine(root, $"canonical-{index}");
                if (canonicalExisted)
                {
                    CopyDirectory(path.Canonical, canonicalSnapshot);
                }
                snapshots.Add(new SnapshotPath(path.Canonical, path.Claude, canonicalSnapshot, canonicalExisted, claudeExisted));
            }
            var lockExisted = File.Exists(lockPath);
            if (lockExisted)
            {
                File.Copy(lockPath, Path.Combine(root, "provider-lock.json"), overwrite: true);
            }
            return new ProviderSnapshot(root, lockPath, lockExisted, snapshots, log);
        }

        public bool Restore()
        {
            try
            {
                foreach (var path in paths)
                {
                    if (PathEntryExists(path.Claude))
                    {
                        Directory.Delete(path.Claude, recursive: !File.GetAttributes(path.Claude).HasFlag(FileAttributes.ReparsePoint));
                    }
                    if (Directory.Exists(path.Canonical))
                    {
                        Directory.Delete(path.Canonical, recursive: true);
                    }
                    if (path.CanonicalExisted)
                    {
                        CopyDirectory(path.CanonicalSnapshot, path.Canonical);
                    }
                    if (path.ClaudeExisted)
                    {
                        Junction.Create(path.Claude, path.Canonical);
                    }
                }

                if (File.Exists(lockPath))
                {
                    File.Delete(lockPath);
                }
                if (lockExisted)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
                    File.Copy(Path.Combine(root, "provider-lock.json"), lockPath, overwrite: true);
                }
                var contentRestored = paths.All(path => path.CanonicalExisted
                    ? Directory.Exists(path.Canonical)
                      && string.Equals(
                          PayloadHasher.HashFolder(path.Canonical),
                          PayloadHasher.HashFolder(path.CanonicalSnapshot),
                          StringComparison.OrdinalIgnoreCase)
                      && (!path.ClaudeExisted || Junction.IsJunctionTo(path.Claude, path.Canonical))
                    : !PathEntryExists(path.Canonical) && !PathEntryExists(path.Claude));
                var lockRestored = lockExisted
                    ? File.Exists(lockPath) && File.ReadAllBytes(lockPath).SequenceEqual(File.ReadAllBytes(Path.Combine(root, "provider-lock.json")))
                    : !File.Exists(lockPath);
                return contentRestored && lockRestored;
            }
            catch (Exception exception)
            {
                log.Error("Provider mutation restoration failed.", exception);
                return false;
            }
        }

        public void Cleanup()
        {
            try
            {
                DeleteDirectorySafe(root);
                var parent = Path.GetDirectoryName(root);
                if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                {
                    Directory.Delete(parent);
                }
            }
            catch (Exception exception)
            {
                log.Error("Verified provider recovery data could not be removed.", exception);
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new ProviderFailure($"Provider snapshot refused nested reparse point '{directory}'.");
                }
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
            }
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new ProviderFailure($"Provider snapshot refused file reparse point '{file}'.");
                }
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: false);
            }
        }

    }
}
