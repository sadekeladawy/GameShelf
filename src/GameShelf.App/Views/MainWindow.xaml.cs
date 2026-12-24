using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using Microsoft.Win32;

namespace GameShelf.App.Views;

public partial class MainWindow : Window
{
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcLButtonUp = 0x00A2;
    private const int WmSizing = 0x0214;
    private const int WmDeviceChange = 0x0219;
    private const int WmExitSizeMove = 0x0232;
    private const int HtMaxButton = 9;

    public static readonly DependencyProperty GridHeaderHeightProperty =
        DependencyProperty.Register(
            nameof(GridHeaderHeight),
            typeof(double),
            typeof(MainWindow),
            new PropertyMetadata(0.0));

    public double GridHeaderHeight
    {
        get => (double)GetValue(GridHeaderHeightProperty);
        set => SetValue(GridHeaderHeightProperty, value);
    }

    private readonly MainViewModel _viewModel;
    private readonly ISettingsService _settingsService;
    private readonly GlobalHotkeyService? _hotkeyService;
    private readonly TrayIconService? _trayService;
    private readonly QuickLaunchWindow? _quickLaunchWindow;
    private readonly ImageCacheService? _imageCache;
    private readonly WindowTrayService _windowTrayService;
    private readonly IMemoryHibernationCoordinator _hibernationCoordinator;
    private readonly IXInputControllerService _xinputService;
    private readonly bool _ownsXInputService;
    private CouchModeWindow? _couchModeWindow;
    private TranslateTransform? _headerTranslate;
    private HwndSource? _hwndSource;
    private DispatcherTimer? _pageTransitionTimer;
    private NavigationSection _pendingNavSection;
    private int _pageTransitionGen;
    private bool _hasPlayedHomeEntrance;
    private bool _wasSearchActive;
    private bool _maxButtonPressedInNc;
    private bool _isExplicitExit;
    private TrayResumeNoteWindow? _activeTrayNoteToast;
    private TrayBudgetReminderWindow? _activeTrayBudgetToast;
    private CompanionPopoutWindow? _companionPopoutWindow;

    public WindowTrayService WindowTrayService => _windowTrayService;
    public IMemoryHibernationCoordinator HibernationCoordinator => _hibernationCoordinator;

