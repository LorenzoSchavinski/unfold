using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Unfold.Capture;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.Overlays;
using Unfold.Providers;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI;
using Unfold.UI.Dictionary;

namespace Unfold;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\Unfold_SingleInstance_Mutex";
    private const string ActivateSettingsEventName = "Local\\Unfold_ActivateSettings_Event";
    private static readonly string ErrorLogPath = Path.Combine(JsonFileStore.AppDataDirectory, "error.log");

    private readonly object _logLock = new object();

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateSettingsEvent;
    private RegisteredWaitHandle? _activateWaitHandle;
    private CancellationTokenSource? _shutdownCts;
    private SettingsStore? _settingsStore;
    private ChatHistoryStore? _chatHistoryStore;
    private LocalAiRuntimeManager? _localAiRuntimeManager;
    private LocalAiServerClient? _localAiServerClient;
    private ProviderRouter? _providerRouter;
    private UnfoldLookupService? _lookupService;
    private TranslationService? _translationService;
    private ScreenCaptureService? _captureService;
    private CaptureLookupRunner? _captureRunner;
    private PopupStackManager? _popupStackManager;
    private DictionaryPackManager? _dictionaryPackManager;
    private DictionaryPopupManager? _dictionaryPopupManager;
    private AppWindowHost? _windowHost;
    private GlobalInputMonitor? _inputMonitor;
    private TrayIconService? _trayIconService;
    private ModeSwitcherHost? _modeSwitcherHost;
    private AppSettings? _lastSettings;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool launchedAtWindowsStartup = e.Args.Any(static a => a.Equals(StartupRegistrationService.StartupArgument, StringComparison.OrdinalIgnoreCase) || a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            if (!launchedAtWindowsStartup)
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting(ActivateSettingsEventName, out var ev))
                    {
                        using (ev) ev.Set();
                    }
                }
                catch { }
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        _ownsMutex = true;
        _activateSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateSettingsEventName);
        _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(_activateSettingsEvent, OnActivateSettingsSignaled, null, Timeout.Infinite, false);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _shutdownCts = new CancellationTokenSource();

        _settingsStore = new SettingsStore();
        var debugLogStore = new DebugLogStore(_settingsStore);
        ThemeApplicator.Apply(_settingsStore.Current.Appearance);

        if (_settingsStore.Current.StartWithWindows) StartupRegistrationService.RefreshPathIfEnabled();

        var knownWordsStore = new KnownWordsStore();
        var cacheStore = new DefinitionCacheStore();
        _chatHistoryStore = new ChatHistoryStore();
        _localAiRuntimeManager = new LocalAiRuntimeManager();
        _localAiServerClient = new LocalAiServerClient(_localAiRuntimeManager);
        _providerRouter = ProviderRouter.CreateDefault(_settingsStore, _localAiRuntimeManager, _localAiServerClient);
        _lookupService = new UnfoldLookupService(_settingsStore, knownWordsStore, cacheStore, _providerRouter, debugLogStore);
        var deepChatService = new DeepChatService(_settingsStore, _providerRouter, debugLogStore);
        _translationService = new TranslationService(debugLogStore, _settingsStore, _localAiRuntimeManager, _localAiServerClient);
        _captureService = ScreenCaptureService.CreateDefault(_settingsStore);
        var regionOcrCapture = new RegionOcrCapture(_settingsStore);
        _captureRunner = new CaptureLookupRunner(_captureService, regionOcrCapture, _shutdownCts.Token, () => _exiting, Dispatcher, LogError, OnCaptureCompleted);
        _popupStackManager = new PopupStackManager(_settingsStore, knownWordsStore, _lookupService, _translationService, _chatHistoryStore);
        _dictionaryPackManager = new DictionaryPackManager();
        var dictionaryLookupService = new DictionaryLookupService(_dictionaryPackManager);
        _dictionaryPopupManager = new DictionaryPopupManager(_settingsStore, dictionaryLookupService);
        var windowHost = new AppWindowHost(
            _settingsStore, knownWordsStore, cacheStore, _chatHistoryStore, _lookupService, debugLogStore,
            _localAiRuntimeManager, _localAiServerClient, deepChatService, _popupStackManager, _dictionaryPackManager, () => _exiting, RunOnUi);
        _windowHost = windowHost;
        PopupStackManager popupStackManager = _popupStackManager;
        DictionaryPopupManager dictionaryPopupManager = _dictionaryPopupManager;
        var modeSwitcherHost = new ModeSwitcherHost(_settingsStore);
        _modeSwitcherHost = modeSwitcherHost;
        // Every Unfold overlay counts, otherwise Escape and outside clicks never reach it.
        // The region overlay spans the whole virtual screen, so while it is active every point is inside it.
        _inputMonitor = new GlobalInputMonitor(
            _settingsStore,
            point => RegionCaptureOverlayWindow.IsOverlayActive
                || popupStackManager.IsPointInsideAnyPopup(point)
                || dictionaryPopupManager.IsPointInsideAnyPopup(point)
                || modeSwitcherHost.ContainsPhysicalPoint(point),
            () => RegionCaptureOverlayWindow.IsOverlayActive
                || popupStackManager.HasOpenPopups
                || dictionaryPopupManager.HasOpenPopups
                || modeSwitcherHost.IsOpen,
            () => RegionCaptureOverlayWindow.IsOverlayActive);
        _trayIconService = new TrayIconService(_settingsStore);

        _lastSettings = _settingsStore.Current;
        _settingsStore.SettingsChanged += OnSettingsChanged;

        _popupStackManager.AskDeeperRequested += OnAskDeeperRequested;

        _inputMonitor.HoverTriggered += OnHoverTriggered;
        _inputMonitor.SelectionLookupRequested += OnSelectionLookupRequested;
        _inputMonitor.EscapePressed += OnEscapePressed;
        _inputMonitor.OutsideClickDetected += OnOutsideClickDetected;
        _inputMonitor.ModeSwitcherRequested += OnModeSwitcherRequested;
        _inputMonitor.ModeSwitcherReleased += OnModeSwitcherReleased;

        _trayIconService.ModeSwitcherRequested += OnTrayModeSwitcherRequested;
        _trayIconService.OpenSettingsRequested += () => windowHost.ShowSettingsWindow(0);
        _trayIconService.OpenKnownWordsRequested += () => windowHost.ShowSettingsWindow(2);
        _trayIconService.OpenDebugRequested += () => windowHost.ShowSettingsWindow(3);
        _trayIconService.ExitRequested += OnExitRequested;

        _inputMonitor.Start();
        TriggerBackgroundWarmUp();

        if (!launchedAtWindowsStartup || !_settingsStore.Current.HasCompletedFirstRun) windowHost.ShowSettingsWindow(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;

        _activateWaitHandle?.Unregister(null);
        _activateSettingsEvent?.Dispose();

        DispatcherUnhandledException -= OnDispatcherUnhandledException;

        if (_settingsStore is not null) _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_popupStackManager is not null) _popupStackManager.AskDeeperRequested -= OnAskDeeperRequested;

        if (_inputMonitor is not null)
        {
            _inputMonitor.HoverTriggered -= OnHoverTriggered;
            _inputMonitor.SelectionLookupRequested -= OnSelectionLookupRequested;
            _inputMonitor.EscapePressed -= OnEscapePressed;
            _inputMonitor.OutsideClickDetected -= OnOutsideClickDetected;
            _inputMonitor.ModeSwitcherRequested -= OnModeSwitcherRequested;
            _inputMonitor.ModeSwitcherReleased -= OnModeSwitcherReleased;
        }

        if (_trayIconService is not null)
        {
            _trayIconService.ModeSwitcherRequested -= OnTrayModeSwitcherRequested;
            _trayIconService.ExitRequested -= OnExitRequested;
        }

        _modeSwitcherHost?.Close();
        RegionCaptureOverlayWindow.CancelActive();

        _shutdownCts?.Cancel();
        _captureRunner?.Dispose();
        _windowHost?.CloseAll();

        if (_settingsStore is not null)
        {
            try { _settingsStore.Flush(); }
            catch (Exception ex) { LogError("Settings flush failed", ex); }
        }

        if (_chatHistoryStore is not null)
        {
            try { _chatHistoryStore.Flush(); }
            catch (Exception ex) { LogError("Chat history flush failed", ex); }
        }

        _inputMonitor?.Dispose();
        _popupStackManager?.Dispose();
        _dictionaryPopupManager?.Dispose();
        _dictionaryPackManager?.Dispose();
        _trayIconService?.Dispose();
        _captureService?.Dispose();
        _translationService?.Dispose();
        _lookupService?.Dispose();
        _providerRouter?.Dispose();
        _localAiServerClient?.Dispose();
        _localAiRuntimeManager?.Dispose();
        _shutdownCts?.Dispose();
        _settingsStore?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            if (_ownsMutex)
            {
                try { _singleInstanceMutex.ReleaseMutex(); }
                catch (ApplicationException) { }
                _ownsMutex = false;
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }

    private void OnHoverTriggered(ScreenPoint point)
    {
        if (_settingsStore is null) return;
        // Holding the hover modifier while the switcher is up must never OCR the switcher itself.
        if (RegionCaptureOverlayWindow.IsOverlayActive || (_modeSwitcherHost is not null && _modeSwitcherHost.IsOpen)) return;
        UnfoldMode mode = _settingsStore.Current.ActiveMode;
        if (mode == UnfoldMode.Dictionary)
        {
            // Hovering inside any open Unfold popup belongs to that popup; never OCR our own windows.
            if (IsPointInsideDictionaryPopup(point) || (_popupStackManager is not null && _popupStackManager.IsPointInsideAnyPopup(point))) return;
            _captureRunner?.Start((svc, ct) => svc.CaptureHoverWithFeedbackAsync(point, ct, CaptureOptions.Dictionary), isHover: true, mode: UnfoldMode.Dictionary);
            return;
        }

        if (_popupStackManager is not null && _popupStackManager.TryLookupWordInPopup(point)) return;
        if (IsPointInsideDictionaryPopup(point)) return;
        _captureRunner?.Start((svc, ct) => svc.CaptureHoverWithFeedbackAsync(point, ct), isHover: true, mode: UnfoldMode.Explain);
    }

    private bool IsPointInsideDictionaryPopup(ScreenPoint point) =>
        _dictionaryPopupManager is not null && _dictionaryPopupManager.IsPointInsideAnyPopup(point);

    private void OnSelectionLookupRequested()
    {
        if (_settingsStore is null) return;
        _modeSwitcherHost?.Close();
        _captureRunner?.StartRegion(RegionCaptureOverlayWindow.PickRegionAsync, _settingsStore.Current.ActiveMode);
    }

    private void OnCaptureCompleted(CaptureAttemptResult result, bool isHover, UnfoldMode mode)
    {
        CaptureContext? context = result.Succeeded ? result.Context : null;
        if (mode == UnfoldMode.Dictionary)
        {
            if (context is not null)
                _dictionaryPopupManager?.ShowRootLookup(context);
            else
                _dictionaryPopupManager?.ShowCaptureFailureNotice(result.FailureTitle, result.FailureGuidance, result.AnchorPoint, isHover);
            return;
        }

        if (context is not null)
            _popupStackManager?.ShowRootLookup(context);
        else
            _popupStackManager?.ShowCaptureFailureNotice(result.FailureTitle, result.FailureGuidance, result.AnchorPoint, isHover);
    }

    private void OnAskDeeperRequested(DeepChatContext context) => _windowHost?.OpenChatWindow(context, null);

    // Input monitor and tray events already arrive on the UI thread.
    private void OnModeSwitcherRequested(ScreenPoint point)
    {
        if (RegionCaptureOverlayWindow.IsOverlayActive) return;
        ToggleModeSwitcher(point, openedViaHoldKey: true);
    }

    private void OnModeSwitcherReleased() => _modeSwitcherHost?.HandleTriggerKeyReleased();

    private void OnTrayModeSwitcherRequested()
    {
        if (NativeMethods.GetCursorPos(out NativeMethods.POINT c)) ToggleModeSwitcher(new ScreenPoint(c.X, c.Y), openedViaHoldKey: false);
    }

    private void ToggleModeSwitcher(ScreenPoint anchor, bool openedViaHoldKey)
    {
        if (_exiting || _modeSwitcherHost is null) return;
        if (_modeSwitcherHost.IsOpen) { _modeSwitcherHost.Close(); return; }

        // Managers expose no "close all unpinned" call; Escape semantics are the closest public match.
        _dictionaryPopupManager?.DismissTopOrAll(false);
        _popupStackManager?.DismissTopOrAll(false);
        _modeSwitcherHost.Open(anchor, openedViaHoldKey);
    }

    private void OnEscapePressed()
    {
        if (_exiting) return;
        if (RegionCaptureOverlayWindow.IsOverlayActive) { RegionCaptureOverlayWindow.CancelActive(); return; }
        if (_modeSwitcherHost is not null && _modeSwitcherHost.IsOpen) { _modeSwitcherHost.Close(); return; }
        _dictionaryPopupManager?.DismissTopOrAll(false);
        _popupStackManager?.DismissTopOrAll(false);
    }

    private void OnOutsideClickDetected(ScreenPoint point)
    {
        if (_exiting || RegionCaptureOverlayWindow.IsOverlayActive) return;
        if (_modeSwitcherHost is not null && _modeSwitcherHost.TryHandleOutsideClick(point)) return;
        _dictionaryPopupManager?.HandleOutsideClick(point);
        _popupStackManager?.HandleOutsideClick(point);
    }

    private void OnActivateSettingsSignaled(object? state, bool timedOut)
    {
        if (!timedOut && !_exiting && !Dispatcher.HasShutdownStarted) _windowHost?.ShowSettingsWindow(0);
    }

    private void OnExitRequested() => RunOnUi(Shutdown);

    private void OnSettingsChanged(AppSettings updated)
    {
        if (_exiting) return;
        AppSettings? previous = Interlocked.Exchange(ref _lastSettings, updated);
        if (previous is null) return;

        if (updated.Appearance != previous.Appearance)
        {
            AppearanceSettings appearance = updated.Appearance;
            RunOnUi(() => ThemeApplicator.Apply(appearance));
        }

        if (updated.LocalAiPreset != previous.LocalAiPreset ||
            !string.Equals(updated.LocalAiCustomModelPath, previous.LocalAiCustomModelPath, StringComparison.Ordinal) ||
            updated.LocalAiPreferGpu != previous.LocalAiPreferGpu)
            _localAiServerClient?.UnloadNow();

        if (previous.ActiveMode != updated.ActiveMode)
        {
            UnfoldMode leftMode = previous.ActiveMode;
            RunOnUi(() => OnActiveModeLeft(leftMode));
            _windowHost?.ApplyModeIcon(updated.ActiveMode);
        }

        bool warmUpSettingChanged =
            (updated.ActiveMode == UnfoldMode.Explain && previous.ActiveMode != UnfoldMode.Explain) ||
            updated.Provider != previous.Provider ||
            !string.Equals(updated.EffortLevel, previous.EffortLevel, StringComparison.Ordinal) ||
            updated.SpeedTier != previous.SpeedTier ||
            !string.Equals(updated.ClaudeModel, previous.ClaudeModel, StringComparison.Ordinal);
        if (warmUpSettingChanged) TriggerBackgroundWarmUp();
    }

    private void OnActiveModeLeft(UnfoldMode leftMode)
    {
        _captureRunner?.CancelCurrent();
        switch (leftMode)
        {
            case UnfoldMode.Dictionary:
                // Closing cards first cancels in-flight lookups before their pack readers are released.
                _dictionaryPopupManager?.DismissTopOrAll(dismissAll: true);
                _dictionaryPackManager?.UnloadAllReaders();
                break;
            case UnfoldMode.Explain:
                _popupStackManager?.DismissTopOrAll(dismissAll: true);
                break;
        }
    }

    private void TriggerBackgroundWarmUp()
    {
        UnfoldLookupService? lookupService = _lookupService;
        CancellationTokenSource? shutdownCts = _shutdownCts;
        if (_exiting || lookupService is null || shutdownCts is null || _settingsStore?.Current.ActiveMode != UnfoldMode.Explain) return;

        CancellationToken ct;
        try { ct = shutdownCts.Token; }
        catch (ObjectDisposedException) { return; }
        if (ct.IsCancellationRequested) return;

        _ = Task.Run(async () =>
        {
            try { await lookupService.WarmUpAsync(ct).ConfigureAwait(false); }
            catch { }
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
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string entry = $"[{DateTimeOffset.Now:O}] {context}: {exception}{Environment.NewLine}{Environment.NewLine}";
            lock (_logLock) File.AppendAllText(ErrorLogPath, entry);
        }
        catch { }
    }

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess()) { if (!_exiting) action(); return; }
        if (!Dispatcher.HasShutdownStarted)
            _ = Dispatcher.BeginInvoke(new Action(() => { if (!_exiting) action(); }));
    }
}
