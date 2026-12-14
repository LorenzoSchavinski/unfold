using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Overlays;

internal sealed class ModeSwitcherHost
{
    private readonly SettingsStore _settingsStore;
    private ModeSwitcherWindow? _activeSwitcher;

    public ModeSwitcherHost(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
    }

    public bool IsOpen => _activeSwitcher is not null;

    public bool ContainsPhysicalPoint(ScreenPoint point) =>
        _activeSwitcher is not null && _activeSwitcher.ContainsPhysicalPoint(point);

    public void Open(ScreenPoint anchor, bool openedViaHoldKey)
    {
        Close();

        var theme = ModeOverlayTheme.FromAppearance(_settingsStore.Current.Appearance);
        var switcher = new ModeSwitcherWindow(_settingsStore.Current.ActiveMode, theme);
        switcher.ModeCommitted += (mode, cardCenterPhysical) =>
        {
            Release(switcher);
            _settingsStore.Update(s => s with { ActiveMode = mode });
            // Rebuilt after the update so the toast reflects the appearance current at commit time.
            ModeToastWindow.ShowModeChanged(mode, cardCenterPhysical, ModeOverlayTheme.FromAppearance(_settingsStore.Current.Appearance));
        };
        switcher.Dismissed += () => Release(switcher);
        _activeSwitcher = switcher;
        switcher.OpenAt(anchor, openedViaHoldKey);
    }

    public void HandleTriggerKeyReleased() => _activeSwitcher?.HandleTriggerKeyReleased();

    // The global hook sees clicks even when Windows refused Activate(), so Deactivated alone cannot be trusted to dismiss.
    public bool TryHandleOutsideClick(ScreenPoint point)
    {
        if (_activeSwitcher is null || _activeSwitcher.ContainsPhysicalPoint(point)) return false;
        Close();
        return true;
    }

    public void Close()
    {
        ModeSwitcherWindow? switcher = _activeSwitcher;
        _activeSwitcher = null;
        switcher?.Cancel();
    }

    private void Release(ModeSwitcherWindow switcher)
    {
        if (ReferenceEquals(_activeSwitcher, switcher)) _activeSwitcher = null;
    }
}
