using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Capture;

public sealed class GlobalInputMonitor : IDisposable
{
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyUp = 0x0105;

    private const int MoveResetThresholdPx = 6;
    private const int InsidePopupSameSpotThresholdPx = 10;
    private const int SameSpotThresholdPx = 28;
    private const int OpenPopupSameSpotThresholdPx = 48;
    // Adjacent 14-16 px kanji are closer than the generic thresholds.
    private const int DictionarySameSpotThresholdPx = 10;

    private readonly SettingsStore _settingsStore;
    private readonly Func<ScreenPoint, bool> _isPointInsidePopup;
    private readonly Func<bool> _hasOpenPopups;
    private readonly Func<bool>? _isCaptureOverlayActive;
    private volatile AppSettings _cachedSettings;

    private Dispatcher? _dispatcher;
    private DispatcherTimer? _hoverTimer;
    private GlobalHotkeyHost? _hotkeyHost;
    // Binding snapshot of the active hold (null when released); boxed so the hook thread never sees a torn struct.
    private volatile StrongBox<HotkeyBinding>? _heldModeSwitcher;

    private Win32HookThread? _hookThread;

    private ScreenPoint? _pendingHoverPoint;
    private ScreenPoint? _lastTriggeredPoint;
    private bool _suppressHoverUntilModifierUp;
    private long _freshPressCount;
    private long _suppressedAtPress;
    private bool _started;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    private bool IsModeSwitcherHeld => _heldModeSwitcher is not null;

    public GlobalInputMonitor(
        SettingsStore settingsStore,
        Func<ScreenPoint, bool> isPointInsidePopup,
        Func<bool> hasOpenPopups,
        Func<bool>? isCaptureOverlayActive = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(isPointInsidePopup);
        ArgumentNullException.ThrowIfNull(hasOpenPopups);

        _settingsStore = settingsStore;
        _isPointInsidePopup = isPointInsidePopup;
        _hasOpenPopups = hasOpenPopups;
        _isCaptureOverlayActive = isCaptureOverlayActive;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _cachedSettings = _settingsStore.Current;
    }

