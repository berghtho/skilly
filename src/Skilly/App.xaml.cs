using System.Reflection;
using System.Windows;
using System.Threading;
using Skilly.Infrastructure;
using Skilly.Providers.GitHub;
using Skilly.Providers.SkillsCli;
using Skilly.Providers;
using Skilly.Skills;
using Skilly.State;
using Skilly.Providers.Apm;
using Skilly.Headless;

namespace Skilly;

public partial class App : Application
{
    private readonly CancellationTokenSource _shutdown = new();
    private SingleInstanceGuard? _guard;
    private RollingLog? _log;
    private MainWindow? _mainWindow;
    private Thread? _focusWatcher;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        var headless = e.Args.Any(static arg => string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase));
        if (headless)
        {
            // No window: stay alive until the headless run calls Shutdown with its exit code.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        SkillyPaths.EnsureApplicationDirectories();
        _log = new RollingLog(SkillyPaths.LogsDirectory);

        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        _log.Info($"Skilly {version} starting. Exe: {Environment.ProcessPath}. Cwd: {Environment.CurrentDirectory}. Root: {SkillyPaths.ApplicationRoot}.");

        var hostPackage = MsixVirtualization.DetectRedirectedApplicationRoot();
        if (hostPackage is not null)
        {
            var refusal = MsixVirtualization.DescribeRefusal(hostPackage);
            _log.Error(refusal);
            if (headless)
            {
                WriteToParentConsole(refusal);
                Shutdown(HeadlessExitCode.Fatal);
                return;
            }
            MessageBox.Show(refusal, "Skilly", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _guard = new SingleInstanceGuard();
        if (!_guard.IsPrimary && headless)
        {
            const string busy = "Skilly is already running for this user; the headless run changed nothing. Close Skilly and run it again.";
            _log.Info(busy);
            WriteToParentConsole(busy);
            Shutdown(HeadlessExitCode.AlreadyRunning);
            return;
        }

        if (!_guard.IsPrimary)
        {
            var signaled = SingleInstanceGuard.TrySignalFocus();
            _log.Info($"Existing instance already running for this user; focus signal sent={signaled}. Secondary launch exits.");
            Shutdown(0);
            return;
        }

        if (!headless)
        {
            StartFocusWatcher();
        }

        var home = ResolveHome();
        var stateStore = new StateStore(_log);
        var processRunner = new ProcessRunner(_log);
        var ghClient = new GhClient(processRunner);
        var inspector = new SourceInspector(ghClient, _log);
        var installer = new GitHubInstaller(ghClient, stateStore, _log, home);
        var checker = new GitHubChecker(ghClient);
        var updater = new GitHubUpdater(checker, stateStore, _log);
        var lifecycle = new GitHubLifecycle(checker, stateStore, _log);
        var adoptionVerifier = new GitHubAdoptionVerifier(ghClient, home);
        var githubProvider = new GitHubProvider(ghClient, inspector, installer, checker, updater, lifecycle, adoptionVerifier);
        var skillsProvider = new SkillsCliProvider(new SkillsCliClient(processRunner), stateStore, _log, home);
        var apmProvider = new ApmProvider(new ApmClient(processRunner), stateStore, _log, home);
        var skillSets = new SkillSetArchive(stateStore, home);
        PendingOperation? pending = null;
        try
        {
            pending = stateStore.Load().PendingOperation;
        }
        catch (RecoveryRequiredException)
        {
            // The provider recovery path below reports the durable-state failure without resetting authority.
        }
        var recovery = pending?.OperationType == MutationType.ImportSkillSet
            ? skillSets.RecoverPendingImport()
            : skillsProvider.OwnsPendingOperation(pending)
            ? skillsProvider.RecoverPendingOperation()
            : apmProvider.OwnsPendingOperation(pending)
                ? apmProvider.RecoverPendingOperation()
                : lifecycle.RecoverPendingOperation();
        var checkRunner = new ProviderCheckRunner(githubProvider, stateStore, skillsProvider, apmProvider);
        var scanner = new InventoryScanner();
        InventorySnapshot RefreshInventory(IReadOnlyList<AdoptionEvidence>? adoptionEvidence = null)
        {
            try
            {
                return scanner.Scan(home, stateStore.Load(), adoptionEvidence);
            }
            catch (RecoveryRequiredException)
            {
                return scanner.Scan(home, new SkillyState(), adoptionEvidence);
            }
        }

        if (headless)
        {
            RunHeadless(recovery, githubProvider, skillsProvider, apmProvider, checkRunner, () => RefreshInventory());
            return;
        }

        var viewModel = new ViewModels.MainViewModel(new HiddenSkillsStore(System.IO.Path.Combine(SkillyPaths.ApplicationRoot, "hidden-skills.json")));
        viewModel.LoadInventory(RefreshInventory());
        if (recovery.Disposition == RecoveryDisposition.RecoveryRequired)
        {
            viewModel.EnterRecoveryRequired(recovery.Message);
        }

        _mainWindow = new MainWindow(_log, viewModel, githubProvider, skillsProvider, apmProvider, checkRunner, RefreshInventory, skillSets: skillSets);
        MainWindow = _mainWindow;
        _mainWindow.Show();
        _ = RefreshProviderReadiness(viewModel, githubProvider, skillsProvider, apmProvider);
        _log.Info("Primary instance ready.");
    }

    private void RunHeadless(
        RecoveryResult startupRecovery,
        GitHubProvider githubProvider,
        SkillsCliProvider skillsProvider,
        ApmProvider apmProvider,
        ProviderCheckRunner checkRunner,
        Func<InventorySnapshot> scan)
    {
        var log = _log!;
        log.Info("Headless run starting.");
        var providers = new HeadlessProviders(
            () => [githubProvider.GetReadiness(), skillsProvider.GetReadiness(), apmProvider.GetReadiness()],
            token => checkRunner.Refresh(token),
            scan,
            record => record.Provenance.SourceProvider switch
            {
                "github" => githubProvider.PreviewUpdate(record),
                "skills" => skillsProvider.PreviewUpdate(record),
                ApmClient.ProviderId => apmProvider.PreviewUpdate(record),
                _ => ProviderResult<UpdatePreview>.Failure("Unsupported update provider."),
            },
            (record, preview, token) =>
            {
                if (record.Provenance.SourceProvider == "github")
                    return githubProvider.Update(record, token, preview);
                if (record.Provenance.SourceProvider == "skills")
                {
                    var result = skillsProvider.Update(record, token, preview);
                    return result.Succeeded
                        ? ProviderResult<UpdateResult>.Success(new UpdateResult(result.Value!.InstallationId, result.Value.InstalledRevision), result.Diagnostics)
                        : ProviderResult<UpdateResult>.Failure(result.Diagnostics);
                }
                var apm = apmProvider.Update(record, token, preview);
                return apm.Succeeded
                    ? ProviderResult<UpdateResult>.Success(new UpdateResult(apm.Value!.InstallationId, apm.Value.InstalledRevision), apm.Diagnostics)
                    : ProviderResult<UpdateResult>.Failure(apm.Diagnostics);
            },
            () => startupRecovery.Disposition == RecoveryDisposition.RecoveryRequired ? startupRecovery.Message
                : githubProvider.RecoveryRequired ? githubProvider.RecoveryDiagnostic
                : skillsProvider.RecoveryRequired ? skillsProvider.RecoveryDiagnostic
                : apmProvider.RecoveryRequired ? apmProvider.RecoveryDiagnostic
                : null);
        var history = new OperationHistoryStore(System.IO.Path.Combine(SkillyPaths.ApplicationRoot, "operation-history.json"));
        var reportPath = System.IO.Path.Combine(SkillyPaths.ApplicationRoot, "headless-last-run.json");
        Task.Run(() => new HeadlessRunner(providers, log, history).Run(_shutdown.Token)).ContinueWith(task =>
        {
            var report = task.Result;
            try { HeadlessRunner.WriteReport(report, reportPath); }
            catch (Exception exception) { log.Error("Writing the headless report failed.", exception); }
            WriteToParentConsole($"{report.Summary} Report: {reportPath}");
            Dispatcher.Invoke(() => Shutdown(report.ExitCode));
        }, TaskScheduler.Default);
    }

    // Skilly is a Windows app, so it has no console of its own; reuse the caller's if there is one.
    private static void WriteToParentConsole(string message)
    {
        if (NativeConsole.AttachConsole(NativeConsole.AttachParentProcess))
        {
            Console.Out.WriteLine();
            Console.Out.WriteLine("Skilly: " + message);
            Console.Out.Flush();
        }
    }

    private static async Task RefreshProviderReadiness(
        ViewModels.MainViewModel viewModel,
        GitHubProvider githubProvider,
        SkillsCliProvider skillsProvider,
        ApmProvider apmProvider)
    {
        var githubTask = Task.Run(githubProvider.GetReadiness);
        var skillsTask = Task.Run(skillsProvider.GetReadiness);
        var apmTask = Task.Run(apmProvider.GetReadiness);
        await Task.WhenAll(githubTask, skillsTask, apmTask);
        viewModel.SetGitHubReadiness(githubTask.Result);
        viewModel.SetSkillsReadiness(skillsTask.Result);
        viewModel.SetApmReadiness(apmTask.Result);
    }

    private static string ResolveHome()
    {
        var configured = Environment.GetEnvironmentVariable("USERPROFILE");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private void StartFocusWatcher()
    {
        var guard = _guard!;
        var dispatcher = Dispatcher;
        _focusWatcher = new Thread(() =>
        {
            try
            {
                while (!_shutdown.IsCancellationRequested)
                {
                    if (guard.FocusEvent.WaitOne(500))
                    {
                        dispatcher.BeginInvoke(() =>
                        {
                            var window = _mainWindow;
                            if (window is null)
                            {
                                return;
                            }

                            if (window.WindowState == WindowState.Minimized)
                            {
                                window.WindowState = WindowState.Normal;
                            }

                            window.Show();
                            window.Activate();
                            window.Focus();
                        });
                    }
                }
            }
            catch (ThreadInterruptedException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        })
        {
            IsBackground = true,
            Name = "SkillyFocusWatcher",
        };
        _focusWatcher.Start();
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.Error("Unhandled UI exception.", e.Exception);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shutdown.Cancel();
        _focusWatcher?.Join(1000);
        _log?.Info($"Skilly exiting with code {e.ApplicationExitCode}.");
        _guard?.Dispose();
        base.OnExit(e);
    }
}