    public MainWindow(
        MainViewModel viewModel,
        ISettingsService settingsService,
        GlobalHotkeyService? hotkeyService = null,
        TrayIconService? trayService = null,
        QuickLaunchWindow? quickLaunchWindow = null,
        ImageCacheService? imageCache = null,
        WindowTrayService? windowTrayService = null,
        IMemoryHibernationCoordinator? hibernationCoordinator = null,
        IXInputControllerService? xinputService = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _settingsService = settingsService;
        _hotkeyService = hotkeyService;
        _trayService = trayService;
        _quickLaunchWindow = quickLaunchWindow;
        _imageCache = imageCache;
        _windowTrayService = windowTrayService ?? new WindowTrayService();
        _hibernationCoordinator = hibernationCoordinator ?? new MemoryHibernationCoordinator(imageCache);
        _ownsXInputService = xinputService is null;
        _xinputService = xinputService ?? new XInputControllerService();
        DataContext = _viewModel;
        _viewModel.LayoutChanged += UpdateDashboard;

        _windowTrayService.Attach(
            this,
            _trayService,
            _quickLaunchWindow,
            _imageCache,
            _settingsService,
            onWindowRestored: () =>
            {
                _ = _viewModel.FlushQueuedResumePromptsOnWindowShownAsync();
                UpdateControllerPollingState();
            },
            hibernationCoordinator: _hibernationCoordinator);
        _hibernationCoordinator.RegisterParticipant(_viewModel);
        _hibernationCoordinator.RegisterParticipant(_viewModel.Stats);
        _hibernationCoordinator.RegisterParticipant(_viewModel.ThemeAudioService);
        _hibernationCoordinator.RegisterParticipant(_xinputService);
        _hibernationCoordinator.RegisterParticipant(new CouchModeHibernationParticipant(this));
        _hibernationCoordinator.RegisterParticipant(new CompanionPopoutHibernationParticipant(this));
        _hibernationCoordinator.RegisterParticipant(_viewModel.PhoneCompanionServer);
        _viewModel.ConfigurePhoneCompanionBridge(async () =>
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_couchModeWindow is null) ToggleCouchMode();
            });
            return true;
        });
        _viewModel.AttachWindowTrayService(_windowTrayService);

        Activated += (_, _) => UpdateControllerPollingState();
        Deactivated += (_, _) =>
        {
            _viewModel.StopThemeAudioForFocusLoss();
            UpdateControllerPollingState();
        };
        _viewModel.RunningStateChanged += (_, _) =>
        {
            UpdateControllerPollingState();
            _viewModel.PhoneCompanionServer.NotifyRunningGamesChanged(_viewModel.IsAnyGameRunning);
        };
        _xinputService.InputReceived += OnGamepadInputReceived;
        _xinputService.ConnectionOrBatteryChanged += OnControllerBatteryChanged;

        _viewModel.Ambient.BindBrushes(AmbientTintBrush, AmbientHighlightStop);
        _viewModel.IsMainWindowVisibleProvider = () => IsVisible && WindowState != WindowState.Minimized;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.CollectionFilterChanged += OnCollectionFilterChanged;
        _viewModel.TrayResumeNotePromptRequested += OnTrayResumeNotePromptRequested;
        _viewModel.TrayPlayBudgetReminderRequested += OnTrayPlayBudgetReminderRequested;
        _viewModel.OpenCompanionPopoutRequested += OnOpenCompanionPopoutRequested;
        _viewModel.ActiveGameChangedForCompanion += OnActiveGameChangedForCompanion;
        _viewModel.ExternalWikiChanged += OnExternalWikiChanged;
        _viewModel.Settings.HotkeySettingsChanged += OnHotkeySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;

        if (_hotkeyService is not null)
        {
            _hotkeyService.HotkeyPressed += OnGlobalHotkeyPressed;
            _hotkeyService.CouchModeHotkeyPressed += OnCouchModeHotkeyPressed;
            _hotkeyService.CompanionPopoutHotkeyPressed += OnCompanionPopoutHotkeyPressed;
        }

        if (_trayService is not null)
        {
            _trayService.OpenRequested += OnTrayOpenRequested;
            _trayService.QuickLaunchRequested += OnTrayQuickLaunchRequested;
            _trayService.PlayGameRequested += OnTrayPlayGameRequested;
            _trayService.RescanRequested += OnTrayRescanRequested;
            _trayService.ExitRequested += OnTrayExitRequested;
        }

        if (_quickLaunchWindow is not null)
        {
            _quickLaunchWindow.LaunchGameRequested += OnQuickLaunchGameRequested;
            _quickLaunchWindow.OpenDetailsRequested += OnQuickLaunchOpenDetailsRequested;
            _quickLaunchWindow.OpenFolderRequested += OnQuickLaunchOpenFolderRequested;
            _quickLaunchWindow.Activated += (_, _) => UpdateControllerPollingState();
            _quickLaunchWindow.Deactivated += (_, _) => UpdateControllerPollingState();
        }

        SourceInitialized += (_, _) =>
        {
            var settings = _settingsService.Current;
            AnimationHelper.UserAnimationsEnabled = settings.EnableAnimations;
            WindowThemeHelper.ApplyAccentPreset(settings.AccentPreset);
            WindowThemeHelper.ApplyWindowBackdrop(this, settings.BackdropMode, settings.TransparencyPercent, extendGlassIntoClient: true, out _);
            _viewModel.Settings.RefreshBackdropStatus();

            var hwnd = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);

            _hotkeyService?.Attach(hwnd);
            ApplyHotkeyFromSettings();

            var shortcutLabel = GlobalHotkeyService.FormatHotkey(settings.QuickLaunchHotkeyModifiers, settings.QuickLaunchHotkeyKey);
            _trayService?.Attach(hwnd, shortcutLabel);
            if (_quickLaunchWindow is not null)
            {
                _quickLaunchWindow.AvoidActivatingHwnd = hwnd;
                _quickLaunchWindow.EnsurePrecreated();
            }
            SyncTrayQuickPlayGame();
        };

        Loaded += (_, _) =>
        {
            UpdateResponsiveDockLayout(ActualWidth);
            UpdateMaximizeVisual();
            UpdateDockIndicator(animate: false);
            TryPlayHomeEntranceStagger();
        };

        Closing += OnWindowClosing;

        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.CollectionFilterChanged -= OnCollectionFilterChanged;
            _viewModel.TrayResumeNotePromptRequested -= OnTrayResumeNotePromptRequested;
            _viewModel.TrayPlayBudgetReminderRequested -= OnTrayPlayBudgetReminderRequested;
            _viewModel.Settings.HotkeySettingsChanged -= OnHotkeySettingsChanged;
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
            try { _activeTrayNoteToast?.Close(); } catch { }
            try { _activeTrayBudgetToast?.Close(); } catch { }

            if (_hotkeyService is not null)
            {
                _hotkeyService.HotkeyPressed -= OnGlobalHotkeyPressed;
                _hotkeyService.CouchModeHotkeyPressed -= OnCouchModeHotkeyPressed;
                _hotkeyService.CompanionPopoutHotkeyPressed -= OnCompanionPopoutHotkeyPressed;
                _hotkeyService.Detach();
            }

            _viewModel.OpenCompanionPopoutRequested -= OnOpenCompanionPopoutRequested;
            _viewModel.ActiveGameChangedForCompanion -= OnActiveGameChangedForCompanion;
            _viewModel.ExternalWikiChanged -= OnExternalWikiChanged;
            CloseCompanionPopout(force: true);
            CloseCouchModeIfOpen();
            _xinputService.InputReceived -= OnGamepadInputReceived;
            _xinputService.ConnectionOrBatteryChanged -= OnControllerBatteryChanged;
            _xinputService.PausePolling();
            if (_ownsXInputService) _xinputService.Dispose();

            if (_trayService is not null)
            {
                _trayService.OpenRequested -= OnTrayOpenRequested;
                _trayService.QuickLaunchRequested -= OnTrayQuickLaunchRequested;
                _trayService.PlayGameRequested -= OnTrayPlayGameRequested;
                _trayService.RescanRequested -= OnTrayRescanRequested;
                _trayService.ExitRequested -= OnTrayExitRequested;
                _trayService.Remove();
            }

            if (_quickLaunchWindow is not null)
            {
                _quickLaunchWindow.LaunchGameRequested -= OnQuickLaunchGameRequested;
                _quickLaunchWindow.OpenDetailsRequested -= OnQuickLaunchOpenDetailsRequested;
                _quickLaunchWindow.OpenFolderRequested -= OnQuickLaunchOpenFolderRequested;
                try { _quickLaunchWindow.Close(); } catch { }
            }

            _hwndSource?.RemoveHook(WndProc);
        };
    }

    public void StartHiddenInTray()
    {
        ShowInTaskbar = false;
        _ = new WindowInteropHelper(this).EnsureHandle();
        _windowTrayService.EnsureTrayIconVisible();
        if (!_windowTrayService.IsTrayIconVisible)
        {
            ShowInTaskbar = true;
            WindowState = WindowState.Minimized;
            Show();
        }
    }

    public void HideToTray()
    {
        _windowTrayService.HideImmediateToTray();
    }

    public void TrimTrayMemory()
    {
        _ = _hibernationCoordinator.EnterHibernationAsync();
    }

    public void RestoreFromTray()
    {
        _windowTrayService.RestoreFromTray();
    }

    public void OpenQuickLaunchOverlay()
    {
        if (_quickLaunchWindow is null) return;
        var s = _settingsService.Current;
        var hint = GlobalHotkeyService.FormatHotkey(s.QuickLaunchHotkeyModifiers, s.QuickLaunchHotkeyKey);
        _quickLaunchWindow.AvoidActivatingHwnd = new WindowInteropHelper(this).Handle;
        _quickLaunchWindow.ShowOverlay(
            _viewModel.UserCollections,
            _viewModel.GetRunningGameIds(),
            hint,
            _viewModel.LatestNotesByGame,
            s);
    }

    private void OnTrayResumeNotePromptRequested(object? sender, PendingResumeNotePrompt prompt)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                _ = _viewModel.FlushQueuedResumePromptsOnWindowShownAsync();
                return;
            }

            if (GlobalHotkeyService.IsFullscreenExclusiveGameActive()) return;

            try { _activeTrayNoteToast?.Close(); } catch { }

            var toast = new TrayResumeNoteWindow(prompt);
            _activeTrayNoteToast = toast;
            toast.OpenNoteRequested += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                RestoreFromTray();
                _ = _viewModel.FlushQueuedResumePromptsOnWindowShownAsync();
            });
            toast.SkipRequested += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                _viewModel.SkipQueuedHeadResumePrompt();
            });
            toast.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeTrayNoteToast, toast)) _activeTrayNoteToast = null;
            };
            toast.Show();
        });
    }

    private void OnTrayPlayBudgetReminderRequested(object? sender, PlayBudgetReminderEvent reminder)
    {
        Dispatcher.BeginInvoke(() =>
        {
            try { _activeTrayBudgetToast?.Close(); } catch { }

            var toast = new TrayBudgetReminderWindow(reminder);
            _activeTrayBudgetToast = toast;
            toast.SnoozeRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = _viewModel.SnoozeBudgetReminderCommand.ExecuteAsync(null));
            toast.TurnOffWeekRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = _viewModel.TurnOffBudgetThisWeekCommand.ExecuteAsync(null));
            toast.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeTrayBudgetToast, toast)) _activeTrayBudgetToast = null;
            };
            toast.Show();
        });
    }

    public void CloseWithoutShutdown()
    {
        _isExplicitExit = true;
        _quickLaunchWindow?.HideOverlay(restorePreviousFocus: false);
        _hotkeyService?.Detach();
        _trayService?.Remove();
        Close();
    }

    public void ExplicitExit()
    {
        CloseWithoutShutdown();
        Application.Current?.Shutdown(0);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit && _settingsService.Current.KeepRunningInTray && _trayService is not null)
        {
            e.Cancel = true;
            HideToTray();
        }
    }

    public void ApplyHotkeyFromSettings()
    {
        var s = _settingsService.Current;
        if (_hotkeyService is not null)
        {
            _hotkeyService.ApplySettings(s.EnableQuickLaunchHotkey, s.QuickLaunchHotkeyModifiers, s.QuickLaunchHotkeyKey);
            _hotkeyService.ApplyCouchModeSettings(
                s.EnableControllerNavigation && s.EnableCouchModeHotkey,
                s.CouchModeHotkeyModifiers,
                s.CouchModeHotkeyKey);
            _hotkeyService.ApplyCompanionPopoutSettings(
                s.EnableCompanionPopoutHotkey,
                s.CompanionPopoutHotkeyModifiers,
                s.CompanionPopoutHotkeyKey);
            _viewModel.Settings.UpdateHotkeyStatus(
                s.EnableQuickLaunchHotkey,
                _hotkeyService.IsRegistered,
                _hotkeyService.CurrentDisplayText,
                _hotkeyService.LastErrorMessage);
            _trayService?.UpdateQuickLaunchHint(_hotkeyService.CurrentDisplayText);
        }
        UpdateControllerPollingState();
    }

    private void OnHotkeySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(ApplyHotkeyFromSettings);
    }

    private void OnGlobalHotkeyPressed(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(OpenQuickLaunchOverlay);
    }

    private void OnCouchModeHotkeyPressed(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(ToggleCouchMode);
    }

    private void OnCouchModeDockClick(object sender, RoutedEventArgs e)
    {
        ToggleCouchMode();
    }

    public void ToggleCouchMode()
    {
        if (_couchModeWindow is not null)
        {
            CloseCouchModeIfOpen();
            return;
        }

        // Strictly lazy instantiation on demand — zero memory when unused!
        var win = new CouchModeWindow(
            _viewModel.AllGamesSnapshot,
            _settingsService.Current,
            _xinputService.CurrentBattery,
            _viewModel.ThemeAudioService,
            _viewModel.BuildCouchModeCallbacks());

        _couchModeWindow = win;
        win.PlayGameRequested += OnCouchPlayGameRequested;
        win.ToggleFavoriteRequested += OnCouchToggleFavoriteRequested;
        win.Activated += (_, _) => UpdateControllerPollingState();
        win.Deactivated += (_, _) => UpdateControllerPollingState();
        win.Closed += (_, _) =>
        {
            win.PlayGameRequested -= OnCouchPlayGameRequested;
            win.ToggleFavoriteRequested -= OnCouchToggleFavoriteRequested;
            if (ReferenceEquals(_couchModeWindow, win)) _couchModeWindow = null;
            UpdateControllerPollingState();
        };

        win.Show();
        win.Activate();
        UpdateControllerPollingState();
    }

    public void CloseCouchModeIfOpen()
    {
        var win = _couchModeWindow;
        if (win is null) return;
        _couchModeWindow = null;
        try { win.CloseImmediately(); } catch { }
        UpdateControllerPollingState();
    }

    private void OnCouchPlayGameRequested(object? sender, GameCardViewModel card)
    {
        _ = _viewModel.PlayGameByIdAsync(card.Id, LaunchSource.MainWindow, "Couch mode");
    }

    private void OnCouchToggleFavoriteRequested(object? sender, GameCardViewModel card)
    {
        _ = _viewModel.ToggleFavoriteCommand.ExecuteAsync(card);
    }

    private void UpdateControllerPollingState()
    {
        bool anyWindowForeground =
            (IsVisible && IsActive) ||
            (_quickLaunchWindow is { IsVisible: true, IsActive: true }) ||
            (_couchModeWindow is { IsVisible: true, IsActive: true });

        _xinputService.SetForegroundActive(
            isForegroundWindowActive: anyWindowForeground,
            isAnyGameRunning: _viewModel.IsAnyGameRunning,
            featureEnabled: _settingsService.Current.EnableControllerNavigation);
    }

    private void OnControllerBatteryChanged(object? sender, ControllerBatteryInfo info)
    {
        Dispatcher.BeginInvoke(() => _couchModeWindow?.UpdateBatteryInfo(info));
    }

    private void OnGamepadInputReceived(object? sender, GamepadInputEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_couchModeWindow is { IsVisible: true })
            {
                _couchModeWindow.HandleGamepadInput(e.Action);
                return;
            }

            if (_quickLaunchWindow is { IsOverlayOpen: true, IsVisible: true })
            {
                _quickLaunchWindow.HandleGamepadInput(e.Action);
                return;
            }

            if (!IsVisible || !IsActive) return;

            switch (e.Action)
            {
                case GamepadAction.Left:
                case GamepadAction.Up:
                    MoveMainGridSelection(-1);
                    break;
                case GamepadAction.Right:
                case GamepadAction.Down:
                    MoveMainGridSelection(+1);
                    break;
                case GamepadAction.ConfirmA:
                case GamepadAction.QuickPlayStart:
                    {
                        var card = _viewModel.SelectedGame
                            ?? (GamesGridListBox.SelectedItem as GameCardViewModel)
                            ?? _viewModel.HeroGame
                            ?? _viewModel.FilteredGames.FirstOrDefault();
                        if (card is not null)
                        {
                            _ = _viewModel.PlayGameByIdAsync(card.Id, LaunchSource.MainWindow, "Controller");
                        }
                        break;
                    }
                case GamepadAction.DetailsOrFavoriteX:
                    {
                        if (_viewModel.IsDetailsOpen && _viewModel.SelectedGame is not null)
                        {
                            _ = _viewModel.ToggleFavoriteCommand.ExecuteAsync(_viewModel.SelectedGame);
                        }
                        else if (_viewModel.IsHomeView && _viewModel.HeroGame is { HasLatestNote: true } hero
                                 && GamesGridListBox.SelectedItem is null)
                        {
                            _viewModel.SelectedGame = hero;
                            _viewModel.DetailsTab = 1;
                        }
                        else if (GamesGridListBox.SelectedItem is GameCardViewModel sel)
                        {
                            _viewModel.SelectGameCommand.Execute(sel);
                        }
                        break;
                    }
                case GamepadAction.SearchOrFitY:
                    _viewModel.OpenFitMyTimeCommand.Execute(null);
                    break;
                case GamepadAction.BackB:
                    if (_viewModel.DecisionRoulette.IsOpen) _viewModel.CloseDecisionRouletteCommand.Execute(null);
                    else if (_viewModel.FitMyTime.IsOpen) _viewModel.CloseFitMyTimeCommand.Execute(null);
                    else if (_viewModel.IsDetailsOpen) _viewModel.CloseDetailsCommand.Execute(null);
                    break;
                case GamepadAction.PrevTabLB:
                    if (_viewModel.IsDetailsOpen) _viewModel.DetailsTab = (_viewModel.DetailsTab + MainViewModel.DetailsTabCount - 1) % MainViewModel.DetailsTabCount;
                    else CycleMainNavSection(-1);
                    break;
                case GamepadAction.NextTabRB:
                    if (_viewModel.IsDetailsOpen) _viewModel.DetailsTab = (_viewModel.DetailsTab + 1) % MainViewModel.DetailsTabCount;
                    else CycleMainNavSection(+1);
                    break;
            }
        });
    }

    private void MoveMainGridSelection(int delta)
    {
        int count = GamesGridListBox.Items.Count;
        if (count == 0) return;
        int cur = GamesGridListBox.SelectedIndex;
        int next = cur < 0 ? 0 : Math.Clamp(cur + delta, 0, count - 1);
        GamesGridListBox.SelectedIndex = next;
        GamesGridListBox.ScrollIntoView(GamesGridListBox.Items[next]);
    }

    private void CycleMainNavSection(int delta)
    {
        NavigationSection[] order = [NavigationSection.Home, NavigationSection.AllGames, NavigationSection.Favorites, NavigationSection.Stats];
        int idx = Array.IndexOf(order, _viewModel.SelectedSection);
        if (idx < 0) idx = 0;
        var next = order[(idx + delta + order.Length) % order.Length];
        _viewModel.NavigateCommand.Execute(next);
    }

    private sealed class CouchModeHibernationParticipant(MainWindow owner) : IMemoryHibernationParticipant
    {
        public string ParticipantName => "CouchModeWindow";
        public void OnEnterTrayHibernation() => owner.Dispatcher.BeginInvoke(owner.CloseCouchModeIfOpen);
        public void OnExitTrayHibernation() { }
    }

    private sealed class CompanionPopoutHibernationParticipant(MainWindow owner) : IMemoryHibernationParticipant
    {
        public string ParticipantName => "CompanionPopoutWindow";
        public void OnEnterTrayHibernation() => owner.Dispatcher.BeginInvoke(() => owner.CloseCompanionPopout(force: false));
        public void OnExitTrayHibernation() { }
    }

    private void OnCompanionPopoutHotkeyPressed(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => ToggleCompanionPopout(null));
    }

    private void OnOpenCompanionPopoutRequested(object? sender, GameCardViewModel? card)
    {
        Dispatcher.BeginInvoke(() => OpenOrFocusCompanionPopout(card));
    }

    private void OnActiveGameChangedForCompanion(object? sender, GameCardViewModel runningCard)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_companionPopoutWindow is { IsVisible: true })
            {
                _ = _companionPopoutWindow.ViewModel.BindGameAsync(runningCard);
            }
        });
    }

    private void OnExternalWikiChanged(object? sender, string gameId)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_companionPopoutWindow is { IsVisible: true } &&
                string.Equals(_companionPopoutWindow.ViewModel.GameId, gameId, StringComparison.OrdinalIgnoreCase))
            {
                _ = _companionPopoutWindow.ViewModel.Wiki.LoadForGameAsync(gameId, _companionPopoutWindow.ViewModel.GameTitle);
            }
        });
    }

    public void ToggleCompanionPopout(GameCardViewModel? card = null)
    {
        if (_companionPopoutWindow is not null)
        {
            CloseCompanionPopout(force: true);
            return;
        }
        OpenOrFocusCompanionPopout(card ?? _viewModel.GetPreferredCompanionGame());
    }

    public void OpenOrFocusCompanionPopout(GameCardViewModel? card)
    {
        var target = card ?? _viewModel.GetPreferredCompanionGame();
        if (_companionPopoutWindow is not null)
        {
            if (target is not null)
            {
                _ = _companionPopoutWindow.ViewModel.BindGameAsync(target);
            }
            _companionPopoutWindow.Activate();
            return;
        }

        // Strictly lazily created on demand — zero memory when unused!
        var vm = new CompanionPopoutViewModel(_viewModel.WikiService);
        vm.Wiki.WikiMutated += (_, gameId) => Dispatcher.BeginInvoke(() =>
        {
            _ = _viewModel.RefreshWelcomeBackForGameAsync(gameId);
            if (_viewModel.SelectedGame is not null &&
                string.Equals(_viewModel.SelectedGame.Id, gameId, StringComparison.OrdinalIgnoreCase))
            {
                _ = _viewModel.RefreshSelectedGameWikiAsync(_viewModel.SelectedGame);
            }
        });

        var win = new CompanionPopoutWindow(vm);
        _companionPopoutWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_companionPopoutWindow, win)) _companionPopoutWindow = null;
        };
        win.Show();
        _ = vm.BindGameAsync(target);
    }

    public void CloseCompanionPopout(bool force)
    {
        var win = _companionPopoutWindow;
        if (win is null) return;
        // Respect user's explicit second-monitor "Pin in tray" toggle during tray hibernation!
        if (!force && win.ViewModel.IsPinnedOpen) return;
        _companionPopoutWindow = null;
        try { win.Close(); } catch { }
    }

    private void OnTrayOpenRequested(object? sender, EventArgs e) => Dispatcher.BeginInvoke(RestoreFromTray);
    private void OnTrayQuickLaunchRequested(object? sender, EventArgs e) => Dispatcher.BeginInvoke(OpenQuickLaunchOverlay);
    private void OnTrayPlayGameRequested(object? sender, string gameId) =>
        Dispatcher.BeginInvoke(() => _ = _viewModel.PlayGameByIdAsync(gameId, LaunchSource.TrayMenu, "Tray menu"));
    private void OnTrayRescanRequested(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => _viewModel.ScanGamesCommand.Execute(null));
    private void OnTrayExitRequested(object? sender, EventArgs e) => Dispatcher.BeginInvoke(ExplicitExit);

    private void OnQuickLaunchGameRequested(object? sender, Game game)
    {
        _ = _viewModel.PlayGameByIdAsync(game.Id, LaunchSource.QuickLaunch, "Quick launch");
    }

    private void SyncTrayQuickPlayGame()
    {
        var hero = _viewModel.HeroGame;
        _trayService?.UpdateQuickPlayGame(hero?.Id, hero?.Title);
    }

    private void OnQuickLaunchOpenDetailsRequested(object? sender, Game game)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RestoreFromTray();
            _viewModel.OpenGameDetailsById(game.Id);
        });
    }

    private void OnQuickLaunchOpenFolderRequested(object? sender, Game game)
    {
        Dispatcher.BeginInvoke(() => _viewModel.OpenInstallFolderById(game.Id));
    }

    private void OnCollectionFilterChanged(object? sender, EventArgs e)
    {
        if (AnimationHelper.ShouldAnimate && GamesGridListBox.IsVisible)
        {
            AnimationHelper.AnimateDouble(GamesGridListBox, OpacityProperty, 1.0, 180, fromValue: 0.32);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (App.ActivateExistingInstanceMessage != 0 && (uint)msg == App.ActivateExistingInstanceMessage)
        {
            Dispatcher.BeginInvoke(RestoreFromTray);
            handled = true;
            return IntPtr.Zero;
        }

        if (_hotkeyService is not null && _hotkeyService.ProcessWndProc(msg, wParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (_trayService is not null && _trayService.ProcessWndProc(msg, wParam, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmDeviceChange)
        {
            _xinputService.NotifyDeviceChange();
        }

        switch (msg)
        {
            // Enable genuine Windows 11 Snap Layouts flyout on custom Maximize/Restore button
            case WmNcHitTest:
                {
                    if (IsPointOverElement(MaximizeRestoreButton, lParam))
                    {
                        handled = true;
                        return new IntPtr(HtMaxButton);
                    }
                    break;
                }
            case WmNcLButtonDown when wParam.ToInt32() == HtMaxButton:
                {
                    _maxButtonPressedInNc = true;
                    handled = true;
                    return IntPtr.Zero;
                }
            case WmNcLButtonUp when wParam.ToInt32() == HtMaxButton:
                {
                    if (_maxButtonPressedInNc)
                    {
                        _maxButtonPressedInNc = false;
                        ToggleMaximizeRestore();
                    }
                    handled = true;
                    return IntPtr.Zero;
                }
            // Temporarily switch to solid tint during active drag-resize to prevent Acrylic lag
            case WmSizing:
                {
                    WindowThemeHelper.SuspendBackdropForResize(this);
                    break;
                }
            case WmExitSizeMove:
                {
                    WindowThemeHelper.RestoreBackdropAfterResize(this);
                    UpdateDockIndicator(animate: false);
                    break;
                }
        }

        return IntPtr.Zero;
    }

    private bool IsPointOverElement(FrameworkElement element, IntPtr lParam)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        try
        {
            long lp = lParam.ToInt64();
            int screenX = (short)(lp & 0xFFFF);
            int screenY = (short)((lp >> 16) & 0xFFFF);
            var local = element.PointFromScreen(new Point(screenX, screenY));
            return local.X >= 0 && local.Y >= 0 && local.X <= element.ActualWidth && local.Y <= element.ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    private void OnSystemUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Accessibility)
        {
            Dispatcher.BeginInvoke(() =>
            {
                var settings = _settingsService.Current;
                WindowThemeHelper.ApplyWindowBackdrop(this, settings.BackdropMode, settings.TransparencyPercent, extendGlassIntoClient: true, out _);
                _viewModel.Settings.RefreshBackdropStatus();
                _viewModel.Ambient.ReapplyImmediate(animate: false);
            });
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximizeRestore() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnWindowStateChanged(object sender, EventArgs e)
    {
        UpdateMaximizeVisual();
        if (WindowState != WindowState.Minimized && IsVisible)
        {
            _ = _viewModel.FlushQueuedResumePromptsOnWindowShownAsync();
        }
    }

    private void UpdateMaximizeVisual()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
        MaximizeRestoreButton.ToolTip = maximized ? "Restore" : "Maximize";
        // Standard WindowChrome compensation so maximized chrome never clips past monitor bounds
        WindowTintHost.Padding = maximized ? new Thickness(7) : new Thickness(0);
    }

    // ==================== NAVIGATION WITH SLIDING DOCK PILL & SMOOTH PAGE TRANSITIONS ====================

    private void OnHomeDockClick(object sender, RoutedEventArgs e) => NavigateWithTransition(NavigationSection.Home);
    private void OnLibraryDockClick(object sender, RoutedEventArgs e) => NavigateWithTransition(NavigationSection.AllGames);
    private void OnFavoritesDockClick(object sender, RoutedEventArgs e) => NavigateWithTransition(NavigationSection.Favorites);
    private void OnStatsDockClick(object sender, RoutedEventArgs e) => NavigateWithTransition(NavigationSection.Stats);
    private void OnSettingsDockClick(object sender, RoutedEventArgs e) => NavigateWithTransition(NavigationSection.Settings);
    private void OnNeedsAttentionShortcutClick(object sender, RoutedEventArgs e) => NavigateWithTransition(NavigationSection.NeedsAttention);
    private void OnBrowseLibraryClick(object sender, RoutedEventArgs e) => NavigateWithTransition(NavigationSection.AllGames);

    public void NavigateWithTransition(NavigationSection targetSection)
    {
        // Same tab and not leaving search -> no-op
        if (!_viewModel.IsSearchActive && _viewModel.SelectedSection == targetSection && _pageTransitionTimer?.IsEnabled != true)
        {
            UpdateDockIndicator(animate: true, targetOverride: targetSection);
            return;
        }

        // Slide the shared dock indicator pill immediately for crisp zero-lag feedback
        UpdateDockIndicator(animate: true, targetOverride: targetSection);

        int gen = ++_pageTransitionGen;
        _pendingNavSection = targetSection;

        if (_pageTransitionTimer is not null)
        {
            _pageTransitionTimer.Stop();
        }

        if (!AnimationHelper.ShouldAnimate)
        {
            _viewModel.NavigateCommand.Execute(targetSection);
            ResetPageTransformImmediate();
            UpdateDockIndicator(animate: false);
            return;
        }

        int outMs = AnimationHelper.GetDurationMs("AnimPageOutMs", 120);
        int inMs = AnimationHelper.GetDurationMs("AnimPageInMs", 260);

        // Phase 1: Old page fades out + slides down 10px (120ms)
        AnimationHelper.AnimateDouble(PageSlideTransform, TranslateTransform.YProperty, 10.0, outMs);
        AnimationHelper.AnimateDouble(PageContentHost, OpacityProperty, 0.0, outMs);

        // Deterministic UI-thread timer ensures rapid clicking or offscreen frames can NEVER stick Opacity at 0
        _pageTransitionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(outMs) };
        _pageTransitionTimer.Tick += (_, _) =>
        {
            _pageTransitionTimer.Stop();
            if (gen != _pageTransitionGen) return;

            _viewModel.NavigateCommand.Execute(_pendingNavSection);
            UpdateDockIndicator(animate: true);

            // Phase 2: New page fades in + slides up from 16px (260ms)
            AnimationHelper.AnimateDouble(PageContentHost, OpacityProperty, 1.0, inMs, fromValue: 0.0);
            AnimationHelper.AnimateDouble(PageSlideTransform, TranslateTransform.YProperty, 0.0, inMs, fromValue: 16.0);
        };
        _pageTransitionTimer.Start();
    }

    private void ResetPageTransformImmediate()
    {
        PageContentHost.BeginAnimation(OpacityProperty, null);
        PageSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        PageContentHost.Opacity = 1.0;
        PageSlideTransform.Y = 0.0;
    }

    private DockButton? GetActiveDockButton(NavigationSection? overrideSection = null)
    {
        if (overrideSection is null && _viewModel.IsSearchActive)
        {
            return null;
        }

        var sec = overrideSection ?? _viewModel.SelectedSection;
        return sec switch
        {
            NavigationSection.Home => HomeDockButton,
            NavigationSection.Favorites => FavoritesDockButton,
            NavigationSection.Stats => StatsDockButton,
            NavigationSection.Settings => SettingsDockButton,
            _ => LibraryDockButton
        };
    }

    private void UpdateDockIndicator(bool animate, NavigationSection? targetOverride = null)
    {
        if (!IsLoaded) return;

        var targetBtn = GetActiveDockButton(targetOverride);
        if (targetBtn is null)
        {
            AnimationHelper.AnimateDouble(DockActivePill, OpacityProperty, 0.0, 150);
            return;
        }

        try
        {
            var pos = targetBtn.TransformToAncestor(DockItemsHost).Transform(new Point(0, 0));
            double targetX = pos.X;

            AnimationHelper.AnimateDouble(DockActivePill, OpacityProperty, 1.0, animate ? 150 : 0);

            if (animate && AnimationHelper.ShouldAnimate)
            {
                int ms = AnimationHelper.GetDurationMs("AnimDockIndicatorMs", 280);
                AnimationHelper.AnimateDouble(DockPillTransform, TranslateTransform.XProperty, targetX, ms, easing: AnimationHelper.BackEaseOut);
            }
            else
            {
                DockPillTransform.BeginAnimation(TranslateTransform.XProperty, null);
                DockPillTransform.X = targetX;
            }
        }
        catch
        {
            // Layout not measured yet
        }
    }

    private void OnDockItemsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep indicator pinned cleanly on Settings button when search expands/collapses or window resizes
        UpdateDockIndicator(animate: false);
    }

    // ==================== FIRST-DISPLAY HOME ENTRANCE STAGGER (VISIBLE ITEMS ONLY) ====================

    private void TryPlayHomeEntranceStagger()
    {
        if (_hasPlayedHomeEntrance || !_viewModel.IsHomeView || !_viewModel.ShowGamesGrid) return;
        _hasPlayedHomeEntrance = true;

        if (!AnimationHelper.ShouldAnimate) return;

        // Defer one render tick so the ListBox template and visible cards are realized
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_viewModel.IsHomeView || !_viewModel.ShowGamesGrid) return;

            int step = AnimationHelper.GetDurationMs("AnimStaggerStepMs", 32);
            int dur = AnimationHelper.GetDurationMs("AnimPageInMs", 260);
            int delay = 0;

            if (FindNamedElement<FrameworkElement>(GamesGridListBox, "HomeHaveTimeSection") is { IsVisible: true } homeTop)
            {
                var ht = homeTop.RenderTransform as TranslateTransform;
                if (ht is null || ht.IsFrozen)
                {
                    ht = new TranslateTransform();
                    homeTop.RenderTransform = ht;
                }
                AnimationHelper.AnimateEntrance(homeTop, ht, fromY: 10, durationMs: dur, delayMs: delay);
                delay += step;
            }

            if (FindNamedElement<HeroCard>(GamesGridListBox, "HomeHeroCard") is { } hero)
            {
                AnimationHelper.AnimateEntrance(hero.HeroShellElement, hero.HeroEntranceTranslate, fromY: 14, durationMs: dur, delayMs: delay);
                delay += step;

                if (_viewModel.HasResumeGames)
                {
                    AnimationHelper.AnimateEntrance(hero.ResumeSectionElement, hero.ResumeEntranceTranslate, fromY: 12, durationMs: dur, delayMs: delay);
                    delay += step;
                }
            }

            if (FindNamedElement<Grid>(GamesGridListBox, "LibrarySectionBar") is { RenderTransform: TranslateTransform lt } libBar)
            {
                AnimationHelper.AnimateEntrance(libBar, lt, fromY: 10, durationMs: dur, delayMs: delay);
                delay += step;
            }

            // Animate ONLY currently realized visible cards (never unrealized virtualized items!)
            int animatedCards = 0;
            int count = GamesGridListBox.Items.Count;
            for (int i = 0; i < count && animatedCards < 10; i++)
            {
                if (GamesGridListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
                {
                    var tt = container.RenderTransform as TranslateTransform ?? new TranslateTransform();
                    container.RenderTransform = tt;
                    AnimationHelper.AnimateEntrance(container, tt, fromY: 12, durationMs: 220, delayMs: delay + (animatedCards * step));
                    animatedCards++;
                }
            }
        });
    }

    // ==================== VIEWMODEL REACTIVE HANDLERS ====================

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsDetailsOpen))
        {
            AnimateDetailsDrawer(_viewModel.IsDetailsOpen);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedSection))
        {
            UpdateDockIndicator(animate: true);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsSearchActive))
        {
            bool nowActive = _viewModel.IsSearchActive;
            if (nowActive != _wasSearchActive)
            {
                _wasSearchActive = nowActive;
                UpdateDockIndicator(animate: true);

                // Gentle fade-in of search results / restored page
                if (AnimationHelper.ShouldAnimate)
                {
                    int inMs = AnimationHelper.GetDurationMs("AnimPageInMs", 240);
                    AnimationHelper.AnimateDouble(PageContentHost, OpacityProperty, 1.0, inMs, fromValue: 0.35);
                    AnimationHelper.AnimateDouble(PageSlideTransform, TranslateTransform.YProperty, 0.0, inMs, fromValue: 10.0);
                }
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.HeroGame))
        {
            SyncTrayQuickPlayGame();
        }
        else if (e.PropertyName == nameof(MainViewModel.ShowGamesGrid) && _viewModel.ShowGamesGrid)
        {
            TryPlayHomeEntranceStagger();
        }
    }

    private void AnimateDetailsDrawer(bool open)
    {
        int ms = AnimationHelper.GetDurationMs("AnimDrawerMs", 220);
        if (open)
        {
            DetailsDrawerContainer.Width = Math.Min(424, Math.Max(320, ActualWidth - 40));
            DetailsOverlayHost.Visibility = Visibility.Visible;
            DetailsOverlayHost.IsHitTestVisible = true;
            AnimationHelper.AnimateDouble(DetailsBackdrop, OpacityProperty, 1.0, ms - 20);
            AnimationHelper.AnimateDouble(DetailsDrawerContainer, OpacityProperty, 1.0, ms);
            AnimationHelper.AnimateDouble(DetailsSlideTransform, TranslateTransform.XProperty, 0.0, ms + 20);
        }
        else
        {
            DetailsOverlayHost.IsHitTestVisible = false;
            int closeMs = Math.Max(140, ms - 40);
            AnimationHelper.AnimateDouble(DetailsSlideTransform, TranslateTransform.XProperty, 48.0, closeMs);
            AnimationHelper.AnimateDouble(DetailsDrawerContainer, OpacityProperty, 0.0, closeMs);
            AnimationHelper.AnimateDouble(DetailsBackdrop, OpacityProperty, 0.0, closeMs, completed: (_, _) =>
            {
                if (!_viewModel.IsDetailsOpen)
                {
                    DetailsOverlayHost.Visibility = Visibility.Collapsed;
                }
            });
        }
    }

    private void OnDetailsBackdropMouseDown(object sender, MouseButtonEventArgs e) =>
        _viewModel.CloseDetailsCommand.Execute(null);

    private void ResetFilters(object sender, RoutedEventArgs e)
    {
        _viewModel.NavigateCommand.Execute(NavigationSection.AllGames);
        _viewModel.SelectCollectionChipCommand.Execute(_viewModel.CollectionChips.FirstOrDefault());
        _viewModel.SelectedPlatformFilter = _viewModel.PlatformFilterOptions.First();
    }

    private StackPanel? _dashboard;
    private void OnDashboardLoaded(object sender, RoutedEventArgs e)
    {
        _dashboard = (StackPanel)sender;
        UpdateDashboard();
    }
    private void UpdateDashboard()
    {
        if (_dashboard == null) return;
        var nodes = _dashboard.Children.OfType<FrameworkElement>().Where(e => e.Tag is string).ToArray();
        var arranged = nodes.OrderBy(e => _viewModel.Layout.Order.IndexOf((string)e.Tag)).ToArray();
        if (nodes.SequenceEqual(arranged)) return;
        var slots = nodes.Select(e => _dashboard.Children.IndexOf(e)).ToArray();
        foreach (var node in nodes) _dashboard.Children.Remove(node);
        for (int i = 0; i < arranged.Length; i++) _dashboard.Children.Insert(slots[i], arranged[i]);
    }

    private void OnScrollingHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(GridHeaderHeight - e.NewSize.Height) > 0.5)
        {
            GridHeaderHeight = e.NewSize.Height;
        }
    }

    private void OnLibraryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_headerTranslate is null && sender is ScrollViewer sv)
        {
            _headerTranslate = FindNamedElement<StackPanel>(sv, "ScrollingHeaderContainer")?.RenderTransform as TranslateTransform;
        }

        if (_headerTranslate is not null)
        {
            _headerTranslate.Y = -e.VerticalOffset;
        }
    }

    private static T? FindNamedElement<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && string.Equals(typed.Name, name, StringComparison.Ordinal))
            {
                return typed;
            }

            var nested = FindNamedElement<T>(child, name);
            if (nested is not null) return nested;
        }

        return null;
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveDockLayout(e.NewSize.Width);
        UpdateDockIndicator(animate: false);
        if (_viewModel.IsDetailsOpen)
        {
            DetailsDrawerContainer.Width = Math.Min(424, Math.Max(320, e.NewSize.Width - 40));
        }
    }

    private void UpdateResponsiveDockLayout(double windowWidth)
    {
        if (windowWidth <= 0) return;

        bool narrow = windowWidth < 760;
        DockSearch.IsCompactMode = narrow;

        double maxAvailableSearch = Math.Max(136, windowWidth - 384);
        DockSearch.ExpandedWidth = narrow
            ? Math.Min(260, maxAvailableSearch)
            : Math.Min(380, Math.Max(220, maxAvailableSearch));
    }

    private void OnDockSearchCleared(object? sender, EventArgs e)
    {
        _viewModel.ClearFiltersCommand.Execute(null);
        UpdateDockIndicator(animate: true);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        if (ctrl && shift && e.Key == Key.D)
        {
            _viewModel.OpenDiscoveryReportCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.F)
        {
            DockSearch.FocusAndExpand();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && !_viewModel.IsScanning)
        {
            _viewModel.ScanGamesCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_viewModel.IsScreenshotLightboxOpen)
            {
                _viewModel.CloseScreenshotLightboxCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.DecisionRoulette.IsOpen)
            {
                _viewModel.CloseDecisionRouletteCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.FitMyTime.IsOpen)
            {
                _viewModel.CloseFitMyTimeCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.FitMyTime.IsHomeStripOpen || _viewModel.FitMyTime.IsHomeCustomInputVisible)
            {
                _viewModel.CloseHomeHaveTimeStripCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.IsDetailsOpen)
            {
                _viewModel.CloseDetailsCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.CrashDoctorCard.IsVisible)
            {
                _viewModel.DismissCrashDoctorCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.PlayBudgetReminder.IsVisible)
            {
                _viewModel.DismissBudgetReminderCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.HasMultiSelection)
            {
                _viewModel.ClearMultiSelectionCommand.Execute(null);
                e.Handled = true;
            }
            else if (_viewModel.IsSearchActive || DockSearch.IsExpanded)
            {
                DockSearch.CollapseAndClear();
                e.Handled = true;
            }
            else if (_viewModel.ResumeNotePrompt.IsVisible)
            {
                _ = _viewModel.SkipResumeNoteCommand.ExecuteAsync(null);
                e.Handled = true;
            }
        }
    }

    private void OnWindowPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
        if (Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
        if (_viewModel.IsSettingsView || _viewModel.IsDetailsOpen || _viewModel.IsScreenshotLightboxOpen || _viewModel.FitMyTime.IsOpen || _viewModel.FitMyTime.IsHomeCustomInputVisible) return;
        if (DockSearch.IsSearchFocused) return;

        var focused = Keyboard.FocusedElement;
        if (focused is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem) return;

        DockSearch.FocusAndExpand(e.Text);
        e.Handled = true;
    }

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        // Let internal cover-card drags reach collection chip drop targets without showing the file-drop overlay
        if (e.Data.GetDataPresent(GameCoverCard.DragFormatGameIds))
        {
            _viewModel.IsDragOver = false;
            return;
        }

        // Let image file drops reach the Resume Note pill without being hijacked by the EXE drop overlay
        if (_viewModel.ResumeNotePrompt.IsVisible && !HasSupportedDroppedFiles(e.Data))
        {
            _viewModel.IsDragOver = false;
            return;
        }

        if (HasSupportedDroppedFiles(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            _viewModel.IsDragOver = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            _viewModel.IsDragOver = false;
        }

        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e) => _viewModel.IsDragOver = false;

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        _viewModel.IsDragOver = false;
        if (e.Data.GetDataPresent(GameCoverCard.DragFormatGameIds)) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            e.Handled = true;
            await _viewModel.AddGamesFromDroppedFilesAsync(files);
        }
    }

    // ==================== COLLECTIONS CHIP INTERACTIONS & DRAG-AND-DROP ====================

    private void OnHorizontalScrollMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv && sv.ScrollableWidth > 0)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - (e.Delta * 0.6));
            e.Handled = true;
        }
    }

    private void OnCollectionChipClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectionChipViewModel chip })
        {
            _viewModel.SelectCollectionChipCommand.Execute(chip);
            e.Handled = true;
        }
    }

    private void OnCollectionChipContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectionChipViewModel chip } && !chip.IsUserCollection)
        {
            e.Handled = true;
        }
    }

    private void OnChipAddGamesClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: CollectionChipViewModel chip })
            _ = _viewModel.OpenCollectionGamePickerCommand.ExecuteAsync(chip);
    }

    private void OnChipEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: CollectionChipViewModel chip })
            _ = _viewModel.EditCollectionCommand.ExecuteAsync(chip);
    }

    private void OnChipTogglePinClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: CollectionChipViewModel chip })
            _ = _viewModel.TogglePinCollectionCommand.ExecuteAsync(chip);
    }

    private void OnChipMoveLeftClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: CollectionChipViewModel chip })
            _ = _viewModel.MoveCollectionLeftCommand.ExecuteAsync(chip);
    }

    private void OnChipMoveRightClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: CollectionChipViewModel chip })
            _ = _viewModel.MoveCollectionRightCommand.ExecuteAsync(chip);
    }

    private void OnChipDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: CollectionChipViewModel chip })
            _ = _viewModel.DeleteCollectionCommand.ExecuteAsync(chip);
    }

    private void OnCollectionChipDragEnter(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectionChipViewModel chip } &&
            chip.CanAcceptDrop &&
            e.Data.GetDataPresent(GameCoverCard.DragFormatGameIds))
        {
            chip.IsDropTargetHighlighted = true;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnCollectionChipDragOver(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectionChipViewModel chip } &&
            chip.CanAcceptDrop &&
            e.Data.GetDataPresent(GameCoverCard.DragFormatGameIds))
        {
            chip.IsDropTargetHighlighted = true;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnCollectionChipDragLeave(object sender, DragEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectionChipViewModel chip })
        {
            chip.IsDropTargetHighlighted = false;
        }
    }

    private async void OnCollectionChipDrop(object sender, DragEventArgs e)
    {
        if (sender is Border { DataContext: CollectionChipViewModel chip } border)
        {
            chip.IsDropTargetHighlighted = false;
            if (chip.CanAcceptDrop && e.Data.GetData(GameCoverCard.DragFormatGameIds) is string[] gameIds && gameIds.Length > 0)
            {
                e.Handled = true;
                if (border.RenderTransform is ScaleTransform scale)
                {
                    AnimationHelper.AnimatePop(scale);
                }
                await _viewModel.AddGamesToCollectionAsync(chip.Id, gameIds);
            }
        }
    }

    private void OnPinnedGameCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GameCardViewModel card })
        {
            if (e.ClickCount == 2)
            {
                _ = _viewModel.PlayGameFromSourcePathAsync(card, LaunchSource.MainWindow, "Pinned collection");
            }
            else
            {
                _viewModel.SelectGameCommand.Execute(card);
            }
            e.Handled = true;
        }
    }

    private void OnPinnedGameCardMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GameCardViewModel card })
        {
            _viewModel.NotifyCardHovered(card);
        }
    }

    private void OnPinnedGameCardMouseLeave(object sender, MouseEventArgs e)
    {
        _viewModel.NotifyCardHoverLeft();
    }

    private void OnLightboxBackdropClick(object sender, MouseButtonEventArgs e)
    {
        _viewModel.CloseScreenshotLightboxCommand.Execute(null);
    }

    private static bool HasSupportedDroppedFiles(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop)) return false;
        if (data.GetData(DataFormats.FileDrop) is not string[] files) return false;
        return files.Any(static f =>
            f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase));
    }
}
