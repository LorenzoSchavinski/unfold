using System;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using Unfold.Models;

namespace Unfold.UI;

internal abstract class PopupInteraction<TSlot, TCard>(CardWindow<TCard> window, ScreenPoint anchor)
    where TSlot : PopupInteraction<TSlot, TCard>
    where TCard : LookupCard, new()
{
    public CardWindow<TCard> Window { get; } = window;
    public TCard Card => Window.Card;
    public ScreenPoint AnchorPoint { get; } = anchor;
    public TSlot? Parent { get; set; }
    public int Depth { get; set; } = window.Depth;
    public bool IsTransientNotice { get; protected set; }
    public bool IsDragging { get; set; }
    public bool IsLocked => Card.IsLocked;
    public long AutoLockedAtMs { get; set; }
    public event EventHandler? HoverLockFrame;
    public DispatcherTimer DismissGraceTimer { get; } = new() { Interval = PopupHoverTracker.DismissGrace };
    public Stopwatch HoverLockStopwatch { get; } = new();
    public bool IsPointerInside { get; set; }
    public bool HasPointerEntered { get; set; }
    public ScreenPoint InitialCursorPoint { get; } = PopupSlot.GetCursorPhysicalPoint();
    public bool HasPointerMoved { get; set; }
    // Covers a card spawned under a still cursor whose entry becomes real once the pointer moves.
    public bool AwaitsEntry => !IsPointerInside || (HasPointerMoved && !HasPointerEntered);
    public bool IsDismissGraceRunning => DismissGraceTimer.IsEnabled;

    public void StartHoverLock()
    {
        if (!HoverLockStopwatch.IsRunning) CompositionTarget.Rendering += OnRendering;
        HoverLockStopwatch.Restart();
    }

    private void OnRendering(object? sender, EventArgs e) => HoverLockFrame?.Invoke(this, e);

    public void StopHoverLock()
    {
        if (!HoverLockStopwatch.IsRunning) return;
        CompositionTarget.Rendering -= OnRendering;
        HoverLockStopwatch.Stop();
    }

    public void RestartDismissGrace()
    {
        DismissGraceTimer.Stop();
        DismissGraceTimer.Start();
    }

    public void StopDismissGrace() => DismissGraceTimer.Stop();

    public void StopAllTimers()
    {
        StopHoverLock();
        DismissGraceTimer.Stop();
    }

    public void DetachFromParent()
    {
        Parent = null;
        Depth = 0;
    }

    public void SetLocked(bool locked)
    {
        StopAllTimers();
        Card.SetLocked(locked);
        Card.SetLockProgress(0);
    }
}
