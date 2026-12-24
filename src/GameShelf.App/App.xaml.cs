using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.App.Views;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Services;
using GameShelf.Core.Services.PlaytimeImport;
using GameShelf.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace GameShelf.App;

public partial class App : Application
{
    static App()
    {
        try
        {
            // Consistent 500 ms tooltip delay across all controls and icon-only buttons
            System.Windows.Controls.ToolTipService.InitialShowDelayProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(500));
        }
        catch
        {
            // Already overridden in test host
        }
    }

    private const string SingleInstanceMutexName = "GameShelf_SingleInstance_Mutex_v1";
    private const int SwRestore = 9;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);
    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _serviceProvider;

    public static readonly uint ActivateExistingInstanceMessage =
        RegisterWindowMessageW("GameShelf_ActivateExistingInstance_v1");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if(e.Args.Length==2 && e.Args[0]=="--after" && int.TryParse(e.Args[1],out int pid))
        {
            try { using var previous=System.Diagnostics.Process.GetProcessById(pid); previous.WaitForExit(10000); }
            catch (ArgumentException) { }
        }

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            var existing = FindWindow(null, "GameShelf");
            if (existing != IntPtr.Zero)
            {
                _ = GetWindowThreadProcessId(existing, out uint existingPid);
                if (existingPid != 0)
                {
                    _ = AllowSetForegroundWindow(existingPid);
                }
            }

            // Wake existing instance via registered message so WindowTrayService.RestoreFromTray()
            // atomically restores ShowInTaskbar=true, Opacity=1, Show(), and foreground focus.
            if (ActivateExistingInstanceMessage != 0)
            {
                if (existing != IntPtr.Zero)
                {
                    _ = PostMessageW(existing, ActivateExistingInstanceMessage, IntPtr.Zero, IntPtr.Zero);
                }
                else
                {
                    _ = PostMessageW(HwndBroadcast, ActivateExistingInstanceMessage, IntPtr.Zero, IntPtr.Zero);
                }
            }
            else if (existing != IntPtr.Zero)
            {
                ShowWindow(existing, SwRestore);
                SetForegroundWindow(existing);
            }

            Shutdown(0);
            return;
        }

        bool startMinimized = e.Args.Any(static a =>
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "/minimized", StringComparison.OrdinalIgnoreCase));

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                LogCrash(ex);
            }
        };

        try
        {
            var services = new ServiceCollection();
            ConfigureServices(services);
            _serviceProvider = services.BuildServiceProvider();

            LazyImage.CacheService = _serviceProvider.GetRequiredService<ImageCacheService>();

            var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;

            var mainVm = _serviceProvider.GetRequiredService<MainViewModel>();
            if (startMinimized)
            {
                mainWindow.StartHiddenInTray();
            }
            else
            {
                mainWindow.Show();
            }

            await mainVm.InitializeAsync();
            mainWindow.ApplyHotkeyFromSettings();
            if (startMinimized)
            {
                mainWindow.TrimTrayMemory();
            }
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            MessageBox.Show(
                $"GameShelf failed to start:\n\n{ex.Message}",
                "GameShelf Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _serviceProvider?.Dispose(); } catch { }

        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }

        base.OnExit(e);
    }

    internal static void ConfigureServices(IServiceCollection services, AppPaths? paths = null)
    {
        paths ??= new AppPaths();
        paths.EnsureDirectoriesExist();

        services.AddSingleton(paths);
        services.AddSingleton<IDiscoveryLogger, DiscoveryLogger>();
        services.AddSingleton<IGameRepository, SqliteGameRepository>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IIconExtractor, WindowsIconExtractor>();
        services.AddSingleton<IExecutableDetector, ExecutableDetector>();

        // Register all parallel launcher & folder discovery providers
        services.AddSingleton<IDiscoveryProvider>(sp => new SteamDiscoveryProvider(
            sp.GetRequiredService<IExecutableDetector>(),
            overrideSteamRoots: null,
            logger: sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<IDiscoveryProvider>(sp => new EpicDiscoveryProvider(
            sp.GetRequiredService<IExecutableDetector>(),
            overrideManifestDirectories: null,
            overrideInstalledJsonFiles: null,
            logger: sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<IDiscoveryProvider, GogDiscoveryProvider>();
        services.AddSingleton<IDiscoveryProvider, EaDiscoveryProvider>();
        services.AddSingleton<IDiscoveryProvider, UbisoftDiscoveryProvider>();
        services.AddSingleton<IDiscoveryProvider>(sp => new XboxDiscoveryProvider(
            sp.GetRequiredService<IExecutableDetector>(),
            overrideXboxRoots: null,
            logger: sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<IDiscoveryProvider, BattleNetAndRockstarDiscoveryProvider>();
        services.AddSingleton<IDiscoveryProvider, UninstallRegistryDiscoveryProvider>();
        services.AddSingleton<IDiscoveryProvider>(sp => new GenericFolderDiscoveryProvider(
            sp.GetRequiredService<IExecutableDetector>(),
            logger: sp.GetRequiredService<IDiscoveryLogger>()));

        services.AddSingleton<IGameDiscoveryOrchestrator, GameDiscoveryOrchestrator>();
        services.AddSingleton<ILibraryWatcherService>(sp => new LibraryWatcherService(
            sp.GetRequiredService<IGameDiscoveryOrchestrator>(),
            sp.GetRequiredService<IDiscoveryLogger>()));

        services.AddSingleton<IGameLauncherService, GameLauncherService>();
        services.AddSingleton<IGeneratedCoverRenderer, GeneratedCoverRenderer>();
        services.AddSingleton<IArtworkService>(sp => new ArtworkService(
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<IGameRepository>(),
            sp.GetRequiredService<IIconExtractor>(),
            httpClient: null,
            overrideSteamRoots: null,
            coverRenderer: sp.GetRequiredService<IGeneratedCoverRenderer>()));

        services.AddSingleton<ImageCacheService>();
        services.AddSingleton<ArtworkQueueService>();
        services.AddSingleton<IDialogService, WpfDialogService>();
        services.AddSingleton<QuickLaunchSearchEngine>();
        services.AddSingleton<PlaytimeStatsService>();
        services.AddSingleton<GameNotesService>();
        services.AddSingleton<AmbientColorController>();
        services.AddSingleton<SessionLengthEstimator>();
        services.AddSingleton<FitMyTimeService>();
        services.AddSingleton<IGameMetaService>(sp => new GameMetaService(
            sp.GetRequiredService<IGameRepository>(),
            sp.GetRequiredService<SessionLengthEstimator>()));
        services.AddSingleton<PlayBudgetService>();
        services.AddSingleton<BacklogCompassService>();
        services.AddSingleton<IStorageRadarService>(sp => new StorageRadarService(sp.GetRequiredService<IGameRepository>()));
        services.AddSingleton<IMemoryGalleryService>(sp => new MemoryGalleryService(sp.GetRequiredService<IGameRepository>()));
        services.AddSingleton<WrappedCardService>();
        services.AddSingleton<IThemeAudioService, ThemeAudioService>();
        services.AddSingleton<IDiscordRpcService>(sp => new DiscordRpcService(sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<IXInputControllerService, XInputControllerService>();
        services.AddSingleton<ISaveVaultService>(sp => new SaveVaultService(
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<IGameRepository>()));
        services.AddSingleton<IModManagerService, ModManagerService>();
        services.AddSingleton<IUpdateService>(sp => new UpdateService(sp.GetRequiredService<IGameRepository>()));
        services.AddSingleton<IGameWikiService>(sp => new GameWikiService(
            sp.GetRequiredService<IGameRepository>(),
            sp.GetRequiredService<AppPaths>()));
        services.AddSingleton<ISessionHealthMonitorService, SessionHealthMonitorService>();
        services.AddSingleton<IPhoneCompanionServer, PhoneCompanionServer>();
        services.AddSingleton<IPowerPlanProvider, WindowsPowerPlanHelper>();
        services.AddSingleton<IAudioDeviceProvider, WindowsAudioDeviceHelper>();
        services.AddSingleton<IRunningProcessSnapshotProvider, WindowsRunningProcessSnapshotProvider>();
        services.AddSingleton<IProcessTerminationController, WindowsProcessTerminationController>();
        services.AddSingleton<IBackgroundAppSweeperService>(sp => new BackgroundAppSweeperService(
            sp.GetRequiredService<IRunningProcessSnapshotProvider>(),
            sp.GetRequiredService<IProcessTerminationController>()));
        services.AddSingleton<IGameRitualService>(sp => new GameRitualService(
            sp.GetRequiredService<IGameRepository>(),
            sp.GetRequiredService<IPowerPlanProvider>(),
            sp.GetRequiredService<IAudioDeviceProvider>(),
            sp.GetRequiredService<IDiscoveryLogger>(),
            backgroundSweeper: sp.GetRequiredService<IBackgroundAppSweeperService>()));
        services.AddSingleton<SteamPlaytimeImporter>(sp => new SteamPlaytimeImporter(
            overrideSteamRoots: null,
            httpClient: null,
            logger: sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<GogGalaxyPlaytimeImporter>(sp => new GogGalaxyPlaytimeImporter(
            overrideDatabasePath: null,
            logger: sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<PlaynitePlaytimeImporter>(sp => new PlaynitePlaytimeImporter(
            overrideDefaultDbPath: null,
            logger: sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<WindowsUserAssistImporter>(sp => new WindowsUserAssistImporter(
            logger: sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<PlaytimeImportService>();
        services.AddSingleton<IExternalGameTrackerService>(sp => new ExternalGameTrackerService(
            sp.GetRequiredService<IGameRepository>(),
            sp.GetRequiredService<IGameLauncherService>(),
            sp.GetRequiredService<IDiscoveryLogger>()));
        services.AddSingleton<ICrashEventLogReader, WindowsEventLogCrashReader>();
        services.AddSingleton<CrashDoctorService>(sp => new CrashDoctorService(
            sp.GetRequiredService<IGameRepository>(),
            sp.GetRequiredService<ICrashEventLogReader>(),
            WindowsEventLogCrashReader.IsCurrentProcessElevated));
        services.AddSingleton<GlobalHotkeyService>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<MemoryHibernationCoordinator>(sp => new MemoryHibernationCoordinator(
            sp.GetRequiredService<ImageCacheService>(),
            sp.GetRequiredService<IGameRepository>()));
        services.AddSingleton<IMemoryHibernationCoordinator>(sp => sp.GetRequiredService<MemoryHibernationCoordinator>());
        services.AddSingleton<WindowTrayService>();
        services.AddSingleton<IWindowTrayService>(sp => sp.GetRequiredService<WindowTrayService>());

        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<StatsViewModel>();
        services.AddSingleton<QuickLaunchViewModel>();
        services.AddSingleton<QuickLaunchWindow>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            var paths = new AppPaths();
            paths.EnsureDirectoriesExist();
            var logFile = Path.Combine(paths.LogsDirectory, $"error_{DateTime.Now:yyyyMMdd}.log");
            File.AppendAllText(logFile, $"[{DateTime.Now:O}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
    }
}
