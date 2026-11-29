using System.Diagnostics;
using System.Windows;
using System.Net.Http;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;
using media_management_app.Common;
using media_management_app.Models;
using media_management_app.Services;
using media_management_app.Services.Backup;
using media_management_app.Services.Events;
using media_management_app.Services.Gemini;
using media_management_app.Services.Gemini.Routing;
using media_management_app.Services.Symlink;
using media_management_app.Services.UiSnapshot;
using media_management_app.Migrations;
using media_management_app.ViewModels;
using media_management_app.Views;

namespace media_management_app;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\MediaManager.SingleInstance";
    // --ui-snapshots runs beside the live app (its own sandbox state), so it takes a separate mutex.
    private const string UiSnapshotMutexName = @"Local\MediaManager.UiSnapshot";

    private ServiceProvider? _serviceProvider;
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        var parsed = AppLaunchOptions.TryParse(e.Args, out var launchOptions, out var parseError);
        var snapshotRequested = e.Args.Any(arg => arg.StartsWith(AppLaunchOptions.UiSnapshotsFlag, StringComparison.OrdinalIgnoreCase));
        if (!parsed && snapshotRequested)
        {
            // Headless dev run: no modal dialog for the script to hang on.
            Shutdown(2);
            return;
        }

        _singleInstanceMutex = new Mutex(
            true,
            launchOptions.IsUiSnapshotMode ? UiSnapshotMutexName : SingleInstanceMutexName,
            out _ownsSingleInstanceMutex);
        if (!_ownsSingleInstanceMutex)
        {
            if (launchOptions.IsUiSnapshotMode)
            {
                WriteUiSnapshotError(launchOptions, "Another --ui-snapshots run is in progress.");
                Shutdown(2);
                return;
            }

            AppMessageBox.Show(
                "Media Manager is already running.",
                "Media Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        if (!parsed)
        {
            AppMessageBox.Show(
                parseError ?? "Invalid launch arguments.",
                "Media Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        if (launchOptions.IsUiSnapshotMode &&
            UiSnapshotSandbox.GetStateFolderRefusal(launchOptions.StateFolder, UiSnapshotSandbox.TryReadPointerTarget()) is { } refusal)
        {
            WriteUiSnapshotError(launchOptions, refusal);
            Shutdown(3);
            return;
        }

        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services, launchOptions);
        _serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        var settings = _serviceProvider.GetRequiredService<ISettingsService>();
        settings.Load(launchOptions.StateFolder);
        if (launchOptions.IsUiSnapshotMode)
        {
            // Saved into the sandbox (the pin is set), so Settings' reload-on-visit keeps the cut-off values.
            UiSnapshotSandbox.CutOffExternalServices(settings.Current, launchOptions.StateFolder!);
            UiSnapshotSandbox.ResetTransientUiState(settings.Current);
            settings.Save();
        }

        // Once: the search backend moves from Settings into each recipe (native-search P6 step 1).
        SearchBackendMigrator.Run(settings, _serviceProvider.GetRequiredService<IRecipeService>(), _serviceProvider.GetRequiredService<IAppLogger>());
        // Shared by the search quota pill on the Auto, News and Cart screens ({DynamicResource SearchQuota}).
        Resources["SearchQuota"] = _serviceProvider.GetRequiredService<SearchQuotaViewModel>();

        var logger = _serviceProvider.GetRequiredService<IAppLogger>();
        logger.Info($"Media Manager {AppVersionInfo.Informational} starting (pid {Environment.ProcessId}).", LogTarget.All);
        LogLaunchOptions(logger, launchOptions, settings);

        var crashLog = _serviceProvider.GetRequiredService<ICrashLogService>();
        if (!launchOptions.IsUiSnapshotMode)
        {
            crashLog.ReportUncleanShutdownIfNeeded();
        }

        crashLog.MarkAlive();
        StartCrashLoggingHooks();

        var geminiModelCatalog = _serviceProvider.GetRequiredService<IGeminiModelCatalogService>();
        geminiModelCatalog.ReloadFromDisk();
        NormalizeGeminiSettings(settings, geminiModelCatalog);

        _serviceProvider.GetRequiredService<IThemeService>().Apply(settings.Current.Ui?.Theme ?? AppTheme.Light);

        var database = _serviceProvider.GetRequiredService<IDatabaseService>();
        try
        {
            database.Initialize(settings.Current.StateFolder);
        }
        catch (DatabaseMigrationException)
        {
            Shutdown();
            return;
        }

        _serviceProvider.GetRequiredService<ILogCleanupService>().Start();
        PublishJunkCleanup.Run(AppContext.BaseDirectory, logger);
        BundleExtractionGuard.Run(logger);

        if (!launchOptions.IsUiSnapshotMode && (settings.Current.Warp?.Enabled ?? true))
        {
            // A previous session may have exited while WARP was switched to warp+doh for TMDB.
            var warpCliService = _serviceProvider.GetRequiredService<IWarpCliService>();
            _ = Task.Run(async () =>
            {
                await warpCliService.RestorePendingModeAsync();
                await warpCliService.GetOperationModeAsync(); // so network failure logs can show the mode
            });
        }

        var setupCompleted = settings.Current.Startup?.SetupCompleted == true;
        var gated = !setupCompleted;
        var startBackgroundJobs = !launchOptions.SafeTestMode && setupCompleted;
        var trayIconService = _serviceProvider.GetRequiredService<ITrayIconService>();
        var autoTrackScheduler = _serviceProvider.GetRequiredService<IAutoTrackSchedulerService>();
        autoTrackScheduler.RunCompleted += (_, result) => trayIconService.ShowAutoTrackRunCompleted(result);

        if (startBackgroundJobs)
        {
            _serviceProvider.GetRequiredService<ISymlinkCoordinatorService>().Start();
            autoTrackScheduler.Start();
            _serviceProvider.GetRequiredService<IBackupSchedulerService>().Start();
            WarmupPosterCache();
        }
        else
        {
            if (gated)
            {
                logger.Info(
                    "Setup is not completed: Auto-Track, Backup, symlink sync, and poster warmup were not started.",
                    LogTarget.All);
                if (launchOptions.EnableBackground)
                {
                    logger.Warning(
                        "Launch --enable-background is ignored because setup is not completed.",
                        LogTarget.All);
                }
            }

            if (launchOptions.SafeTestMode)
            {
                logger.Info(
                    "Safe test mode: Auto-Track, Backup, symlink sync, and poster warmup were not started. Pass --enable-background to start them.",
                    LogTarget.All);
            }
        }

        if (setupCompleted && !launchOptions.HasStateFolderOverride && settings.Current.Startup?.RunAtStartup == true)
        {
            EnsureStartupTaskRegistered(logger);
        }

        if (launchOptions.IsUiSnapshotMode)
        {
            StartUiSnapshotRun(launchOptions, logger);
            return;
        }

        _serviceProvider.GetRequiredService<IWindowsNotificationService>().Initialize();

        var showFirstRun = gated || launchOptions.ForceFirstRun;
        if (gated)
        {
            ShowFirstRunWindow(logger, launchOptions, gated: true, owner: null);
            return;
        }

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        var startup = settings.Current.Startup ?? new AppStartupSettings();
        var launchedFromToast = ToastNotificationManagerCompat.WasCurrentProcessToastActivated();

        if (startup.StartMinimized || startup.CloseToTray)
        {
            trayIconService.Initialize(mainWindow);
        }

        if (launchedFromToast)
        {
            mainWindow.ShowInTaskbar = false;
            mainWindow.Visibility = Visibility.Hidden;
            mainWindow.Show();
        }
        else if (startup.StartMinimized)
        {
            mainWindow.ShowInTaskbar = false;
            mainWindow.Visibility = Visibility.Hidden;
            mainWindow.Show();
            trayIconService.HideToTray();
        }
        else
        {
            mainWindow.Show();
        }

        if (showFirstRun)
        {
            ShowFirstRunWindow(logger, launchOptions, gated: false, owner: mainWindow);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);

        var crashLog = _serviceProvider?.GetService<ICrashLogService>();
        try
        {
            crashLog?.TraceLifetime(
                $"WPF SessionEnding. Reason={e.ReasonSessionEnding}, Cancel={e.Cancel}, ManagedThreadId={Environment.CurrentManagedThreadId}.");
        }
        catch (Exception)
        {
        }

        if (e.Cancel)
        {
            return;
        }

        // WPF calls Shutdown() after this returns, and Windows may end the process before
        // OnExit finishes. Clear the sentinel now so the next start does not report unclean.
        try
        {
            crashLog?.ClearAlive();
        }
        catch (Exception)
        {
        }

        try
        {
            crashLog?.LogLifetime("SessionEnding", $"WPF session ending: {e.ReasonSessionEnding}.");
        }
        catch (Exception)
        {
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        var crashLog = _serviceProvider?.GetService<ICrashLogService>();

        // Clear the sentinel before anything slow. On the AC-loss exits the process was torn
        // down inside OnExit, after last-exit.json was written but before session.alive was deleted.
        try
        {
            crashLog?.ClearAlive();
        }
        catch (Exception)
        {
        }

        try
        {
            crashLog?.LogLifetime(
                "CleanExit",
                "Application OnExit: WPF shutdown completed.",
                e.ApplicationExitCode);
        }
        catch (Exception)
        {
        }

        StopCrashLoggingHooks();

        try
        {
            var onDispatcher = Dispatcher.CheckAccess();
            crashLog?.TraceLifetime(
                $"OnExit caller. ExitCode={e.ApplicationExitCode}, ManagedThreadId={Environment.CurrentManagedThreadId}, OnDispatcher={onDispatcher}.{Environment.NewLine}{Environment.StackTrace}");
        }
        catch (Exception)
        {
        }

        try
        {
            _serviceProvider?.GetService<IAutoTrackSchedulerService>()?.Dispose();
            _serviceProvider?.GetService<IBackupSchedulerService>()?.Dispose();
            _serviceProvider?.GetService<ISymlinkCoordinatorService>()?.Dispose();
            _serviceProvider?.GetService<IJellyfinLibraryRefreshService>()?.Dispose();
            _serviceProvider?.GetService<ILogCleanupService>()?.Dispose();
            _serviceProvider?.GetService<ITrayIconService>()?.Dispose();
        }
        catch (Exception)
        {
        }

        _serviceProvider?.Dispose();
        if (_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }

        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void ConfigureServices(IServiceCollection services, AppLaunchOptions launchOptions)
    {
        services.AddLogging(builder => builder.AddDebug());
        services.AddSingleton(_ => Services.Net.NetworkClients.CreateShared());
        services.AddSingleton(launchOptions);

        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IAppLifecycleService, AppLifecycleService>();
        services.AddSingleton<IWindowsStartupService, WindowsStartupService>();
        services.AddSingleton<ITrayIconService, TrayIconService>();
        services.AddSingleton<IWindowsNotificationService, WindowsNotificationService>();
        services.AddSingleton<IAppLogger, AppLogger>();
        services.AddSingleton<ICrashLogService, CrashLogService>();
        services.AddSingleton<ILogCleanupService, LogCleanupService>();
        services.AddSingleton<IOperationProgressService, OperationProgressService>();
        services.AddSingleton<IDatabaseService, DatabaseService>();
        services.AddSingleton<IParserService, ParserService>();
        services.AddSingleton<IScannerService, ScannerService>();
        services.AddSingleton<ILibraryPathResolver, LibraryPathResolver>();
        services.AddSingleton<ILibraryLinkEventHub, LibraryLinkEventHub>();
        services.AddSingleton<IHardlinkService, HardlinkService>();
         services.AddSingleton<ISymlinkService, SymlinkService>();
        services.AddSingleton<ISymlinkSyncService, SymlinkSyncService>();
        services.AddSingleton<INfoWriterService, NfoWriterService>();
        services.AddSingleton<ISymlinkSubtitleCleanupService, SymlinkSubtitleCleanupService>();
        services.AddSingleton<IJellyfinClient, JellyfinClient>();
        services.AddSingleton<IJellyfinLibraryRefreshService, JellyfinLibraryRefreshService>();
        services.AddSingleton<ISymlinkCoordinatorService, SymlinkCoordinatorService>();
        services.AddSingleton<ISourceReconciliationService, SourceReconciliationService>();
        services.AddSingleton<IQbittorrentClient, QbittorrentClient>();
        services.AddSingleton<IQbittorrentSearchPluginService, QbittorrentSearchPluginService>();
        services.AddSingleton<IQbittorrentProcessRestartService, QbittorrentProcessRestartService>();
        services.AddSingleton<IWarpCliService, WarpCliService>();
        services.AddSingleton<ITmdbBlockAdvisor, TmdbBlockAdvisor>();
        services.AddSingleton<IRecipeService, RecipeService>();
        services.AddSingleton<ISearchTitleResolver, SearchTitleResolver>();
        services.AddSingleton<ISearchPlanBuilder, SearchPlanBuilder>();
        services.AddSingleton<ICandidateEvaluationService, CandidateEvaluationService>();
        services.AddSingleton<IAutomationFlowService, AutomationFlowService>();
        services.AddSingleton<IDeviceStatusService, DeviceStatusService>();
        services.AddSingleton<IDownloadFolderCatalogService, DownloadFolderCatalogService>();
        services.AddSingleton<ITorrentAddDiskAssignmentService, TorrentAddDiskAssignmentService>();
        services.AddSingleton<IConsoleWindowService, ConsoleWindowService>();
        services.AddSingleton<IJellyfinViewerService, JellyfinViewerService>();
        services.AddSingleton<IJellyfinMediaNavigationService, JellyfinMediaNavigationService>();
        services.AddSingleton<IQbittorrentViewerService, QbittorrentViewerService>();
        services.AddSingleton<ShowSearchSnapshotService>();
        services.AddSingleton<INativeSearchService, NativeSearchService>();
        services.AddSingleton<SearchQuotaViewModel>();
        services.AddSingleton(provider =>
        {
            var connectionTracker = new Services.Net.ConnectionTracker();
            return new TmdbMetadataProvider(
                provider.GetRequiredService<ISettingsService>(),
                provider.GetRequiredService<IAppLogger>(),
                Services.Net.NetworkClients.CreateTmdb(connectionTracker),
                provider.GetRequiredService<ITmdbBlockAdvisor>(),
                connectionTracker,
                provider.GetRequiredService<IWarpCliService>());
        });
        services.AddSingleton<IMetadataProvider>(provider => provider.GetRequiredService<TmdbMetadataProvider>());
        services.AddSingleton<ITmdbShowCatalogService>(provider => provider.GetRequiredService<TmdbMetadataProvider>());
        services.AddSingleton<ITmdbMovieCatalogService>(provider => provider.GetRequiredService<TmdbMetadataProvider>());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<GeminiModelAvailabilityStore>();
        services.AddSingleton<GeminiModelRouter>();
        services.AddSingleton<ITmdbExternalIdService>(provider => provider.GetRequiredService<TmdbMetadataProvider>());
        services.AddSingleton<IGeminiModelCatalogService, GeminiModelCatalogService>();
        services.AddSingleton<IGeminiApiClient, GeminiApiClient>();
        services.AddSingleton<GeminiSpecialMappingProvider>();
        services.AddSingleton<SpecialMappingCache>();
        services.AddSingleton<ISpecialMappingOrchestrator, SpecialMappingOrchestrator>();
        services.AddSingleton<IGeminiLinkConfirmationService, GeminiLinkConfirmationService>();
        services.AddSingleton<ITrackedShowService, TrackedShowService>();
        services.AddSingleton<ITrackedMovieService, TrackedMovieService>();
        services.AddSingleton<IMediaMetadataSyncService, MediaMetadataSyncService>();
        services.AddSingleton<IPosterImageService, PosterImageService>();
        services.AddSingleton<ITorrentCartService, TorrentCartService>();
        services.AddSingleton<IMediaCardCatalogService, MediaCardCatalogService>();
        services.AddSingleton<IMediaImportService, MediaImportService>();
        services.AddSingleton<IFetchJobService, FetchJobService>();
        services.AddSingleton<IAutoTorrentLinkService, AutoTorrentLinkService>();
        services.AddSingleton<IPackLinkCoordinatorService, PackLinkCoordinatorService>();
        services.AddSingleton<ITorrentReconciliationService, TorrentReconciliationService>();
        services.AddSingleton<ILibraryManagementService, LibraryManagementService>();
        services.AddSingleton<IAutoTrackService, AutoTrackService>();
        services.AddSingleton<IAutoTrackSchedulerService, AutoTrackSchedulerService>();
        services.AddSingleton<IGoogleDriveClient, GoogleDriveClient>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<IBackupSchedulerService, BackupSchedulerService>();
        services.AddSingleton<ITorrentContentValidationService, QbittorrentTorrentContentValidationService>();
        services.AddSingleton<ITorrentCleanupService, TorrentCleanupService>();
        services.AddSingleton<ITorrentBlacklistService, TorrentBlacklistService>();
        services.AddSingleton<ITorrentAddGateService, TorrentAddGateService>();

        services.AddSingleton<IHostScanService, HostScanService>();
        services.AddTransient<FirstRunViewModel>();
        services.AddTransient<FirstRunWindow>();

        services.AddSingleton<IWorkspaceNavigator, WorkspaceNavigator>();
        services.AddSingleton<AutoTrackViewModel>();
        services.AddSingleton<NewsViewModel>();
        services.AddSingleton<IFindAddDialogs, WpfFindAddDialogs>();
        services.AddSingleton<FindAddViewModel>();
        services.AddSingleton<LibraryViewModel>();
        services.AddSingleton<StatsViewModel>();
        services.AddSingleton<TorrentWorkspaceViewModel>();
        services.AddSingleton<ICartSearchLauncher>(provider => provider.GetRequiredService<TorrentWorkspaceViewModel>());
        services.AddSingleton<RecipeWorkspaceViewModel>();
        services.AddSingleton<SystemSettingsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private void StartUiSnapshotRun(AppLaunchOptions launchOptions, IAppLogger logger)
    {
        var provider = _serviceProvider!;
        var mainWindow = provider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();

        var runner = new UiSnapshotRunner(
            mainWindow,
            provider.GetRequiredService<MainViewModel>(),
            provider.GetRequiredService<IConsoleWindowService>(),
            provider.GetRequiredService<ITorrentAddDiskAssignmentService>(),
            provider.GetRequiredService<IDownloadFolderCatalogService>(),
            provider.GetRequiredService<IOperationProgressService>(),
            logger,
            launchOptions.UiSnapshotOutputFolder!);

        Dispatcher.InvokeAsync(async () =>
        {
            var exitCode = 2;
            try
            {
                exitCode = await runner.RunAsync();
            }
            catch (Exception ex)
            {
                logger.Error($"UI snapshots failed: {ex}");
                WriteUiSnapshotError(launchOptions, ex.ToString());
            }

            Shutdown(exitCode);
        }, DispatcherPriority.ApplicationIdle);
    }

    private static void WriteUiSnapshotError(AppLaunchOptions launchOptions, string message)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(launchOptions.UiSnapshotOutputFolder))
            {
                return;
            }

            Directory.CreateDirectory(launchOptions.UiSnapshotOutputFolder);
            File.WriteAllText(Path.Combine(launchOptions.UiSnapshotOutputFolder, "error.txt"), message);
        }
        catch (Exception)
        {
        }
    }

    private void ShowFirstRunWindow(
        IAppLogger logger,
        AppLaunchOptions launchOptions,
        bool gated,
        MainWindow? owner)
    {
        if (_serviceProvider is null)
        {
            return;
        }

        var firstRun = _serviceProvider.GetRequiredService<FirstRunWindow>();
        if (firstRun.DataContext is FirstRunViewModel viewModel)
        {
            viewModel.IsGated = gated;
            viewModel.RestartRequested += (_, _) => RestartAfterFirstRun(launchOptions, logger);
        }

        logger.Info(
            gated
                ? "Showing first-run scan window (gated). News will not open until Continue."
                : "Showing first-run scan window (forced review).",
            LogTarget.All);

        if (owner is not null)
        {
            firstRun.Owner = owner;
            firstRun.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            MainWindow = firstRun;
            firstRun.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        firstRun.Show();
    }

    private void RestartAfterFirstRun(AppLaunchOptions launchOptions, IAppLogger logger)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            logger.Error("First-run restart failed: process path is missing.");
            Shutdown();
            return;
        }

        logger.Info("Restarting after Host setup Continue.", LogTarget.All);
        ReleaseSingleInstanceMutex();

        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true
        };
        foreach (var argument in launchOptions.ToRestartArguments())
        {
            start.ArgumentList.Add(argument);
        }

        Process.Start(start);
        Shutdown();
    }

    private void ReleaseSingleInstanceMutex()
    {
        if (!_ownsSingleInstanceMutex)
        {
            return;
        }

        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch (Exception)
        {
        }

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        _ownsSingleInstanceMutex = false;
    }

    private void EnsureStartupTaskRegistered(IAppLogger logger)
    {
        var startupService = _serviceProvider?.GetRequiredService<IWindowsStartupService>();
        if (startupService is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                startupService.EnsureRegistered();
            }
            catch (Exception ex)
            {
                logger.Warning($"Windows startup task check failed: {ex.Message}", LogTarget.All);
            }
        });
    }

    private void WarmupPosterCache()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var provider = _serviceProvider;
                if (provider is null)
                {
                    return;
                }

                var posterService = provider.GetRequiredService<IPosterImageService>();
                var database = provider.GetRequiredService<IDatabaseService>();
                foreach (var show in database.GetTrackedShows())
                {
                    await posterService.EnsureCachedAsync(
                        MediaKind.TvEpisode,
                        show.TmdbId,
                        show.PosterPath);
                }

                foreach (var movie in database.GetTrackedMovies())
                {
                    await posterService.EnsureCachedAsync(
                        MediaKind.Movie,
                        movie.TmdbId,
                        movie.PosterPath);
                }
            }
            catch
            {
            }
        });
    }

    private static void LogLaunchOptions(IAppLogger logger, AppLaunchOptions launchOptions, ISettingsService settings)
    {
        var activeStateFolder = settings.Current.StateFolder;
        logger.Info(
            $"State folder bootstrap source={settings.BootstrapSource}; folder='{activeStateFolder}'. Pointer='{AppConstants.PointerFilePath}'; new-install default='{AppConstants.DefaultStateFolder}'; legacy detect='{AppConstants.LegacyStateFolder}'.",
            LogTarget.All);

        if (launchOptions.HasStateFolderOverride)
        {
            logger.Info(
                $"Launch --state-folder pinned to '{activeStateFolder}'. Pointer file is not read or written this session.",
                LogTarget.All);
        }

        if (launchOptions.ForceFirstRun)
        {
            logger.Info(
                "Launch --force-first-run is set. Host setup will open (gated or forced review).",
                LogTarget.All);
        }

        if (launchOptions.EnableBackground && launchOptions.HasStateFolderOverride)
        {
            logger.Warning(
                "Launch --enable-background is set with --state-folder. Auto-Track, Backup, and symlink will start against the test folder.",
                LogTarget.All);
        }
    }

    private static void NormalizeGeminiSettings(ISettingsService settings, IGeminiModelCatalogService modelCatalog)
    {
        settings.Current.Gemini ??= new GeminiSettings();
        settings.Current.Gemini.Model = modelCatalog.Normalize(settings.Current.Gemini.Model);

        // 45 s was the old default; Gemini 3 Flash-Lite took 45 s on a small prompt under load (12 Nov 2026).
        if (settings.Current.Gemini.TimeoutSeconds is 45 or <= 0)
        {
            settings.Current.Gemini.TimeoutSeconds = AppConstants.GeminiDefaultTimeoutSeconds;
        }

        // Fallbacks that point at models Google shut down (2.0 Flash) are replaced by the catalog's list.
        if (settings.Current.Gemini.FallbackModels.Any(model =>
                modelCatalog.Current.Models.Any(entry =>
                    entry.Deprecated && string.Equals(entry.Id, model, StringComparison.OrdinalIgnoreCase))))
        {
            settings.Current.Gemini.FallbackModels = [];
        }
        if (settings.Current.Gemini.FallbackModels.Length == 0)
        {
            settings.Current.Gemini.FallbackModels = modelCatalog.FallbackModels
                .Where(model => !string.Equals(model, settings.Current.Gemini.Model, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
    }

    private void StartCrashLoggingHooks()
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    private void StopCrashLoggingHooks()
    {
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            _serviceProvider?.GetService<ICrashLogService>()?.LogUnhandled(
                "UnhandledException",
                "AppDomain unhandled exception.",
                e.ExceptionObject as Exception,
                terminating: e.IsTerminating);
        }
        catch
        {
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            _serviceProvider?.GetService<ICrashLogService>()?.LogUnhandled(
                "DispatcherUnhandledException",
                "Dispatcher unhandled exception.",
                e.Exception);
        }
        catch
        {
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            _serviceProvider?.GetService<ICrashLogService>()?.LogUnhandled(
                "UnobservedTaskException",
                "Unobserved task exception.",
                e.Exception);
            e.SetObserved();
        }
        catch
        {
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        var crashLog = _serviceProvider?.GetService<ICrashLogService>();
        try
        {
            var powerLine = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus;
            crashLog?.TraceLifetime(
                $"Power mode changed: {e.Mode}. Enter. PowerLine={powerLine}, ManagedThreadId={Environment.CurrentManagedThreadId}.");
            _serviceProvider?.GetService<IAppLogger>()?.Info(
                $"Power mode changed: {e.Mode}. PowerLine={powerLine}.",
                LogTarget.File | LogTarget.Console);
        }
        catch
        {
        }

        try
        {
            crashLog?.TraceLifetime(
                $"Power mode changed: {e.Mode}. Leave. ManagedThreadId={Environment.CurrentManagedThreadId}.");
        }
        catch
        {
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        try
        {
            _serviceProvider?.GetService<ICrashLogService>()?.TraceLifetime(
                $"SystemEvents SessionEnding. Reason={e.Reason}.");
        }
        catch
        {
        }

        try
        {
            _serviceProvider?.GetService<ICrashLogService>()?.LogLifetime(
                "SessionEnding",
                $"Windows session ending: {e.Reason}.");
        }
        catch
        {
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            _serviceProvider?.GetService<ICrashLogService>()?.LogLifetime(
                "ProcessExit",
                "AppDomain ProcessExit (no WPF OnExit was recorded).");
        }
        catch
        {
        }
    }
}
