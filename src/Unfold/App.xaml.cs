using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Unfold.Capture;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI;

namespace Unfold;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\Unfold_SingleInstance_Mutex";
    private static readonly string ErrorLogPath = Path.Combine(JsonFileStore.AppDataDirectory, "error.log");

    private readonly object _logLock = new object();

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _shutdownCts;
    private CancellationTokenSource? _captureCts;
    private SettingsStore? _settingsStore;
    private DebugLogStore? _debugLogStore;
    private KnownWordsStore? _knownWordsStore;
    private DefinitionCacheStore? _cacheStore;
    private ProviderRouter? _providerRouter;
    private UnfoldLookupService? _lookupService;
    private TranslationService? _translationService;
    private ScreenCaptureService? _captureService;
    private PopupStackManager? _popupStackManager;
    private GlobalInputMonitor? _inputMonitor;
    private TrayIconService? _trayIconService;
    private SettingsWindow? _settingsWindow;
    private AppSettings? _lastSettings;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        _ownsMutex = true;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _shutdownCts = new CancellationTokenSource();

        _settingsStore = new SettingsStore();
        _debugLogStore = new DebugLogStore(_settingsStore);
        ThemeApplicator.Apply(_settingsStore.Current.Appearance);

        if (_settingsStore.Current.StartWithWindows)
        {
            StartupRegistrationService.RefreshPathIfEnabled();
        }

        _knownWordsStore = new KnownWordsStore();
        _cacheStore = new DefinitionCacheStore();
        _providerRouter = ProviderRouter.CreateDefault();
        _lookupService = new UnfoldLookupService(_settingsStore, _knownWordsStore, _cacheStore, _providerRouter, _debugLogStore);
        _translationService = new TranslationService(_debugLogStore);
        _captureService = ScreenCaptureService.CreateDefault(_settingsStore);
        _popupStackManager = new PopupStackManager(_settingsStore, _knownWordsStore, _lookupService, _translationService);
        _inputMonitor = new GlobalInputMonitor(
            _settingsStore,
            _popupStackManager.IsPointInsideAnyPopup,
            () => _popupStackManager.HasOpenPopups);
        _trayIconService = new TrayIconService(_settingsStore);

        _lastSettings = _settingsStore.Current;
        _settingsStore.SettingsChanged += OnSettingsChanged;

        _inputMonitor.HoverTriggered += OnHoverTriggered;
        _inputMonitor.SelectionLookupRequested += OnSelectionLookupRequested;
        _inputMonitor.LearningModeToggleRequested += OnLearningModeToggleRequested;
        _inputMonitor.EscapePressed += OnEscapePressed;
        _inputMonitor.OutsideClickDetected += OnOutsideClickDetected;

        _trayIconService.OpenSettingsRequested += OnOpenSettingsRequested;
        _trayIconService.OpenKnownWordsRequested += OnOpenKnownWordsRequested;
        _trayIconService.OpenDebugRequested += OnOpenDebugRequested;
        _trayIconService.ExitRequested += OnExitRequested;

        _inputMonitor.Start();

        if (_settingsStore.Current.LearningModeEnabled)
        {
            TriggerBackgroundWarmUp();
        }

        if (!_settingsStore.Current.HasCompletedFirstRun ||
            !_providerRouter.GetAvailabilities().Any(static p => p.IsAvailable))
        {
            ShowSettingsWindow(0);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;

        DispatcherUnhandledException -= OnDispatcherUnhandledException;

        if (_settingsStore is not null)
        {
            _settingsStore.SettingsChanged -= OnSettingsChanged;
        }

        if (_inputMonitor is not null)
        {
            _inputMonitor.HoverTriggered -= OnHoverTriggered;
            _inputMonitor.SelectionLookupRequested -= OnSelectionLookupRequested;
            _inputMonitor.LearningModeToggleRequested -= OnLearningModeToggleRequested;
            _inputMonitor.EscapePressed -= OnEscapePressed;
            _inputMonitor.OutsideClickDetected -= OnOutsideClickDetected;
        }

        if (_trayIconService is not null)
        {
            _trayIconService.OpenSettingsRequested -= OnOpenSettingsRequested;
            _trayIconService.OpenKnownWordsRequested -= OnOpenKnownWordsRequested;
            _trayIconService.OpenDebugRequested -= OnOpenDebugRequested;
            _trayIconService.ExitRequested -= OnExitRequested;
        }

        CancelSafely(_shutdownCts);

        CancellationTokenSource? activeCaptureCts = Interlocked.Exchange(ref _captureCts, null);
        CancelSafely(activeCaptureCts);
        activeCaptureCts?.Dispose();

        if (_settingsWindow is not null)
        {
            _settingsWindow.Closed -= OnSettingsWindowClosed;
            _settingsWindow.Close();
            _settingsWindow = null;
        }

        if (_settingsStore is not null)
        {
            try
            {
                _settingsStore.Flush();
            }
            catch (Exception ex)
            {
                LogError("Settings flush failed", ex);
            }
        }

        _inputMonitor?.Dispose();
        _popupStackManager?.Dispose();
        _trayIconService?.Dispose();
        _captureService?.Dispose();
        _translationService?.Dispose();
        _lookupService?.Dispose();
        _providerRouter?.Dispose();
        _shutdownCts?.Dispose();
        _settingsStore?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            if (_ownsMutex)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                }

                _ownsMutex = false;
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }

    private void OnHoverTriggered(ScreenPoint point)
    {
        ScreenCaptureService? captureService = _captureService;
        if (_exiting || captureService is null)
        {
            return;
        }

        _ = RunCaptureAsync(ct => captureService.CaptureHoverAsync(point, ct));
    }

    private void OnSelectionLookupRequested()
    {
        ScreenCaptureService? captureService = _captureService;
        if (_exiting || captureService is null)
        {
            return;
        }

        _ = RunCaptureAsync(ct => captureService.CaptureSelectionAsync(ct));
    }

    private async Task RunCaptureAsync(Func<CancellationToken, Task<CaptureContext?>> captureFunc)
    {
        CancellationTokenSource? shutdownCts = _shutdownCts;
        if (_exiting || shutdownCts is null || shutdownCts.IsCancellationRequested)
        {
            return;
        }

        CancellationTokenSource captureCts;
        try
        {
            captureCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        CancellationTokenSource? previousCts = Interlocked.Exchange(ref _captureCts, captureCts);
        CancelSafely(previousCts);

        CancellationToken ct = captureCts.Token;
        try
        {
            CaptureContext? context = await Task.Run(() => captureFunc(ct), ct).ConfigureAwait(false);
            if (context is null || ct.IsCancellationRequested || _exiting || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested && !_exiting && _settingsStore?.Current.LearningModeEnabled == true)
                {
                    _popupStackManager?.ShowRootLookup(context);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogError("Capture lookup failed", ex);
        }
        finally
        {
            Interlocked.CompareExchange(ref _captureCts, null, captureCts);
            captureCts.Dispose();
        }
    }

    private void OnLearningModeToggleRequested()
    {
        if (_exiting || _settingsStore is null)
        {
            return;
        }

        bool turnedOff = false;
        _settingsStore.Update(s =>
        {
            bool nextEnabled = !s.LearningModeEnabled;
            turnedOff = !nextEnabled;
            return s with { LearningModeEnabled = nextEnabled };
        });

        if (turnedOff)
        {
            _popupStackManager?.DismissTopOrAll(true);
        }
    }

    private void OnEscapePressed()
    {
        if (!_exiting)
        {
            _popupStackManager?.DismissTopOrAll(false);
        }
    }

    private void OnOutsideClickDetected(ScreenPoint point)
    {
        if (!_exiting)
        {
            _popupStackManager?.HandleOutsideClick(point);
        }
    }

    private void OnOpenSettingsRequested()
    {
        ShowSettingsWindow(tabIndex: 0);
    }

    private void OnOpenKnownWordsRequested()
    {
        ShowSettingsWindow(tabIndex: 2);
    }

    private void OnOpenDebugRequested()
    {
        ShowSettingsWindow(tabIndex: 3);
    }

    private void OnExitRequested()
    {
        if (Dispatcher.CheckAccess())
        {
            Shutdown();
            return;
        }

        if (!Dispatcher.HasShutdownStarted)
        {
            _ = Dispatcher.BeginInvoke(new Action(Shutdown));
        }
    }

    private void ShowSettingsWindow(int tabIndex)
    {
        if (_exiting)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                _ = Dispatcher.BeginInvoke(new Action(() => ShowSettingsWindow(tabIndex)));
            }

            return;
        }

        if (_settingsStore is null || _knownWordsStore is null || _cacheStore is null || _lookupService is null || _debugLogStore is null)
        {
            return;
        }

        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(
                _settingsStore,
                _knownWordsStore,
                _cacheStore,
                _lookupService,
                _debugLogStore,
                tabIndex);
            _settingsWindow.Closed += OnSettingsWindowClosed;
            _settingsWindow.Show();
        }
        else
        {
            _settingsWindow.SelectTab(tabIndex);
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }

            if (!_settingsWindow.IsVisible)
            {
                _settingsWindow.Show();
            }
        }

        _settingsWindow.Activate();
        _settingsWindow.Focus();
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Closed -= OnSettingsWindowClosed;
            _settingsWindow = null;
        }
    }

    private void OnSettingsChanged(AppSettings updated)
    {
        if (_exiting)
        {
            return;
        }

        AppSettings? previous = Interlocked.Exchange(ref _lastSettings, updated);
        if (previous is null)
        {
            return;
        }

        if (previous.LearningModeEnabled && !updated.LearningModeEnabled)
        {
            CancellationTokenSource? activeCaptureCts = Interlocked.Exchange(ref _captureCts, null);
            CancelSafely(activeCaptureCts);
            InvokeOnUiThread(() => _popupStackManager?.DismissTopOrAll(true));
        }

        if (updated.Appearance != previous.Appearance)
        {
            AppearanceSettings appearance = updated.Appearance;
            InvokeOnUiThread(() => ThemeApplicator.Apply(appearance));
        }

        bool becameEnabled = !previous.LearningModeEnabled && updated.LearningModeEnabled;
        bool warmUpSettingChanged = updated.LearningModeEnabled &&
            (updated.Provider != previous.Provider ||
             !string.Equals(updated.EffortLevel, previous.EffortLevel, StringComparison.Ordinal) ||
             updated.SpeedTier != previous.SpeedTier ||
             !string.Equals(updated.ClaudeModel, previous.ClaudeModel, StringComparison.Ordinal));
        if (becameEnabled || warmUpSettingChanged)
        {
            TriggerBackgroundWarmUp();
        }
    }

    private void TriggerBackgroundWarmUp()
    {
        UnfoldLookupService? lookupService = _lookupService;
        CancellationTokenSource? shutdownCts = _shutdownCts;
        if (_exiting || lookupService is null || shutdownCts is null)
        {
            return;
        }

        CancellationToken ct;
        try
        {
            ct = shutdownCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await lookupService.WarmUpAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Keep startup and settings updates resilient if an external CLI provider is unavailable.
            }
        }, ct);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError("Unhandled UI exception", e.Exception);
        e.Handled = true;
    }

    private void LogError(string context, Exception exception)
    {
        try
        {
            string? directory = Path.GetDirectoryName(ErrorLogPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string entry = $"[{DateTimeOffset.Now:O}] {context}: {exception}{Environment.NewLine}{Environment.NewLine}";
            lock (_logLock)
            {
                File.AppendAllText(ErrorLogPath, entry);
            }
        }
        catch
        {
        }
    }

    private void InvokeOnUiThread(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            if (!_exiting)
            {
                action();
            }

            return;
        }

        if (!Dispatcher.HasShutdownStarted)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_exiting)
                {
                    action();
                }
            }));
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