    public event Action<ScreenPoint>? HoverTriggered;
    public event Action? SelectionLookupRequested;
    public event Action? EscapePressed;
    public event Action<ScreenPoint>? OutsideClickDetected;
    public event Action<ScreenPoint>? ModeSwitcherRequested;
    public event Action? ModeSwitcherReleased;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_started)
        {
            return;
        }

        _dispatcher = Dispatcher.CurrentDispatcher;
        _hoverTimer = new DispatcherTimer(DispatcherPriority.Input, _dispatcher);
        _hoverTimer.Tick += OnHoverTimerTick;

        _hotkeyHost = new GlobalHotkeyHost(HandleSelectionLookupPressed, HandleModeSwitcherPressed);
        RegisterHotkeys(_settingsStore.Current);

        _hookThread = new Win32HookThread(MouseHookCallback, KeyboardHookCallback);
        _hookThread.Start();

        _started = true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settingsStore.SettingsChanged -= OnSettingsChanged;

        if (_hoverTimer is not null)
        {
            _hoverTimer.Stop();
            _hoverTimer.Tick -= OnHoverTimerTick;
            _hoverTimer = null;
        }

        _hookThread?.Dispose();
        _hookThread = null;

        _hotkeyHost?.Dispose();
        _hotkeyHost = null;
    }

    // The host skips bindings that are already registered, so only changed shortcuts touch RegisterHotKey.
    private void RegisterHotkeys(AppSettings settings)
    {
        if (IsDisposed || _hotkeyHost is null)
        {
            return;
        }

        _hotkeyHost.RegisterSelectionLookup(
            ResolveBinding(settings.SelectionShortcutDisplay, AppSettings.DefaultSelectionShortcutDisplay));
        _hotkeyHost.RegisterModeSwitcher(
            ResolveBinding(settings.ModeSwitcherShortcut, HotkeyParser.DefaultModeSwitcherShortcut));
    }

    private static HotkeyBinding ResolveBinding(string shortcut, string defaultShortcut)
    {
        if (HotkeyParser.TryParse(shortcut, out HotkeyBinding binding) ||
            HotkeyParser.TryParse(defaultShortcut, out binding))
        {
            return binding;
        }

        throw new InvalidOperationException($"Default shortcut '{defaultShortcut}' must parse.");
    }

    private void HandleSelectionLookupPressed()
    {
        if (!IsDisposed)
        {
            // The hover modifier is often part of the shortcut and stays held past the capture.
            SetHoverSuppressed(IsHoverModifierDown(_settingsStore.Current.HoverModifier));
            SelectionLookupRequested?.Invoke();
        }
    }

    private void HandleModeSwitcherPressed(HotkeyBinding binding)
    {
        if (IsDisposed)
        {
            return;
        }

        // The hover modifier is often part of the combo; drop any lookup its keydown scheduled.
        ResetHoverTracking();
        var held = new StrongBox<HotkeyBinding>(binding);
        _heldModeSwitcher = held;
        ModeSwitcherRequested?.Invoke(GetCurrentCursorScreenPoint());

        // WM_HOTKEY is posted, so a quick tap can release before the hold was recorded and the hook missed it.
        if (!IsBindingDown(held.Value))
        {
            ReleaseModeSwitcher(held);
        }
    }

    private void ReleaseModeSwitcher(StrongBox<HotkeyBinding> held)
    {
        if (Interlocked.CompareExchange(ref _heldModeSwitcher, null, held) != held)
        {
            return;
        }

        _dispatcher?.BeginInvoke(DispatcherPriority.Input, new Action(RaiseModeSwitcherReleased));
    }

    private void RaiseModeSwitcherReleased()
    {
        if (!IsDisposed)
        {
            ModeSwitcherReleased?.Invoke();
        }
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        _cachedSettings = settings;
        _dispatcher?.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() => RegisterHotkeys(settings)));
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            Dispatcher? dispatcher = _dispatcher;
            if (nCode >= 0 && !IsDisposed && dispatcher is not null && lParam != IntPtr.Zero)
            {
                int message = unchecked((int)wParam.ToInt64());
                if (message == NativeMethods.WM_MOUSEMOVE)
                {
                    AppSettings settings = _cachedSettings;
                    if (!IsModeSwitcherHeld && IsHoverModifierDown(settings.HoverModifier))
                    {
                        NativeMethods.MSLLHOOKSTRUCT info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                        var point = new ScreenPoint(info.pt.X, info.pt.Y);
                        dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => HandleMouseMoveWithModifier(point)));
                    }
                }
                else if (message == NativeMethods.WM_LBUTTONDOWN || message == NativeMethods.WM_RBUTTONDOWN)
                {
                    NativeMethods.MSLLHOOKSTRUCT info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    var point = new ScreenPoint(info.pt.X, info.pt.Y);
                    dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => HandleMouseButtonDown(point)));
                }
            }
        }
        catch
        {
            // Never let a managed exception escape a Win32 hook callback on the hook thread.
        }

        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            Dispatcher? dispatcher = _dispatcher;
            if (nCode >= 0 && !IsDisposed && dispatcher is not null && lParam != IntPtr.Zero)
            {
                int message = unchecked((int)wParam.ToInt64());
                if (message == NativeMethods.WM_KEYDOWN || message == NativeMethods.WM_SYSKEYDOWN)
                {
                    NativeMethods.KBDLLHOOKSTRUCT info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    if (info.vkCode == NativeMethods.VK_ESCAPE)
                    {
                        dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(HandleEscapePressed));
                    }
                    else
                    {
                        AppSettings settings = _cachedSettings;
                        if (!IsModeSwitcherHeld && MatchesHoverModifier(info.vkCode, settings.HoverModifier))
                        {
                            // The hook runs before the async key state updates, so "already down" means auto repeat.
                            Action handler = HandleHoverModifierPressed;
                            if (!IsHoverModifierDown(settings.HoverModifier))
                            {
                                long press = Interlocked.Increment(ref _freshPressCount);
                                handler = () => HandleHoverModifierFreshPress(press);
                            }

                            dispatcher.BeginInvoke(DispatcherPriority.Input, handler);
                        }
                    }
                }
                else if (message == WmKeyUp || message == WmSysKeyUp)
                {
                    NativeMethods.KBDLLHOOKSTRUCT info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    StrongBox<HotkeyBinding>? held = _heldModeSwitcher;
                    if (held is not null &&
                        (info.vkCode == held.Value.VirtualKey || HotkeyParser.IsModifierVk(info.vkCode, held.Value.Modifiers)))
                    {
                        ReleaseModeSwitcher(held);
                    }

                    AppSettings settings = _cachedSettings;
                    if (MatchesHoverModifier(info.vkCode, settings.HoverModifier))
                    {
                        dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => SetHoverSuppressed(false)));
                    }
                }
            }
        }
        catch
        {
            // Never let a managed exception escape a Win32 hook callback on the hook thread.
        }

        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void HandleMouseMoveWithModifier(ScreenPoint point)
    {
        if (IsDisposed || _hoverTimer is null || IsModeSwitcherHeld)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        if (!IsHoverModifierDown(settings.HoverModifier))
        {
            ResetHoverTracking();
            return;
        }

        if (IsHoverSuppressed(settings.HoverModifier))
        {
            return;
        }

        if (_lastTriggeredPoint is not null &&
            ExceedsDistance(point, _lastTriggeredPoint, GetEffectiveSameSpotThresholdPx(point)))
        {
            _lastTriggeredPoint = null;
        }

        if (_lastTriggeredPoint is not null)
        {
            return;
        }

        if (_pendingHoverPoint is null || ExceedsDistance(point, _pendingHoverPoint, MoveResetThresholdPx))
        {
            _pendingHoverPoint = point;
            RestartHoverTimer(settings.HoverTriggerDelayMs);
            return;
        }

        if (!_hoverTimer.IsEnabled)
        {
            _pendingHoverPoint = point;
            RestartHoverTimer(settings.HoverTriggerDelayMs);
        }
    }

    // A fresh press proves the modifier was released even if its key up was missed (hook stall, focus change), unless
    // WM_HOTKEY ran ahead of this queued call and changed suppression after the hook counted the press.
    private void HandleHoverModifierFreshPress(long press)
    {
        if (IsDisposed)
        {
            return;
        }

        if (press > _suppressedAtPress)
        {
            SetHoverSuppressed(false);
        }

        HandleHoverModifierPressed();
    }

    private void HandleHoverModifierPressed()
    {
        if (IsDisposed || _hoverTimer is null || IsModeSwitcherHeld)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        if (IsHoverSuppressed(settings.HoverModifier))
        {
            return;
        }

        NativeMethods.POINT cursor = NativeMethods.GetCurrentCursorPos();
        var point = new ScreenPoint(cursor.X, cursor.Y);

        if (_lastTriggeredPoint is not null)
        {
            if (!ExceedsDistance(point, _lastTriggeredPoint, GetEffectiveSameSpotThresholdPx(point)))
            {
                return;
            }

            _lastTriggeredPoint = null;
        }

        // Ignore key auto-repeat while already waiting at the same spot.
        if (_hoverTimer.IsEnabled &&
            _pendingHoverPoint is not null &&
            !ExceedsDistance(point, _pendingHoverPoint, MoveResetThresholdPx))
        {
            return;
        }

        _pendingHoverPoint = point;
        RestartHoverTimer(settings.HoverTriggerDelayMs);
    }

    private void OnHoverTimerTick(object? sender, EventArgs e)
    {
        _hoverTimer?.Stop();

        if (IsDisposed || IsModeSwitcherHeld)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        if (!IsHoverModifierDown(settings.HoverModifier))
        {
            ResetHoverTracking();
            return;
        }

        if (IsHoverSuppressed(settings.HoverModifier))
        {
            return;
        }

        // The pending point can lag the cursor by MoveResetThresholdPx and hit a neighboring glyph.
        ScreenPoint point = GetCurrentCursorScreenPoint();

        if (_lastTriggeredPoint is not null &&
            !ExceedsDistance(point, _lastTriggeredPoint, GetEffectiveSameSpotThresholdPx(point)))
        {
            return;
        }

        _lastTriggeredPoint = point;
        HoverTriggered?.Invoke(point);
    }

    private void HandleMouseButtonDown(ScreenPoint point)
    {
        if (IsDisposed)
        {
            return;
        }

        if (_hasOpenPopups() && !_isPointInsidePopup(point))
        {
            OutsideClickDetected?.Invoke(point);
        }
    }

    private void HandleEscapePressed()
    {
        if (IsDisposed)
        {
            return;
        }

        if (_hasOpenPopups())
        {
            EscapePressed?.Invoke();
        }
    }

    private void RestartHoverTimer(int delayMs)
    {
        if (_hoverTimer is null)
        {
            return;
        }

        _hoverTimer.Stop();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _hoverTimer.Start();
    }

    private void ResetHoverTracking()
    {
        _hoverTimer?.Stop();
        _pendingHoverPoint = null;
        _lastTriggeredPoint = null;
    }

    private void SetHoverSuppressed(bool suppressed)
    {
        ResetHoverTracking();
        _suppressHoverUntilModifierUp = suppressed;
        _suppressedAtPress = Interlocked.Read(ref _freshPressCount);
    }

    // Region capture and its shortcut hold the hover modifier; ignore it until it is seen released.
    private bool IsHoverSuppressed(HoverModifierKey modifier)
    {
        bool modifierDown = IsHoverModifierDown(modifier);
        if (_isCaptureOverlayActive?.Invoke() == true)
        {
            SetHoverSuppressed(modifierDown);
            return true;
        }

        _suppressHoverUntilModifierUp &= modifierDown;
        return _suppressHoverUntilModifierUp;
    }

    private static ScreenPoint GetCurrentCursorScreenPoint()
    {
        NativeMethods.POINT cursor = NativeMethods.GetCurrentCursorPos();
        return new ScreenPoint(cursor.X, cursor.Y);
    }

    private static bool IsHoverModifierDown(HoverModifierKey modifier) => modifier switch
    {
        HoverModifierKey.Alt => NativeMethods.IsKeyDown(NativeMethods.VK_MENU),
        HoverModifierKey.Ctrl => NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL),
        HoverModifierKey.Shift => NativeMethods.IsKeyDown(NativeMethods.VK_SHIFT),
        _ => false
    };

    private static bool IsBindingDown(HotkeyBinding binding)
    {
        return NativeMethods.IsKeyDown((int)binding.VirtualKey) &&
            ((binding.Modifiers & NativeMethods.MOD_ALT) == 0 || NativeMethods.IsKeyDown(NativeMethods.VK_MENU)) &&
            ((binding.Modifiers & NativeMethods.MOD_CONTROL) == 0 || NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL)) &&
            ((binding.Modifiers & NativeMethods.MOD_SHIFT) == 0 || NativeMethods.IsKeyDown(NativeMethods.VK_SHIFT));
    }

    private static bool MatchesHoverModifier(uint vkCode, HoverModifierKey modifier) => modifier switch
    {
        HoverModifierKey.Alt => HotkeyParser.IsModifierVk(vkCode, NativeMethods.MOD_ALT),
        HoverModifierKey.Ctrl => HotkeyParser.IsModifierVk(vkCode, NativeMethods.MOD_CONTROL),
        HoverModifierKey.Shift => HotkeyParser.IsModifierVk(vkCode, NativeMethods.MOD_SHIFT),
        _ => false
    };

    private int GetEffectiveSameSpotThresholdPx(ScreenPoint point)
    {
        if (_isPointInsidePopup(point))
        {
            return InsidePopupSameSpotThresholdPx;
        }

        if (_settingsStore.Current.ActiveMode == UnfoldMode.Dictionary)
        {
            return DictionarySameSpotThresholdPx;
        }

        return _hasOpenPopups() ? OpenPopupSameSpotThresholdPx : SameSpotThresholdPx;
    }

    private static bool ExceedsDistance(ScreenPoint a, ScreenPoint b, int thresholdPx)
    {
        long dx = a.PhysicalX - b.PhysicalX;
        long dy = a.PhysicalY - b.PhysicalY;
        long limit = thresholdPx;
        return (dx * dx) + (dy * dy) > limit * limit;
    }
}
