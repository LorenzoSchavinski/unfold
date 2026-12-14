using System;
using System.Windows.Interop;

namespace Unfold.Capture;

/// <summary>
/// Owns the message-only window that receives WM_HOTKEY and the RegisterHotKey slots for the app's global hotkeys.
/// Must be created, used, and disposed on the dispatcher thread that pumps its window.
/// </summary>
internal sealed class GlobalHotkeyHost : IDisposable
{
    private const int HotkeyIdSelectionLookup = 1;
    private const int HotkeyIdModeSwitcher = 2;

    private static readonly IntPtr HwndMessage = new IntPtr(-3);

    private readonly HwndSource _source;
    private readonly Action _selectionLookupPressed;
    private readonly Action<HotkeyBinding> _modeSwitcherPressed;

    // Set only after RegisterHotKey succeeds, so a failed attempt stays null and the next request retries it.
    private HotkeyBinding? _registeredSelectionLookup;
    private HotkeyBinding? _registeredModeSwitcher;
    private bool _disposed;

    public GlobalHotkeyHost(Action selectionLookupPressed, Action<HotkeyBinding> modeSwitcherPressed)
    {
        ArgumentNullException.ThrowIfNull(selectionLookupPressed);
        ArgumentNullException.ThrowIfNull(modeSwitcherPressed);

        _selectionLookupPressed = selectionLookupPressed;
        _modeSwitcherPressed = modeSwitcherPressed;

        var parameters = new HwndSourceParameters("UnfoldGlobalInputMonitor")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    public void RegisterSelectionLookup(HotkeyBinding binding) =>
        Register(HotkeyIdSelectionLookup, binding, ref _registeredSelectionLookup);

    public void RegisterModeSwitcher(HotkeyBinding binding) =>
        Register(HotkeyIdModeSwitcher, binding, ref _registeredModeSwitcher);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Unregister(HotkeyIdSelectionLookup, ref _registeredSelectionLookup);
        Unregister(HotkeyIdModeSwitcher, ref _registeredModeSwitcher);
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    private void Register(int id, HotkeyBinding binding, ref HotkeyBinding? registered)
    {
        if (_disposed || registered == binding)
        {
            return;
        }

        Unregister(id, ref registered);
        if (NativeMethods.RegisterHotKey(_source.Handle, id, binding.Modifiers | NativeMethods.MOD_NOREPEAT, binding.VirtualKey))
        {
            registered = binding;
        }
    }

    private void Unregister(int id, ref HotkeyBinding? registered)
    {
        if (registered is null)
        {
            return;
        }

        NativeMethods.UnregisterHotKey(_source.Handle, id);
        registered = null;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_HOTKEY || _disposed)
        {
            return IntPtr.Zero;
        }

        int hotkeyId = wParam.ToInt32();
        if (hotkeyId == HotkeyIdSelectionLookup)
        {
            handled = true;
            _selectionLookupPressed();
        }
        else if (hotkeyId == HotkeyIdModeSwitcher && _registeredModeSwitcher is HotkeyBinding binding)
        {
            // WM_HOTKEY is posted; one queued before a failed re-registration finds the slot empty and is dropped.
            handled = true;
            _modeSwitcherPressed(binding);
        }

        return IntPtr.Zero;
    }
}
