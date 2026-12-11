using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using Skilly.Infrastructure;
using Skilly.Providers;
using Skilly.Providers.Apm;
using Skilly.Providers.SkillsCli;
using Skilly.Skills;
using Skilly.State;

namespace Skilly.App.Tests;

[Collection(PackagedAppCollection.Name)]
public sealed class PackagedGitHubWorkflowTests(PackagedAppFixture fixture)
{
    public PackagedAppFixture Fixture { get; } = fixture;

    [InteractiveUiFact]
    public async Task Workbench_installs_previews_cancels_and_updates_GitHub_Skill_with_persisted_history()
    {
        using var source = new GitHubProviderFixture();
        using var profile = new IsolatedProfile();
        var workingDirectory = Path.Combine(profile.Root, "unchanged-project");
        var tools = Path.Combine(profile.Root, "tools");
        Directory.CreateDirectory(workingDirectory);
        Directory.CreateDirectory(tools);
        CopyFakeGh(tools);
        var invocations = Path.Combine(profile.Root, "gh-invocations.jsonl");
        var environment = new Dictionary<string, string?>
        {
            ["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_GH_FIXTURE_ROOT"] = source.FixtureRoot,
            ["FAKE_GH_STATE_PATH"] = profile.StateFilePath,
            ["FAKE_GH_INVOCATIONS"] = invocations,
        };

        using var app = SkillyInstance.Start(Fixture.ExePath, profile, workingDirectory, environment);
        var main = AutomationElement.FromHandle(app.WaitForMainWindow(TimeSpan.FromMinutes(2)));
        try
        {
            var status = Find(main, "Skilly.StatusMessage");
            WaitUntil(
                () => status.Current.Name.Contains("Checked 0 managed Skill(s)", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30),
                "Launch update Check did not finish before source inspection.");
            SetValue(Find(main, "Skilly.SourceReference"), source.Reference.Original);
            var inspect = Find(main, "Skilly.InspectSource");
            var invoke = Task.Run(() => ((InvokePattern)inspect.GetCurrentPattern(InvokePattern.Pattern)).Invoke());

            var inspector = WaitForWindow(
                app.Process.Id,
                ["Source inspector", "Inspect Skill Library"],
                TimeSpan.FromSeconds(30),
                () => $"Invoke completed={invoke.IsCompleted}. " + status.Current.Name + " Windows: " + string.Join(", ", AutomationElement.RootElement
                    .FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, app.Process.Id))
                    .Cast<AutomationElement>().Select(element => $"'{element.Current.Name}'")) + (File.Exists(invocations)
                    ? " Fake gh invocations: " + File.ReadAllText(invocations)
                    : " Fake gh was not invoked.") + " Logs: " + ReadLogs(profile.LogsDirectory));
            Assert.False(invoke.IsFaulted, invoke.Exception?.ToString());
            SetValue(Find(inspector, "Skilly.ExactSelection"), "Alpha Display");
            ((InvokePattern)Find(inspector, "Skilly.SelectExact").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            var install = Find(inspector, "Skilly.InstallSelected");
            WaitUntil(() => install.Current.IsEnabled, TimeSpan.FromSeconds(10), "Install selected did not become available.");
            ((InvokePattern)install.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            var sourceStatus = Find(inspector, "Skilly.SourceStatus");
            WaitUntil(
                () => !IsWindowAvailable(inspector)
                      || sourceStatus.Current.Name.Contains("Installation failed", StringComparison.Ordinal),
                TimeSpan.FromMinutes(2),
                "Source inspector did not finish installation.",
                () => IsWindowAvailable(inspector)
                    ? sourceStatus.Current.Name + "\n" + ReadLogs(profile.LogsDirectory)
                    : "Inspector closed.");
            if (IsWindowAvailable(inspector))
            {
                Assert.Fail($"Source inspector retained a failed installation: {sourceStatus.Current.Name}\n{ReadLogs(profile.LogsDirectory)}");
            }

            var canonical = Path.Combine(profile.Home, ".agents", "skills", "alpha");
            var claude = Path.Combine(profile.Home, ".claude", "skills", "alpha");
            Assert.True(File.Exists(Path.Combine(canonical, "scripts", "run.ps1")));
            Assert.True(Junction.IsJunctionTo(claude, canonical));
            var state = JsonSerializer.Deserialize<SkillyState>(File.ReadAllText(profile.StateFilePath), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            })!;
            var record = Assert.Single(state.Records);
            Assert.Equal("github", record.Provenance.SourceProvider);
            Assert.Equal(GitHubProviderFixture.CommitSha, record.InstalledRevision);
            Assert.Equal(PayloadHasher.HashFolder(canonical), record.InstalledPayloadHash);
            Assert.Null(state.PendingOperation);
            Assert.False(Directory.Exists(Path.Combine(profile.SkillyRoot, "recovery")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(workingDirectory));

            var skillList = Find(main, "Skilly.SkillList");
            WaitUntil(
                () => skillList.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                    .Any(element => string.Equals(element.Current.Name, "alpha", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(20),
                "Installed Skill did not appear in the Workbench inventory.");
            Assert.Contains("Installed 1 Skill(s)", status.Current.Name);

            File.AppendAllText(Path.Combine(source.FixtureRoot, "files", "skills", "alpha", "SKILL.md"), "\nReviewed in the packaged app.\n");
            source.SetCommit(GitHubProviderFixture.LaterCommitSha);
            ((InvokePattern)Find(main, "Skilly.RefreshChecks").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            var update = Find(main, "Skilly.UpdateAll");
            WaitUntil(() => update.Current.IsEnabled, TimeSpan.FromSeconds(30), "Update all remained unavailable after refresh.");
            var oldHash = PayloadHasher.HashFolder(canonical);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var updating = Task.Run(() => ((InvokePattern)update.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
                var preview = WaitForWindow(app.Process.Id, ["Review updates"], TimeSpan.FromSeconds(30),
                    () => status.Current.Name + ReadLogs(profile.LogsDirectory));
                var diff = Find(preview, "Skilly.PreviewDiff");
                Assert.Contains("Reviewed in the packaged app.", ((ValuePattern)diff.GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
                Assert.Equal(oldHash, PayloadHasher.HashFolder(canonical));
                if (attempt == 0)
                {
                    var cancel = preview.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                        .Cast<AutomationElement>().Single(element => element.Current.Name == "Cancel");
                    ((InvokePattern)cancel.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    await updating.WaitAsync(TimeSpan.FromSeconds(10));
                    WaitUntil(() => update.Current.IsEnabled && status.Current.Name.Contains("cancelled"), TimeSpan.FromSeconds(10), "Preview cancellation did not finish.");
                    Assert.Equal(oldHash, PayloadHasher.HashFolder(canonical));
                }
                else
                {
                    ((InvokePattern)Find(preview, "Skilly.ApplyReviewedUpdates").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    await updating.WaitAsync(TimeSpan.FromSeconds(10));
                    WaitUntil(() => status.Current.Name.Contains("Updated 1/1 Skills"), TimeSpan.FromSeconds(40), "Reviewed update did not complete.",
                        () => status.Current.Name + ReadLogs(profile.LogsDirectory));
                    Assert.NotEqual(oldHash, PayloadHasher.HashFolder(canonical));
                    var history = new OperationHistoryStore(Path.Combine(profile.SkillyRoot, "operation-history.json")).Load();
                    Assert.Equal(2, history.Count);
                    Assert.Equal("Updated", history[0].Status);
                    Assert.Equal("Not run", history[1].Status);
                    Assert.Contains(GitHubProviderFixture.LaterCommitSha, history[0].Detail);
                }
            }
        }
        finally
        {
            app.CloseMainWindowAndWait();
        }
    }

    [InteractiveUiFact]
    public async Task Workbench_library_refresh_offers_new_Skills_when_installed_content_is_current()
    {
        using var source = new GitHubProviderFixture();
        source.SetBranch("feature/windows");
        Assert.True(Skilly.Providers.GitHub.GitHubSourceReference.TryParse(
            "https://github.com/acme/library/tree/feature/windows/skills", out var reference, out _));
        var inspection = source.Provider.Inspect(reference).ValueOrThrow();
        source.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var original = Assert.Single(source.StateStore.Load().Records);
        var originalContent = PayloadHasher.HashFolder(original.CanonicalPath);
        source.AddSourceSkill("skills/gamma", "Gamma Display");
        source.SetCommit(GitHubProviderFixture.LaterCommitSha);

        using var profile = PreparePackagedState(source.StatePath);
        var tools = Path.Combine(profile.Root, "tools");
        Directory.CreateDirectory(tools);
        CopyFakeGh(tools);
        using var app = SkillyInstance.Start(Fixture.ExePath, profile, profile.Root, new Dictionary<string, string?>
        {
            ["USERPROFILE"] = source.Home,
            ["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_GH_FIXTURE_ROOT"] = source.FixtureRoot,
            ["FAKE_GH_STATE_PATH"] = profile.StateFilePath,
        });
        var main = AutomationElement.FromHandle(app.WaitForMainWindow(TimeSpan.FromMinutes(2)));
        try
        {
            var status = Find(main, "Skilly.StatusMessage");
            WaitUntil(() => status.Current.Name.Contains("Checked 1 managed Skill(s)"), TimeSpan.FromSeconds(30),
                "Startup checks did not finish.", () => status.Current.Name + ReadLogs(profile.LogsDirectory));
            Assert.False(Find(main, "Skilly.UpdateAll").Current.IsEnabled);
            // The library action must use its own recorded source, not the source-entry field.
            SetValue(Find(main, "Skilly.SourceReference"), "https://github.com/unrelated/other");
            // Group by Library is on by default; only toggle if a saved state ever turns it off.
            var groupToggle = (TogglePattern)Find(main, "Skilly.GroupByLibrary").GetCurrentPattern(TogglePattern.Pattern);
            if (groupToggle.Current.ToggleState != ToggleState.On) groupToggle.Toggle();

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var refresh = Find(main, "Skilly.UpdateLibrary");
                Assert.True(refresh.Current.IsEnabled);
                var invoking = Task.Run(() => ((InvokePattern)refresh.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
                var picker = WaitForWindow(app.Process.Id, ["Source inspector", "Inspect Skill Library"], TimeSpan.FromSeconds(30),
                    () => status.Current.Name + ReadLogs(profile.LogsDirectory));
                var list = Find(picker, "Skilly.SourceSkills");
                var checkboxes = list.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox)).Cast<AutomationElement>().ToList();
                Assert.Equal(3, checkboxes.Count);
                Assert.Single(checkboxes, checkbox => !checkbox.Current.IsEnabled);
                SetValue(Find(picker, "Skilly.ExactSelection"), "Gamma Display");
                ((InvokePattern)Find(picker, "Skilly.SelectExact").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                Assert.True(Find(picker, "Skilly.InstallSelected").Current.IsEnabled);
                if (attempt == 0)
                {
                    ((InvokePattern)Find(picker, "Skilly.CloseInspector").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    await invoking.WaitAsync(TimeSpan.FromSeconds(10));
                    WaitUntil(() => Find(main, "Skilly.UpdateLibrary").Current.IsEnabled, TimeSpan.FromSeconds(10),
                        "Cancelled library refresh did not finish.");
                    Assert.Single(ReadState(profile.StateFilePath).Records);
                    Assert.False(Directory.Exists(source.CanonicalPath("gamma")));
                }
                else
                {
                    ((InvokePattern)Find(picker, "Skilly.InstallSelected").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    WaitUntil(() => status.Current.Name.Contains("Installed 1 Skill(s)"), TimeSpan.FromSeconds(40),
                        "The selected new Skill was not installed.", () => ReadLogs(profile.LogsDirectory));
                    await invoking.WaitAsync(TimeSpan.FromSeconds(10));
                    var state = ReadState(profile.StateFilePath);
                    Assert.Equal(2, state.Records.Count);
                    var added = state.Records.Single(record => Path.GetFileName(record.CanonicalPath) == "gamma");
                    Assert.Equal(GitHubProviderFixture.LaterCommitSha, added.InstalledRevision);
                    Assert.Equal("skills", added.Provenance.RequestedPath);
                    Assert.Equal("feature/windows", added.Provenance.TrackingRule);
                    Assert.True(Junction.IsJunctionTo(Path.Combine(source.Home, ".claude", "skills", "gamma"), added.CanonicalPath));
                    Assert.Null(state.PendingOperation);
                    Assert.False(Directory.Exists(source.CanonicalPath("beta")));
                }
                var existing = ReadState(profile.StateFilePath).Records.Single(record => record.InstallationId == original.InstallationId);
                Assert.Equal(original.InstalledRevision, existing.InstalledRevision);
                Assert.Equal(originalContent, PayloadHasher.HashFolder(existing.CanonicalPath));
                Assert.Equal("https://github.com/unrelated/other",
                    ((ValuePattern)Find(main, "Skilly.SourceReference").GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
            }

            // Refresh must still offer additions before reviewing updates for existing Skills.
            File.AppendAllText(Path.Combine(source.FixtureRoot, "files", "skills", "alpha", "SKILL.md"), "\nUpdated library instruction.\n");
            source.AddSourceSkill("skills/delta", "Delta Display");
            source.SetCommit("fedcba9876543210fedcba9876543210fedcba98");
            ((InvokePattern)Find(main, "Skilly.RefreshChecks").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            WaitUntil(() => Find(main, "Skilly.UpdateAll").Current.IsEnabled, TimeSpan.FromSeconds(30), "Library update check did not finish.");
            var updating = Task.Run(() => ((InvokePattern)Find(main, "Skilly.UpdateLibrary").GetCurrentPattern(InvokePattern.Pattern)).Invoke());
            var additions = WaitForWindow(app.Process.Id, ["Source inspector", "Inspect Skill Library"], TimeSpan.FromSeconds(30),
                () => status.Current.Name + ReadLogs(profile.LogsDirectory));
            SetValue(Find(additions, "Skilly.ExactSelection"), "Delta Display");
            ((InvokePattern)Find(additions, "Skilly.SelectExact").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            Assert.True(Find(additions, "Skilly.InstallSelected").Current.IsEnabled);
            ((InvokePattern)Find(additions, "Skilly.CloseInspector").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            var review = WaitForWindow(app.Process.Id, ["Review updates"], TimeSpan.FromSeconds(30),
                () => status.Current.Name + ReadLogs(profile.LogsDirectory));
            Assert.Contains("Updated library instruction.", ((ValuePattern)Find(review, "Skilly.PreviewDiff").GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
            ((InvokePattern)Find(review, "Skilly.ApplyReviewedUpdates").GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await updating.WaitAsync(TimeSpan.FromSeconds(10));
            WaitUntil(() => status.Current.Name.Contains("Updated 1/1 Skills"), TimeSpan.FromSeconds(40), "Library update did not finish.");
            Assert.NotEqual(originalContent, PayloadHasher.HashFolder(original.CanonicalPath));
            Assert.False(Directory.Exists(source.CanonicalPath("delta")));
            Assert.Equal(2, ReadState(profile.StateFilePath).Records.Count);
        }
        finally
        {
            app.CloseMainWindowAndWait();
        }
    }

    private static SkillyState ReadState(string path)
        => JsonSerializer.Deserialize<SkillyState>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [InteractiveUiFact]
    public async Task Workbench_Managed_Reinstall_confirmation_shows_exact_path_and_revision_and_cancel_preserves_local_content()
        => await AssertGitHubReplacementConfirmation(malformedApi: false);

    [InteractiveUiFact]
    public async Task Workbench_Replace_install_recovers_from_malformed_API_JSON_and_cancel_preserves_local_content()
        => await AssertGitHubReplacementConfirmation(malformedApi: true);

    private async Task AssertGitHubReplacementConfirmation(bool malformedApi)
    {
        using var source = new GitHubProviderFixture();
        if (malformedApi) source.UseGitTreeIdentities();
        var inspection = source.Provider.Inspect(source.Reference).ValueOrThrow();
        source.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(source.StateStore.Load().Records);
        var localOnly = Path.Combine(record.CanonicalPath, "local-only.txt");
        File.WriteAllText(localOnly, "confirmed content must remain after cancel");

        using var profile = new IsolatedProfile();
        Directory.CreateDirectory(Path.GetDirectoryName(profile.StateFilePath)!);
        File.Copy(source.StatePath, profile.StateFilePath);
        var workingDirectory = Path.Combine(profile.Root, "unchanged-project");
        var tools = Path.Combine(profile.Root, "tools");
        Directory.CreateDirectory(workingDirectory);
        Directory.CreateDirectory(tools);
        CopyFakeGh(tools);
        if (malformedApi) CopyFakeOutput("FakeGit", "net10.0", tools, "git.exe");
        var environment = new Dictionary<string, string?>
        {
            ["USERPROFILE"] = source.Home,
            ["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_GH_FIXTURE_ROOT"] = source.FixtureRoot,
            ["FAKE_GH_STATE_PATH"] = profile.StateFilePath,
            ["FAKE_GH_INVOCATIONS"] = Path.Combine(profile.Root, "gh-invocations.jsonl"),
            ["FAKE_GH_MALFORMED_JSON_PATTERN"] = malformedApi ? "repos/" : null,
            ["FAKE_GH_REAL_TREE_IDENTITIES"] = malformedApi ? "1" : null,
        };

        using var app = SkillyInstance.Start(Fixture.ExePath, profile, workingDirectory, environment);
        var main = AutomationElement.FromHandle(app.WaitForMainWindow(TimeSpan.FromMinutes(2)));
        try
        {
            var status = Find(main, "Skilly.StatusMessage");
            WaitUntil(
                () => status.Current.Name.Contains("Checked 1 managed Skill(s)", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30),
                "Launch update Check did not finish before Managed Reinstall confirmation.");
            var list = Find(main, "Skilly.SkillList");
            AutomationElement? alpha = null;
            WaitUntil(() =>
            {
                alpha = list.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                    .FirstOrDefault(element => element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _)
                                               && element.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                                                   .Any(child => string.Equals(child.Current.Name, "alpha", StringComparison.Ordinal)));
                return alpha is not null;
            }, TimeSpan.FromSeconds(30), "Locally modified managed Skill did not appear in inventory.",
                () => string.Join(", ", list.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                    .Select(static element => $"{element.Current.ControlType.ProgrammaticName}='{element.Current.Name}'")));
            ((SelectionItemPattern)alpha!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            var reinstall = Find(main, "Skilly.ManagedReinstall");
            WaitUntil(() => reinstall.Current.IsEnabled, TimeSpan.FromSeconds(10), "Managed Reinstall did not become available.");
            var invoke = Task.Run(() => ((InvokePattern)reinstall.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
            var confirmation = WaitForWindow(
                app.Process.Id,
                ["Review replacement installation"],
                TimeSpan.FromSeconds(30),
                () => $"Invoke completed={invoke.IsCompleted}; fault={invoke.Exception}; status={status.Current.Name}; logs={ReadLogs(profile.LogsDirectory)}");
            var confirmationText = string.Join("\n", confirmation.FindAll(TreeScope.Descendants, Condition.TrueCondition)
                .Cast<AutomationElement>().Select(static element => element.Current.Name));

            Assert.Contains(record.CanonicalPath, confirmationText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(record.InstalledRevision, confirmationText, StringComparison.Ordinal);
            var cancel = confirmation.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Single(element => string.Equals(element.Current.Name, "Cancel", StringComparison.Ordinal));
            ((InvokePattern)cancel.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await invoke.WaitAsync(TimeSpan.FromSeconds(10));
            WaitUntil(() => status.Current.Name.Contains("cancelled", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(10), "Cancellation was not announced in the persistent status area.");
            Assert.Equal("confirmed content must remain after cancel", File.ReadAllText(localOnly));
            Assert.Empty(Directory.EnumerateFileSystemEntries(workingDirectory));
        }
        finally
        {
            app.CloseMainWindowAndWait();
        }
    }

    [InteractiveUiFact]
    public async Task Workbench_routes_skills_provider_Managed_Reinstall_to_exact_confirmation_without_mutating_on_cancel()
    {
        using var source = new SkillsCliProviderFixture();
        var inspection = source.Provider.Inspect(SkillsCliProviderFixture.Source).ValueOrThrow();
        source.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(source.StateStore.Load().Records);
        var localOnly = Path.Combine(record.CanonicalPath, "local-only.txt");
        File.WriteAllText(localOnly, "skills content preserved after cancel");
        var plan = source.Provider.PlanManagedReinstall(record).ValueOrThrow();
        using var profile = PreparePackagedState(source.StatePath);
        var tools = Path.Combine(profile.Root, "tools");
        Directory.CreateDirectory(tools);
        PrepareFakeSkillsTools(tools);
        var environment = new Dictionary<string, string?>
        {
            ["USERPROFILE"] = source.Home,
            ["HOME"] = source.Home,
            ["XDG_STATE_HOME"] = Path.Combine(source.Root, "provider-state"),
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(source.Home, ".claude"),
            ["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_SKILLS_SOURCE_ROOT"] = source.SourceRoot,
            ["FAKE_SKILLS_INVOCATIONS"] = source.InvocationsPath,
        };

        await AssertPackagedManagedReinstallConfirmation(
            profile,
            environment,
            record,
            plan,
            localOnly,
            "skills content preserved after cancel");
    }

    [InteractiveUiFact]
    public async Task Workbench_routes_APM_Managed_Reinstall_to_exact_confirmation_without_mutating_on_cancel()
    {
        using var source = new ApmProviderFixture();
        var inspection = source.Provider.Inspect(ApmProviderFixture.Source).ValueOrThrow();
        source.Provider.Install(inspection, [inspection.Skills[0]]).ValueOrThrow();
        var record = Assert.Single(source.StateStore.Load().Records);
        var localOnly = Path.Combine(record.CanonicalPath, "local-only.txt");
        File.WriteAllText(localOnly, "APM content preserved after cancel");
        var plan = source.Provider.PlanManagedReinstall(record).ValueOrThrow();
        using var profile = PreparePackagedState(source.StatePath);
        var tools = Path.Combine(profile.Root, "tools");
        Directory.CreateDirectory(tools);
        CopyFakeOutput("FakeApm", "net10.0-windows", tools, "apm.exe");
        var environment = new Dictionary<string, string?>
        {
            ["USERPROFILE"] = source.Home,
            ["HOME"] = source.Home,
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(source.Home, ".claude"),
            ["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_APM_SOURCE_ROOT"] = source.SourceRoot,
            ["FAKE_APM_SOURCE"] = ApmProviderFixture.Source,
            ["FAKE_APM_INVOCATIONS"] = source.InvocationsPath,
            ["APM_PROGRESS"] = "never",
        };

        await AssertPackagedManagedReinstallConfirmation(
            profile,
            environment,
            record,
            plan,
            localOnly,
            "APM content preserved after cancel");
    }

    private async Task AssertPackagedManagedReinstallConfirmation(
        IsolatedProfile profile,
        IReadOnlyDictionary<string, string?> environment,
        ManagementRecord record,
        IManagedReinstallPlan plan,
        string localFile,
        string expectedContent)
    {
        var workingDirectory = Path.Combine(profile.Root, "unchanged-project");
        Directory.CreateDirectory(workingDirectory);
        using var app = SkillyInstance.Start(Fixture.ExePath, profile, workingDirectory, environment);
        var main = AutomationElement.FromHandle(app.WaitForMainWindow(TimeSpan.FromMinutes(2)));
        try
        {
            var status = Find(main, "Skilly.StatusMessage");
            WaitUntil(
                () => status.Current.Name.Contains("Checked 1 managed Skill(s)", StringComparison.Ordinal),
                TimeSpan.FromMinutes(1),
                "Launch Check did not finish before provider Managed Reinstall confirmation.");
            var list = Find(main, "Skilly.SkillList");
            AutomationElement? row = null;
            WaitUntil(() =>
            {
                row = list.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                    .FirstOrDefault(element => element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _)
                                               && element.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                                                   .Any(child => string.Equals(child.Current.Name, Path.GetFileName(record.CanonicalPath), StringComparison.Ordinal)));
                return row is not null;
            }, TimeSpan.FromSeconds(30), "Managed provider Skill did not appear in packaged inventory.");
            ((SelectionItemPattern)row!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            var reinstall = Find(main, "Skilly.ManagedReinstall");
            WaitUntil(() => reinstall.Current.IsEnabled, TimeSpan.FromSeconds(10), "Provider Managed Reinstall did not become available.");
            var invoke = Task.Run(() => ((InvokePattern)reinstall.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
            var confirmation = WaitForWindow(
                app.Process.Id,
                ["Review replacement installation"],
                TimeSpan.FromMinutes(1),
                () => $"Invoke completed={invoke.IsCompleted}; status={status.Current.Name}; logs={ReadLogs(profile.LogsDirectory)}");
            var confirmationText = string.Join("\n", confirmation.FindAll(TreeScope.Descendants, Condition.TrueCondition)
                .Cast<AutomationElement>().Select(static element => element.Current.Name));
            Assert.Contains(record.CanonicalPath, confirmationText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(plan.Revision, confirmationText, StringComparison.Ordinal);
            var cancel = confirmation.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Single(element => string.Equals(element.Current.Name, "Cancel", StringComparison.Ordinal));
            ((InvokePattern)cancel.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await invoke.WaitAsync(TimeSpan.FromSeconds(10));
            WaitUntil(() => status.Current.Name.Contains("cancelled", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(10), "Provider Managed Reinstall cancellation was not announced.");
            Assert.Equal(expectedContent, File.ReadAllText(localFile));
            Assert.Empty(Directory.EnumerateFileSystemEntries(workingDirectory));
        }
        finally
        {
            app.CloseMainWindowAndWait();
        }
    }

    private static IsolatedProfile PreparePackagedState(string sourceState)
    {
        var profile = new IsolatedProfile();
        Directory.CreateDirectory(Path.GetDirectoryName(profile.StateFilePath)!);
        File.Copy(sourceState, profile.StateFilePath);
        return profile;
    }

    private static void PrepareFakeSkillsTools(string tools)
    {
        CopyFakeOutput("FakeSkills", "net10.0-windows", tools, "FakeSkills.exe");
        File.WriteAllText(Path.Combine(tools, "npm.cmd"), string.Empty);
        File.WriteAllText(Path.Combine(tools, "npx.cmd"), string.Empty);
        var npmBin = Path.Combine(tools, "node_modules", "npm", "bin");
        Directory.CreateDirectory(npmBin);
        File.WriteAllText(Path.Combine(npmBin, "npm-cli.js"), "console.log('12.0.2');");
        File.WriteAllText(
            Path.Combine(npmBin, "npx-cli.js"),
            "const {spawnSync}=require('child_process');const path=require('path');const r=spawnSync(path.join(__dirname,'..','..','..','FakeSkills.exe'),process.argv.slice(2),{stdio:'inherit'});process.exit(r.status??1);");
    }

    private static void CopyFakeOutput(string project, string targetFramework, string tools, string executableName)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var source = Path.Combine(PackagedAppFixture.FindRepoRoot(), "tests", project, "bin", configuration, targetFramework);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(tools, Path.GetFileName(file)), overwrite: true);
        }
        File.Copy(Path.Combine(source, project + ".exe"), Path.Combine(tools, executableName), overwrite: true);
    }

    internal static void CopyFakeGh(string tools)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var source = Path.Combine(
            PackagedAppFixture.FindRepoRoot(), "tests", "FakeGh", "bin", configuration, "net10.0");
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(tools, Path.GetFileName(file)));
        }
        File.Copy(Path.Combine(source, "FakeGh.exe"), Path.Combine(tools, "gh.exe"));
    }

    private static AutomationElement Find(AutomationElement root, string automationId)
        => root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
           ?? throw new InvalidOperationException($"Automation element '{automationId}' was not found.");

    private static void SetValue(AutomationElement element, string value)
        => ((ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);

    private static string ReadLogs(string directory)
        => Directory.Exists(directory)
            ? string.Join("\n", Directory.EnumerateFiles(directory).Select(path =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }))
            : "(none)";

    private static AutomationElement WaitForWindow(
        int processId,
        IReadOnlyList<string> names,
        TimeSpan timeout,
        Func<string> diagnostic)
    {
        AutomationElement? found = null;
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var processCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
            found = AutomationElement.RootElement.FindAll(TreeScope.Descendants, processCondition)
                .Cast<AutomationElement>()
                .FirstOrDefault(element => element.Current.ControlType == ControlType.Window
                                           && names.Contains(element.Current.Name, StringComparer.Ordinal));
            if (found is not null) return found;
            Thread.Sleep(200);
        }
        throw new Xunit.Sdk.XunitException(
            $"Window '{string.Join("' or '", names)}' was not found. Last status: {diagnostic()}");
    }

    private static bool IsWindowAvailable(AutomationElement window)
    {
        try
        {
            var processId = window.Current.ProcessId;
            var candidates = AutomationElement.RootElement.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
            return candidates.Cast<AutomationElement>().Any(candidate =>
                candidate.Current.ControlType == ControlType.Window && Automation.Compare(candidate, window));
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout, string failure, Func<string>? diagnostic = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            Thread.Sleep(200);
        }
        Assert.Fail(failure + (diagnostic is null ? string.Empty : " " + diagnostic()));
    }
}
