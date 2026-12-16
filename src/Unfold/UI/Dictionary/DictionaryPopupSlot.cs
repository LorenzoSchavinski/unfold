using System;
using System.Threading;
using System.Windows.Threading;
using Unfold.Dictionary;
using Unfold.Models;

namespace Unfold.UI.Dictionary;

// One open dictionary card: its window, content, hover/lock state, timers, and hit geometry.
internal sealed class DictionaryPopupSlot : PopupInteraction<DictionaryPopupSlot, DictionaryCard>, IDisposable
{
    private const int NoPacksNoticeDurationMs = 4500;
    private const int NotFoundNoticeDurationMs = 2600;

    private CancellationTokenSource? _childCts;
    private bool _disposed;

    public DictionaryPopupSlot(CardWindow<DictionaryCard> window, DictionaryPopupSlot? parent, string query, CaptureContext? capture, ScreenPoint anchor)
        : base(window, anchor)
    {
        Parent = parent;
        Query = query;
        Capture = capture;
        ClampAnchor = anchor;
        HoverLockTimer.Tag = DismissGraceTimer.Tag = AutoDismissTimer.Tag = this;
        Card.ContentChanged += OnContentChanged;
    }

    public string Query { get; }
    public CaptureContext? Capture { get; }
    public ScreenPoint ClampAnchor { get; set; }
    public DispatcherTimer AutoDismissTimer { get; } = new();
    public Action? DragStart { get; set; }
    public Action<ScreenPoint>? DragEnd { get; set; }
    public void ShowLookupResult(DictionaryLookupResult result)
    {
        if (!result.HasEnabledPacks)
            ShowNotice("No dictionary installed",
                "Open Settings → General → Dictionaries to download a starter pack or add a Yomitan .zip.", NoPacksNoticeDurationMs);
        else if (!result.HasAnyResult)
            ShowNotice(result.QueryDisplay, "No entry found in installed dictionaries.", NotFoundNoticeDurationMs);
        else
            Card.SetLookupResult(result);
    }

    public void ShowLookupFailure(string message) => ShowNotice("Dictionary lookup failed", message, PopupHoverTracker.FailureNoticeDurationMs);

    public void ShowCaptureFailure(string title, string guidance) => ShowNotice(title, guidance, PopupHoverTracker.FailureNoticeDurationMs);

    // Notice status is set only here so every notice card is excluded from hover locking.
    private void ShowNotice(string title, string guidance, int durationMs)
    {
        IsTransientNotice = true;
        Card.SetNotice(title, guidance);
        AutoDismissTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
        AutoDismissTimer.Start();
    }

    // Restarting the token drops stale requests from quick hovers.
    public CancellationToken RestartChildLookup()
    {
        CancelChildLookup();
        return (_childCts = new CancellationTokenSource()).Token;
    }

    public void CancelChildLookup()
    {
        _childCts?.Cancel();
        _childCts?.Dispose();
        _childCts = null;
    }

    public void ScheduleClamp() =>
        Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_disposed) PopupPositioner.ClampToMonitor(Window, ClampAnchor);
        }));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Card.ContentChanged -= OnContentChanged;
        StopAllTimers();
        AutoDismissTimer.Stop();
        CancelChildLookup();
        Window.Close();
    }

    // Switching candidate surfaces or toggling the Kanji pill resizes the card.
    private void OnContentChanged(LookupCard _) => ScheduleClamp();

}
