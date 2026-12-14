using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Capture;

public sealed class GlobalInputMonitor : IDisposable
{
    private const int HotkeyIdSelectionLookup = 1;
    private const uint VkU = 0x55;

    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyUp = 0x0105;

    private const uint VkLShift = 0xA0;
    private const uint VkRShift = 0xA1;
    private const uint VkLControl = 0xA2;
    private const uint VkRControl = 0xA3;
    private const uint VkLMenu = 0xA4;
    private const uint VkRMenu = 0xA5;

    private const int MoveResetThresholdPx = 6;
    private const int InsidePopupSameSpotThresholdPx = 10;
    private const int SameSpotThresholdPx = 28;
    private const int OpenPopupSameSpotThresholdPx = 48;
    // Adjacent 14-16 px kanji are closer than the generic thresholds.
    private const int DictionarySameSpotThresholdPx = 10;

    private static readonly IntPtr HwndMessage = new IntPtr(-3);

    private readonly SettingsStore _settingsStore;
    private readonly Func<ScreenPoint, bool> _isPointInsidePopup;
    private readonly Func<bool> _hasOpenPopups;
    private volatile AppSettings _cachedSettings;

    private Dispatcher? _dispatcher;
    private DispatcherTimer? _hoverTimer;
    private HwndSource? _hotkeySource;
    private bool _selectionHotkeyRegistered;

    private Win32HookThread? _hookThread;

    private ScreenPoint? _pendingHoverPoint;
    private ScreenPoint? _lastTriggeredPoint;
    private bool _started;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public GlobalInputMonitor(
        SettingsStore settingsStore,
        Func<ScreenPoint, bool> isPointInsidePopup,
        Func<bool> hasOpenPopups)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(isPointInsidePopup);
        ArgumentNullException.ThrowIfNull(hasOpenPopups);

        _settingsStore = settingsStore;
        _isPointInsidePopup = isPointInsidePopup;
        _hasOpenPopups = hasOpenPopups;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _cachedSettings = _settingsStore.Current;
    }

    public event Action<ScreenPoint>? HoverTriggered;
    public event Action? SelectionLookupRequested;
    public event Action? EscapePressed;
    public event Action<ScreenPoint>? OutsideClickDetected;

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

        CreateHotkeyWindow();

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

        if (_hotkeySource is not null)
        {
            IntPtr handle = _hotkeySource.Handle;
            if (_selectionHotkeyRegistered && handle != IntPtr.Zero)
            {
                NativeMethods.UnregisterHotKey(handle, HotkeyIdSelectionLookup);
                _selectionHotkeyRegistered = false;
            }

            _hotkeySource.RemoveHook(HotkeyWndProc);
            _hotkeySource.Dispose();
            _hotkeySource = null;
        }
    }

    private void CreateHotkeyWindow()
    {
        var parameters = new HwndSourceParameters("UnfoldGlobalInputMonitor")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage
        };

        _hotkeySource = new HwndSource(parameters);
        _hotkeySource.AddHook(HotkeyWndProc);

        uint modifiers = NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT;
        _selectionHotkeyRegistered = NativeMethods.RegisterHotKey(
            _hotkeySource.Handle,
            HotkeyIdSelectionLookup,
            modifiers,
            VkU);
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && !IsDisposed)
        {
            int hotkeyId = wParam.ToInt32();
            if (hotkeyId == HotkeyIdSelectionLookup)
            {
                handled = true;
                SelectionLookupRequested?.Invoke();
            }
        }

        return IntPtr.Zero;
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        _cachedSettings = settings;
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
                    if (IsHoverModifierDown(settings.HoverModifier))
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
                        if (MatchesHoverModifier(info.vkCode, settings.HoverModifier))
                        {
                            dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(HandleHoverModifierPressed));
                        }
                    }
                }
                else if (message == WmKeyUp || message == WmSysKeyUp)
                {
                    NativeMethods.KBDLLHOOKSTRUCT info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    AppSettings settings = _cachedSettings;
                    if (MatchesHoverModifier(info.vkCode, settings.HoverModifier))
                    {
                        dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(ResetHoverTracking));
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
        if (IsDisposed || _hoverTimer is null)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        if (!IsHoverModifierDown(settings.HoverModifier))
        {
            ResetHoverTracking();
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

    private void HandleHoverModifierPressed()
    {
        if (IsDisposed || _hoverTimer is null)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;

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

        if (IsDisposed)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        if (!IsHoverModifierDown(settings.HoverModifier))
        {
            ResetHoverTracking();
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

    private static bool MatchesHoverModifier(uint vkCode, HoverModifierKey modifier) => modifier switch
    {
        HoverModifierKey.Alt => vkCode == NativeMethods.VK_MENU || vkCode == VkLMenu || vkCode == VkRMenu,
        HoverModifierKey.Ctrl => vkCode == NativeMethods.VK_CONTROL || vkCode == VkLControl || vkCode == VkRControl,
        HoverModifierKey.Shift => vkCode == NativeMethods.VK_SHIFT || vkCode == VkLShift || vkCode == VkRShift,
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
