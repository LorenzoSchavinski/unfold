using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.Storage;
using Slot = Unfold.UI.Dictionary.DictionaryPopupSlot;

namespace Unfold.UI.Dictionary;

public sealed class DictionaryPopupManager : IDisposable
{
    private const int CursorWatchIntervalMs = 60;
    private const long AutoLockClickGraceMs = 450;
    private const double CardShadowMarginDip = 10.0;
    // Kanji child cards carry no capture, so their nested lookups name Unfold itself as the source.
    private const string PopupSourceAppTitle = "Unfold";
    private const string PopupCaptureSource = "Popup";
    // A hover notice sits under the cursor and hit tests as a popup, which suppresses hover capture until it closes.
    private static readonly TimeSpan HoverNoticeDuration = TimeSpan.FromMilliseconds(1200);

    private readonly SettingsStore _settings;
    private readonly DictionaryLookupService _lookup;
    private readonly List<Slot> _slots = new();
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromMilliseconds(CursorWatchIntervalMs) };
    private CancellationTokenSource? _rootCts;
    private Task _rootLookup = Task.CompletedTask;
    private bool _disposed;

    public DictionaryPopupManager(SettingsStore settingsStore, DictionaryLookupService lookupService)
    {
        _settings = settingsStore;
        _lookup = lookupService;
        _settings.SettingsChanged += OnSettings;
        _watchTimer.Tick += OnWatchTick;
    }

    public bool HasOpenPopups => _slots.Count > 0;

    // Cancel nulls _rootCts, so a cancelled lookup still finishing in the background does not count.
    private bool IsRootLookupPending => _rootCts is not null && !_rootLookup.IsCompleted;

    public bool IsPointInsideAnyPopup(ScreenPoint physicalPoint) =>
        _slots.Exists(s => s.Window.ContainsPhysicalPoint(physicalPoint));

    // Hover inside a card body belongs to that card: it opens a nested lookup for the text under the cursor or does nothing.
    public bool TryLookupWordInPopup(ScreenPoint physicalPoint)
    {
        if (_slots.FindLast(s => s.HitTest(physicalPoint, CardShadowMarginDip) == true) is not Slot slot) return false;
        if (!slot.IsNotice && slot.Window.TryGetLookupAtPhysicalPoint(physicalPoint, out CursorTextSpan? span, out string term))
            RequestWordChild(slot, span, term, physicalPoint);
        return true;
    }

    public void ShowRootLookup(CaptureContext context)
    {
        if (_disposed || (context.TriggerKind == CaptureTriggerKind.Hover && HasUnlockedRootFor(context))) return;

        _rootLookup = RunLookupAsync(() => _lookup.Lookup(context), Restart(ref _rootCts), fill =>
        {
            CloseUnpinnedAll();
            Present(AddSlot(null, context.Term, context, context.AnchorPoint), fill,
                s => PopupPositioner.ShowRoot(s.Window, context.AnchorPoint));
        }, static (s, result) => s.ShowLookupResult(result));
    }

    // A transient hover miss must not replace an open card or cancel a root lookup still in flight.
    public void ShowCaptureFailureNotice(string title, string guidance, ScreenPoint anchor, bool isHover = false)
    {
        if (_disposed) return;
        if (isHover && (IsRootLookupPending || _slots.Exists(static s => !s.IsNotice && !s.IsLocked))) return;

        Cancel(ref _rootCts);
        CloseUnpinnedAll();
        Present(AddSlot(null, title, null, anchor), s =>
        {
            s.ShowCaptureFailure(title, guidance);
            if (isHover) s.AutoDismissTimer.Interval = HoverNoticeDuration;
        }, s => PopupPositioner.ShowRoot(s.Window, anchor));
    }

    public void DismissTopOrAll(bool dismissAll = false)
    {
        CancelPendingLookups();
        if (_slots.Count == 0) return;
        if (dismissAll) { CloseSlotsWhere(static _ => true); return; }
        if (_slots.FindLast(static s => !s.IsLocked) is Slot top) CloseSlotAndUnpinnedDescendants(top);
    }

    public void HandleOutsideClick(ScreenPoint physicalPoint)
    {
        if (IsPointInsideAnyPopup(physicalPoint)) return;
        CancelPendingLookups();
        CloseUnpinnedAll();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cancel(ref _rootCts);
        _watchTimer.Stop();
        _watchTimer.Tick -= OnWatchTick;
        _settings.SettingsChanged -= OnSettings;
        CloseSlotsWhere(static _ => true);
    }

    // A lookup finishing after the user dismissed must not pop up late.
    private void CancelPendingLookups()
    {
        Cancel(ref _rootCts);
        foreach (Slot s in _slots) s.CancelChildLookup();
    }

    // Off the UI thread: first use lazily loads keys.bin.
    private async Task RunLookupAsync<T>(Func<T> work, CancellationToken ct, Action<Action<Slot>> open, Action<Slot, T> fill)
    {
        Action<Slot> apply;
        try { T result = await Task.Run(work, ct); apply = s => fill(s, result); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) { apply = s => s.ShowLookupFailure(ex.Message); }
        if (!_disposed && !ct.IsCancellationRequested) open(apply);
    }

    // The slot is already in _slots, so a UI failure here would leave an invisible card that blocks later hovers.
    private void Present(Slot s, Action<Slot> fill, Action<Slot> show)
    {
        try
        {
            fill(s);
            show(s);
            s.ScheduleClamp();
        }
        catch
        {
            CloseSlotAndUnpinnedDescendants(s);
            throw;
        }

        SyncWatch();
    }

    private void ApplyKanjiResult(Slot s, string kanji, DictionaryKanjiMatch? match, bool hasKanjiPack)
    {
        if (match is not null) s.Window.SetKanjiResult(match);
        else if (hasKanjiPack) s.ShowKanjiNotFound(kanji);
        else s.ShowNoKanjiPack();
    }

    // Only notices arm this timer, and notices always close on expiry.
    private void OnAutoDismissTick(object? sender, EventArgs e)
    {
        if (SlotOf(sender) is Slot s) CloseSlotAndUnpinnedDescendants(s);
    }

    private Slot AddSlot(Slot? parent, string query, CaptureContext? capture, ScreenPoint anchor)
    {
        var w = new DictionaryCardWindow(parent is null ? 0 : parent.Depth + 1);
        w.ApplyAppearance(_settings.Current.Appearance);
        var s = new Slot(w, parent, query, capture, anchor);
        s.LockTimer.Tick += OnLockTick;
        s.GraceTimer.Tick += OnGraceTick;
        s.AutoDismissTimer.Tick += OnAutoDismissTick;

        s.DragStart = () => { s.IsDragging = true; s.GraceTimer.Stop(); s.ClearHover(); };
        s.DragEnd = pt =>
        {
            s.IsDragging = false; s.ClampAnchor = pt; s.ScheduleClamp(); SyncWatch();
            if (!s.IsLocked && !s.IsNotice && _settings.Current.AutoPinEnabled &&
                s.IsInside(Cursor())) OnEnter(w);
        };

        w.KanjiHovered += OnKanjiHovered;
        w.KanjiClicked += OnKanjiClicked;
        w.LockToggleRequested += OnToggleLock;
        w.PointerEnteredCard += OnEnter;
        w.PointerLeftCard += OnLeave;
        w.DragStarted += s.DragStart;
        w.DragEnded += s.DragEnd;
        _slots.Add(s);
        return s;
    }

    private void OnKanjiHovered(DictionaryCardWindow w, string kanji, ScreenPoint pt)
    { if (SlotFor(w) is Slot parent) RequestKanjiChild(parent, kanji, pt); }

    private void OnKanjiClicked(DictionaryCardWindow w, string kanji, ScreenPoint pt)
    {
        if (SlotFor(w) is not Slot parent) return;
        if (!parent.IsLocked) { parent.SetLocked(); SyncWatch(); }
        RequestKanjiChild(parent, kanji, pt);
    }

    private void RequestKanjiChild(Slot parent, string kanji, ScreenPoint pt)
    {
        if (parent.Depth + 1 >= Math.Max(1, _settings.Current.MaxPopupDepth) || HasDirectChild(parent, kanji)) return;

        CloseUnpinnedDescendants(parent);
        // Pack check runs off the UI thread too, so a miss never triggers a rescan or lock wait there.
        _ = RunLookupAsync(() =>
        {
            var match = _lookup.LookupKanji(kanji);
            return (Match: match, HasKanjiPack: match is not null || _lookup.HasEnabledKanjiPack());
        }, parent.RestartChildLookup(), fill =>
        {
            if (!_slots.Contains(parent) || HasDirectChild(parent, kanji)) return;
            Present(AddSlot(parent, kanji, null, pt), fill,
                s => PopupPositioner.ShowChild(parent.Window, s.Window, pt));
        }, (s, r) => ApplyKanjiResult(s, kanji, r.Match, r.HasKanjiPack));
    }

    private void RequestWordChild(Slot parent, CursorTextSpan span, string term, ScreenPoint anchor)
    {
        if (parent.Window.TryActivateWordTab(term) || parent.Depth + 1 >= Math.Max(1, _settings.Current.MaxPopupDepth) ||
            string.Equals(term, parent.Query, StringComparison.OrdinalIgnoreCase) || HasDirectChild(parent, term)) return;

        parent.GraceTimer.Stop();
        var context = new CaptureContext(term, span.LineText, parent.Capture?.SourceAppTitle ?? PopupSourceAppTitle, anchor,
            CaptureTriggerKind.NestedTerm, CaptureSource: PopupCaptureSource, CursorSpan: span);
        _ = RunWordChildAsync(parent, context, term, anchor, parent.RestartChildLookup());
    }

    private async Task RunWordChildAsync(Slot parent, CaptureContext context, string term, ScreenPoint anchor, CancellationToken ct)
    {
        Action<Slot> apply;
        try
        {
            DictionaryLookupResult result = await Task.Run(() => _lookup.Lookup(context), ct);
            if (_disposed || ct.IsCancellationRequested || !_slots.Contains(parent) || IsDuplicateWordChild(parent, term, result))
                return;
            if (result.Matches.Count > 0 && parent.Window.TryActivateWordTab(result.Matches[0].MatchedSurface)) return;
            apply = s => s.ShowLookupResult(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (_disposed || ct.IsCancellationRequested || !_slots.Contains(parent) || HasDirectChild(parent, term))
                return;
            apply = s => s.ShowLookupFailure(ex.Message);
        }

        CloseUnpinnedDescendants(parent);
        Present(AddSlot(parent, term, context, anchor), apply,
            s => PopupPositioner.ShowChild(parent.Window, s.Window, anchor));
    }

    private bool IsDuplicateWordChild(Slot parent, string term, DictionaryLookupResult result)
    {
        if (HasDirectChild(parent, term)) return true;
        if (result.Matches.Count == 0) return false;

        DictionaryTermMatch primary = result.Matches[0];
        return IsSameOrDirectChild(parent, primary.MatchedSurface)
            || IsSameOrDirectChild(parent, primary.Expression);
    }

    private bool IsSameOrDirectChild(Slot parent, string query) =>
        query.Length > 0
        && (string.Equals(query, parent.Query, StringComparison.OrdinalIgnoreCase) || HasDirectChild(parent, query));

    private void OnToggleLock(DictionaryCardWindow w)
    {
        if (SlotFor(w) is not Slot s) return;
        if (s.IsLocked)
        {
            if (s.AutoLockedAtMs != 0 && Environment.TickCount64 - s.AutoLockedAtMs < AutoLockClickGraceMs) return;
            CloseSlotAndUnpinnedDescendants(s);
            return;
        }
        if (!s.IsNotice) { s.SetLocked(); SyncWatch(); }
    }

    private void OnSettings(AppSettings cfg)
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher dispatcher) return;
        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_disposed) return;
            foreach (Slot s in _slots) { s.Window.ApplyAppearance(cfg.Appearance); s.ScheduleClamp(); }
        }));
    }

    private void OnEnter(DictionaryCardWindow w)
    {
        if (SlotFor(w) is not Slot s || s.IsNotice || !s.Enter(Cursor())) return;
        if (s.IsLocked || s.IsDragging || !_settings.Current.AutoPinEnabled) return;
        s.LockWatch.Restart();
        s.LockTimer.Start();
    }

    private void OnLeave(DictionaryCardWindow w)
    {
        if (SlotFor(w) is not Slot s || s.IsNotice) return;
        s.ClearHover();
        if (!s.IsLocked && !s.IsDragging) s.RestartGrace();
    }

    private void OnLockTick(object? sender, EventArgs e)
    {
        if (SlotOf(sender) is not Slot s) return;
        if (!_settings.Current.AutoPinEnabled) { s.LockTimer.Stop(); s.Window.SetLockProgress(0); return; }
        if (s.IsNotice || s.IsLocked || s.IsDragging || !s.IsPointerInside) { s.LockTimer.Stop(); return; }
        if (!s.IsInside(Cursor())) { s.ClearHover(); s.RestartGrace(); return; }

        double progress = s.LockWatch.Elapsed.TotalMilliseconds / Math.Max(1, _settings.Current.HoverLockDelayMs);
        if (progress < 1.0) { s.Window.SetLockProgress(progress); return; }
        s.AutoLockedAtMs = Environment.TickCount64;
        s.SetLocked();
        SyncWatch();
    }

    private void OnGraceTick(object? sender, EventArgs e)
    {
        if (SlotOf(sender) is not Slot s) return;
        s.GraceTimer.Stop();
        if (s.IsLocked || s.IsNotice || s.IsDragging) return;

        ScreenPoint cursor = Cursor();
        s.UpdatePointerMovement(cursor);
        if (s.IsPointerInside && !s.IsInside(cursor)) s.IsPointerInside = false;
        if (IsEngaged(s, cursor)) return;

        Slot? parent = s.Parent;
        CloseSlotAndUnpinnedDescendants(s);
        for (Slot? a = parent; a is not null; a = a.Parent)
        {
            if (!_slots.Contains(a) || a.IsLocked || a.IsNotice || IsEngaged(a, cursor)) continue;
            a.ClearHover();
            a.RestartGrace();
        }
    }

    // Top-down so a higher card occludes hover on lower ones.
    private void OnWatchTick(object? sender, EventArgs e)
    {
        ScreenPoint cursor = Cursor();
        bool anyUnlocked = false, occluded = false;
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            Slot s = _slots[i];
            bool inside = s.IsInside(cursor);
            // An unmoved notice child counts as engaged and would hold its parent open.
            s.UpdatePointerMovement(cursor);
            if (!s.IsLocked && !s.IsNotice)
            {
                anyUnlocked = true;
                if (!s.IsDragging && s.IsPointerInside && !inside) s.ClearHover();
                else if (!s.IsDragging && s.AwaitsEntry && !occluded && s.HitTest(cursor, CardShadowMarginDip) == true) OnEnter(s.Window);
                if (IsEngaged(s, cursor)) s.GraceTimer.Stop();
                else if (!s.GraceTimer.IsEnabled) s.GraceTimer.Start();
            }
            occluded |= inside;
        }
        if (!anyUnlocked) _watchTimer.Stop();
    }

    private void SyncWatch()
    {
        if (_disposed || !_slots.Exists(static s => !s.IsLocked && !s.IsNotice)) _watchTimer.Stop();
        else if (!_watchTimer.IsEnabled) _watchTimer.Start();
    }

    private bool IsEngaged(Slot slot, ScreenPoint cursor) => slot.IsSelfEngaged(cursor) ||
        _slots.Exists(c => c.IsDescendantOf(slot) && (c.IsLocked || c.IsSelfEngaged(cursor)));

    private bool HasDirectChild(Slot parent, string query) =>
        _slots.Exists(s => ReferenceEquals(s.Parent, parent) && s.Query == query);

    // A repeated hover on the same span keeps the open card.
    private bool HasUnlockedRootFor(CaptureContext c) =>
        _slots.Exists(s => s is { Parent: null, IsLocked: false, IsNotice: false, Capture: { } e } &&
            string.Equals(e.SourceAppTitle, c.SourceAppTitle, StringComparison.OrdinalIgnoreCase) &&
            e.Term == c.Term && e.CursorSpan == c.CursorSpan);

    private static ScreenPoint Cursor() => PopupSlot.GetCursorPhysicalPoint();

    // Freed slots leave _slots, so membership is the liveness check.
    private Slot? SlotOf(object? timer) => timer is DispatcherTimer { Tag: Slot s } && _slots.Contains(s) ? s : null;
    private Slot? SlotFor(DictionaryCardWindow w) => _slots.Find(c => ReferenceEquals(c.Window, w));

    private static CancellationToken Restart(ref CancellationTokenSource? cts)
    { Cancel(ref cts); return (cts = new CancellationTokenSource()).Token; }

    private static void Cancel(ref CancellationTokenSource? cts) { cts?.Cancel(); cts?.Dispose(); cts = null; }

    private void CloseUnpinnedAll() => CloseSlotsWhere(static s => !s.IsLocked);
    private void CloseUnpinnedDescendants(Slot parent) => CloseSlotsWhere(s => !s.IsLocked && s.IsDescendantOf(parent));
    private void CloseSlotAndUnpinnedDescendants(Slot target) =>
        CloseSlotsWhere(s => ReferenceEquals(s, target) || (!s.IsLocked && s.IsDescendantOf(target)));

    private void CloseSlotsWhere(Predicate<Slot> shouldClose)
    {
        List<Slot> toClose = _slots.FindAll(shouldClose);
        if (toClose.Count == 0) return;
        _slots.RemoveAll(shouldClose);

        // Pinned orphans live on as roots.
        foreach (Slot s in _slots)
            if (s.Parent is { } p && !_slots.Contains(p)) { s.Parent = null; s.Depth = 0; }
        foreach (Slot s in toClose) FreeSlot(s);
        SyncWatch();
    }

    private void FreeSlot(Slot s)
    {
        DictionaryCardWindow w = s.Window;
        w.KanjiHovered -= OnKanjiHovered;
        w.KanjiClicked -= OnKanjiClicked;
        w.LockToggleRequested -= OnToggleLock;
        w.PointerEnteredCard -= OnEnter;
        w.PointerLeftCard -= OnLeave;
        w.DragStarted -= s.DragStart;
        w.DragEnded -= s.DragEnd;
        s.LockTimer.Tick -= OnLockTick;
        s.GraceTimer.Tick -= OnGraceTick;
        s.AutoDismissTimer.Tick -= OnAutoDismissTick;
        s.Dispose();
    }
}
