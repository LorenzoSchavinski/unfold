using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.Storage;
using Unfold.Services;
using Saving = Unfold.UI.Dictionary.DictionaryCardSaveHelper;
using Slot = Unfold.UI.Dictionary.DictionaryPopupSlot;

namespace Unfold.UI.Dictionary;

public sealed class DictionaryPopupManager : IDisposable
{
    private const int CursorWatchIntervalMs = 60;
    private const long AutoLockClickGraceMs = 450;
    private const double CardShadowMarginDip = 10.0;
    private const string PopupSourceAppTitle = "Unfold";
    private const string PopupCaptureSource = "Popup";
    private static readonly TimeSpan HoverNoticeDuration = TimeSpan.FromMilliseconds(1200);

    private readonly SettingsStore _settings;
    private readonly DictionaryLookupService _lookup;
    private readonly WordsStore _words;
    private readonly List<Slot> _slots = new();
    private readonly DictionaryReopenedCards _reopened = new();
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromMilliseconds(CursorWatchIntervalMs) };
    private CancellationTokenSource? _rootCts;
    private Task _rootLookup = Task.CompletedTask;
    private bool _disposed;

    public DictionaryPopupManager(SettingsStore settingsStore, DictionaryLookupService lookupService, WordsStore wordsStore)
    {
        _settings = settingsStore; _lookup = lookupService; _words = wordsStore;
        _settings.SettingsChanged += OnSettings; _words.Changed += OnWordsChanged; _watchTimer.Tick += OnWatchTick;
    }

    public bool HasOpenPopups => _slots.Count > 0;
    private bool IsRootLookupPending => _rootCts is not null && !_rootLookup.IsCompleted;

    public bool IsPointInsideAnyPopup(ScreenPoint physicalPoint) => _slots.Exists(s => s.Window.ContainsPhysicalPoint(physicalPoint));

    public bool TryLookupWordInPopup(ScreenPoint physicalPoint)
    {
        if (_slots.FindLast(s => s.HitTest(physicalPoint, CardShadowMarginDip) == true) is not Slot slot) return false;
        if (!slot.IsNotice && slot.Window.TryGetLookupAtPhysicalPoint(physicalPoint, out CursorTextSpan? span, out string term))
            RequestWordChild(slot, span, term, physicalPoint);
        return true;
    }

    public void ShowRootLookup(CaptureContext context)
    {
        if (_disposed || (context.TriggerKind == CaptureTriggerKind.Hover && _slots.HasUnlockedRootFor(context))) return;
        _rootLookup = RunLookupAsync(() => _lookup.Lookup(context), Restart(ref _rootCts), fill =>
        {
            CloseUnpinnedAll();
            Slot root = AddSlot(null, context.Term, context, context.AnchorPoint);
            Present(root, fill, s => PopupPositioner.ShowRoot(s.Window, context.AnchorPoint));
            Saving.RecordRecent(_words, root.Window, root.Capture);
        }, (s, result) => { s.ShowLookupResult(result); if (!s.IsNotice) OnLookupSuccess(s); });
    }

    public void ShowSavedPinnedCard(WordRecordHeader header, DictionarySnapshotPayload payload, ScreenPoint anchorPoint)
    {
        if (_disposed) return;
        if (_reopened.TryGet(header.Id, out Slot? open) && _slots.Contains(open))
        {
            var active = open.Window.TryBuildSnapshotRequest(WordCollectionKind.Saved, null);
            if (active is null || _words.ComputeDedupeKey(active) != header.DedupeKey)
            {
                open.CancelChildLookup();
                CloseUnpinnedChildren(open);
                RestoreSnapshot(open, header, payload);
                open.ScheduleClamp();
            }
            BringToFront(open);
            return;
        }

        Slot slot = AddSlot(null, header.Term, null, anchorPoint);
        _reopened.Track(header.Id, slot);
        Present(slot, s => RestoreSnapshot(s, header, payload), s => PopupPositioner.ShowRoot(s.Window, anchorPoint));
    }

    private void RestoreSnapshot(Slot slot, WordRecordHeader header, DictionarySnapshotPayload payload)
    {
        slot.Window.SetSavedSnapshot(payload);
        slot.SetLocked();
        Saving.RefreshSavedState(_words, slot.Window, null, header.DedupeKey);
        if (payload is { Kanji: null, KanjiTab: null }) _ = LoadKanjiTabAsync(slot, payload);
    }

    private async Task LoadKanjiTabAsync(Slot slot, DictionarySnapshotPayload payload)
    {
        try
        {
            var match = await Task.Run(() => _lookup.LookupFirstKanji(payload.Expression));
            if (match is not null && !_disposed && _slots.Contains(slot))
                slot.Window.AddKanjiTab(payload, DictionaryCardSnapshotHelper.SnapshotKanji(match));
        }
        catch (Exception ex) { AppErrorLog.Write("Dictionary.LoadKanjiTab", ex); }
    }

    public void ShowCaptureFailureNotice(string title, string guidance, ScreenPoint anchor, bool isHover = false)
    {
        if (_disposed || (isHover && (IsRootLookupPending || _slots.Exists(static s => !s.IsNotice && !s.IsLocked)))) return;
        Cancel(ref _rootCts); CloseUnpinnedAll();
        Present(AddSlot(null, title, null, anchor), s =>
        {
            s.ShowCaptureFailure(title, guidance); if (isHover) s.AutoDismissTimer.Interval = HoverNoticeDuration;
        }, s => PopupPositioner.ShowRoot(s.Window, anchor));
    }

    public void DismissTopOrAll(bool dismissAll = false)
    {
        CancelLookups();
        if (dismissAll) { CloseWhere(static _ => true); return; }
        if (_slots.FindLast(static s => !s.IsLocked) is Slot top) CloseBranch(top);
    }

    public void HandleOutsideClick(ScreenPoint physicalPoint)
    { if (!IsPointInsideAnyPopup(physicalPoint)) { CancelLookups(); CloseUnpinnedAll(); } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; Cancel(ref _rootCts); _watchTimer.Stop();
        _settings.SettingsChanged -= OnSettings; _words.Changed -= OnWordsChanged; _watchTimer.Tick -= OnWatchTick;
        _reopened.Clear(); CloseWhere(static _ => true);
    }

    private void CancelLookups()
    { Cancel(ref _rootCts); foreach (Slot s in _slots) s.CancelChildLookup(); }

    private async Task RunLookupAsync<T>(Func<T> work, CancellationToken ct, Action<Action<Slot>> open, Action<Slot, T> fill)
    {
        Action<Slot> apply;
        try { T result = await Task.Run(work, ct); apply = s => fill(s, result); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) { apply = s => s.ShowLookupFailure(ex.Message); }
        if (!_disposed && !ct.IsCancellationRequested) open(apply);
    }

    private void Present(Slot s, Action<Slot> fill, Action<Slot> show)
    {
        try { fill(s); show(s); s.ScheduleClamp(); }
        catch { CloseBranch(s); throw; }
        SyncWatch();
    }

    private void OnLookupSuccess(Slot s) => Saving.RefreshSavedState(_words, s.Window, s.Capture);

    private void OnAutoDismissTick(object? sender, EventArgs e)
    { if (SlotOf(sender) is Slot s) CloseBranch(s); }

    private Slot AddSlot(Slot? parent, string query, CaptureContext? capture, ScreenPoint anchor)
    {
        var w = new DictionaryCardWindow(parent is null ? 0 : parent.Depth + 1); w.ApplySettings(_settings.Current);
        var s = new Slot(w, parent, query, capture, anchor);
        s.LockTimer.Tick += OnLockTick; s.GraceTimer.Tick += OnGraceTick; s.AutoDismissTimer.Tick += OnAutoDismissTick;
        s.DragStart = () => { s.IsDragging = true; s.GraceTimer.Stop(); s.ClearHover(); };
        s.DragEnd = pt =>
        {
            s.IsDragging = false; s.ClampAnchor = pt; s.ScheduleClamp(); SyncWatch();
            if (!s.IsLocked && !s.IsNotice && _settings.Current.AutoPinEnabled && s.IsInside(Cursor())) OnEnter(w);
        };
        w.ActiveViewChanged += OnActiveViewChanged;
        w.LockToggleRequested += OnToggleLock; w.SaveToggleRequested += OnSaveToggle; w.RetrySaveRequested += OnRetrySave;
        w.PointerEnteredCard += OnEnter; w.PointerLeftCard += OnLeave; w.DragStarted += s.DragStart; w.DragEnded += s.DragEnd;
        _slots.Add(s);
        return s;
    }

    private void RequestWordChild(Slot parent, CursorTextSpan span, string term, ScreenPoint anchor)
    {
        if (parent.Window.TryActivateWordTab(term) || parent.Depth + 1 >= Math.Max(1, _settings.Current.MaxPopupDepth) ||
            string.Equals(term, parent.Query, StringComparison.OrdinalIgnoreCase) || _slots.HasDirectChild(parent, term)) return;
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
            if (_disposed || ct.IsCancellationRequested || !_slots.Contains(parent) || _slots.IsDuplicateWordChild(parent, term, result)) return;
            if (result.Matches.Count > 0 && parent.Window.TryActivateWordTab(result.Matches[0].MatchedSurface)) return;
            apply = s => { s.ShowLookupResult(result); if (!s.IsNotice) OnLookupSuccess(s); };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (_disposed || ct.IsCancellationRequested || !_slots.Contains(parent) || _slots.HasDirectChild(parent, term)) return;
            apply = s => s.ShowLookupFailure(ex.Message);
        }
        CloseUnpinnedChildren(parent);
        Slot child = AddSlot(parent, term, context, anchor);
        Present(child, apply, s => PopupPositioner.ShowChild(parent.Window, s.Window, anchor));
        Saving.RecordRecent(_words, child.Window, child.Capture);
    }

    private void OnToggleLock(DictionaryCardWindow w)
    {
        if (SlotFor(w) is not Slot s) return;
        if (s.IsLocked && (s.AutoLockedAtMs == 0 || Environment.TickCount64 - s.AutoLockedAtMs >= AutoLockClickGraceMs)) CloseBranch(s);
        else if (!s.IsLocked && !s.IsNotice) { s.SetLocked(); SyncWatch(); }
    }

    private void OnSaveToggle(DictionaryCardWindow window)
    {
        if (SlotFor(window) is { IsNotice: false } slot &&
            Saving.HandleSaveToggle(_words, window, slot.Capture) is SaveEntryIntent)
            CloseBranch(slot);
    }

    private void OnRetrySave(object? sender, EventArgs e)
    {
        if (sender is DictionaryCardWindow window && SlotFor(window) is { IsNotice: false } slot &&
            Saving.HandleRetrySave(_words, window) is SaveEntryIntent)
            CloseBranch(slot);
    }

    private void OnActiveViewChanged(DictionaryCardWindow w)
    { if (SlotFor(w) is Slot s && !s.IsNotice) { w.ShowSaveError(null); Saving.RefreshSavedState(_words, w, s.Capture); } }

    // Recent and Explain writes never change a dictionary card's saved state.
    private void OnWordsChanged(WordsChangedEventArgs e)
    {
        if (e.Collection == WordCollectionKind.Recent || e.Mode == UnfoldMode.Explain) return;
        DispatchUi(() => { foreach (Slot s in _slots) if (!s.IsNotice) Saving.RefreshSavedState(_words, s.Window, s.Capture); });
    }

    private void OnSettings(AppSettings cfg) => DispatchUi(() =>
    { foreach (Slot s in _slots) { s.Window.ApplySettings(cfg); s.ScheduleClamp(); } });

    private void DispatchUi(Action action)
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher d) return;
        d.BeginInvoke(DispatcherPriority.Normal, new Action(() => { if (!_disposed) action(); }));
    }

    private void OnEnter(DictionaryCardWindow w)
    {
        if (SlotFor(w) is not Slot s || s.IsNotice || !s.Enter(Cursor())) return;
        if (s.IsLocked || s.IsDragging || !_settings.Current.AutoPinEnabled) return;
        s.LockWatch.Restart(); s.LockTimer.Start();
    }

    private void OnLeave(DictionaryCardWindow w)
    {
        if (SlotFor(w) is not Slot s || s.IsNotice) return;
        s.ClearHover(); if (!s.IsLocked && !s.IsDragging) s.RestartGrace();
    }

    private void OnLockTick(object? sender, EventArgs e)
    {
        if (SlotOf(sender) is not Slot s) return;
        if (s.IsNotice || s.IsLocked || s.IsDragging || !s.IsPointerInside) { s.LockTimer.Stop(); return; }
        if (!_settings.Current.AutoPinEnabled) { s.LockTimer.Stop(); s.Window.SetLockProgress(0); return; }
        if (!s.IsInside(Cursor())) { s.ClearHover(); s.RestartGrace(); return; }
        double progress = s.LockWatch.Elapsed.TotalMilliseconds / Math.Max(1, _settings.Current.HoverLockDelayMs);
        if (progress < 1.0) { s.Window.SetLockProgress(progress); return; }
        s.AutoLockedAtMs = Environment.TickCount64; s.SetLocked(); SyncWatch();
    }

    private void OnGraceTick(object? sender, EventArgs e)
    {
        if (SlotOf(sender) is not Slot s) return;
        s.GraceTimer.Stop(); if (s.IsLocked || s.IsNotice || s.IsDragging) return;
        ScreenPoint cursor = Cursor();
        s.UpdatePointerMovement(cursor);
        if (s.IsPointerInside && !s.IsInside(cursor)) s.IsPointerInside = false;
        if (_slots.IsEngaged(s, cursor)) return;
        Slot? parent = s.Parent; CloseBranch(s);
        for (Slot? a = parent; a is not null; a = a.Parent)
        {
            if (!_slots.Contains(a) || a.IsLocked || a.IsNotice || _slots.IsEngaged(a, cursor)) continue;
            a.ClearHover(); a.RestartGrace();
        }
    }

    private void OnWatchTick(object? sender, EventArgs e)
    {
        ScreenPoint cursor = Cursor(); bool anyUnlocked = false, occluded = false;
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
                if (_slots.IsEngaged(s, cursor)) s.GraceTimer.Stop();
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

    private static ScreenPoint Cursor() => PopupSlot.GetCursorPhysicalPoint();
    private static void BringToFront(Slot s) { s.Window.Topmost = false; s.Window.Topmost = true; s.Window.Activate(); }
    private Slot? SlotOf(object? timer) => timer is DispatcherTimer { Tag: Slot s } && _slots.Contains(s) ? s : null;
    private Slot? SlotFor(DictionaryCardWindow w) => _slots.Find(c => ReferenceEquals(c.Window, w));

    private static CancellationToken Restart(ref CancellationTokenSource? cts)
    { Cancel(ref cts); return (cts = new CancellationTokenSource()).Token; }

    private static void Cancel(ref CancellationTokenSource? cts) { cts?.Cancel(); cts?.Dispose(); cts = null; }
    private void CloseUnpinnedAll() => CloseWhere(static s => !s.IsLocked);
    private void CloseUnpinnedChildren(Slot parent) => CloseWhere(s => !s.IsLocked && s.IsDescendantOf(parent));
    private void CloseBranch(Slot target) => CloseWhere(s => ReferenceEquals(s, target) || (!s.IsLocked && s.IsDescendantOf(target)));

    private void CloseWhere(Predicate<Slot> shouldClose)
    {
        List<Slot> toClose = _slots.FindAll(shouldClose); if (toClose.Count == 0) return;
        _slots.RemoveAll(shouldClose);
        foreach (Slot s in _slots) if (s.Parent is { } p && !_slots.Contains(p)) { s.Parent = null; s.Depth = 0; }
        foreach (Slot s in toClose) FreeSlot(s);
        SyncWatch();
    }

    private void FreeSlot(Slot s)
    {
        DictionaryCardWindow w = s.Window;
        w.ActiveViewChanged -= OnActiveViewChanged;
        w.LockToggleRequested -= OnToggleLock; w.SaveToggleRequested -= OnSaveToggle; w.RetrySaveRequested -= OnRetrySave;
        w.PointerEnteredCard -= OnEnter; w.PointerLeftCard -= OnLeave; w.DragStarted -= s.DragStart; w.DragEnded -= s.DragEnd;
        s.LockTimer.Tick -= OnLockTick; s.GraceTimer.Tick -= OnGraceTick; s.AutoDismissTimer.Tick -= OnAutoDismissTick;
        _reopened.Forget(s); s.Dispose();
    }
}
