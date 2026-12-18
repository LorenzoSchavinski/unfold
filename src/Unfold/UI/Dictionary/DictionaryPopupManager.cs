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
using static Unfold.UI.PopupHoverTracker<Unfold.UI.Dictionary.DictionaryPopupSlot, Unfold.UI.Dictionary.DictionaryCard>;

namespace Unfold.UI.Dictionary;

public sealed class DictionaryPopupManager : IDisposable
{
    private const string PopupSourceAppTitle = "Unfold";
    private const string PopupCaptureSource = "Popup";
    private static readonly TimeSpan HoverNoticeDuration = TimeSpan.FromMilliseconds(1200);

    private readonly SettingsStore _settings;
    private readonly DictionaryLookupService _lookup;
    private readonly WordsStore _words;
    private readonly List<Slot> _slots = new();
    private readonly DictionaryReopenedCards _reopened = new();
    private readonly DispatcherTimer _watchTimer = new() { Interval = PopupHoverTracker.WatchInterval };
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
        if (_slots.FindLast(s => s.Window.ContainsVisiblePoint(physicalPoint)) is not Slot slot) return false;
        if (!slot.IsTransientNotice && DictionaryCardHitTester.TryGetLookupAtPhysicalPoint(slot.Card, physicalPoint, out CursorTextSpan? span, out string term))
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
            Saving.RecordRecent(_words, root.Card, root.Capture);
        }, (s, result) => { s.ShowLookupResult(result); if (!s.IsTransientNotice) OnLookupSuccess(s); });
    }

    public void ShowSavedPinnedCard(WordRecordHeader header, DictionarySnapshotPayload payload, ScreenPoint anchorPoint)
    {
        if (_disposed) return;
        if (_reopened.TryGet(header.Id, out Slot? open) && _slots.Contains(open))
        {
            var active = open.Card.TryBuildSnapshotRequest(WordCollectionKind.Saved, null);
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
        slot.Card.SetSavedSnapshot(payload, deferWordTabs: true);
        slot.SetLocked(true);
        Saving.RefreshSavedState(_words, slot.Card, null, header.DedupeKey);
        if (payload.Kanji is null) _ = LoadAlternativesAsync(slot, payload);
    }

    private async Task LoadAlternativesAsync(Slot slot, DictionarySnapshotPayload payload)
    {
        DictionaryLookupResult result;
        DictionaryKanjiMatch? kanji;
        try
        {
            (result, kanji) = await Task.Run(() =>
                (_lookup.Lookup(payload.InflectionSurface ?? payload.Expression),
                 payload.KanjiTab is null ? _lookup.LookupFirstKanji(payload.Expression) : null));
        }
        catch (Exception ex)
        {
            AppErrorLog.Write("Dictionary.LoadAlternatives", ex);
            result = DictionaryLookupResult.NoPacks(payload.Expression);
            kanji = null;
        }
        if (!_disposed && _slots.Contains(slot))
            slot.Card.AddAlternatives(payload, result, kanji);
    }

    public void ShowCaptureFailureNotice(string title, string guidance, ScreenPoint anchor, bool isHover = false)
    {
        if (_disposed || (isHover && (IsRootLookupPending || _slots.Exists(static s => !s.IsTransientNotice && !s.IsLocked)))) return;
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

    private void OnLookupSuccess(Slot s) => Saving.RefreshSavedState(_words, s.Card, s.Capture);

    private void OnAutoDismissTick(object? sender, EventArgs e)
    { if (SlotOf(sender) is Slot s) CloseBranch(s); }

    private Slot AddSlot(Slot? parent, string query, CaptureContext? capture, ScreenPoint anchor)
    {
        var window = new CardWindow<DictionaryCard>(parent is null ? 0 : parent.Depth + 1);
        window.Card.ApplySettings(_settings.Current);
        DictionaryCard w = window.Card;
        var s = new Slot(window, parent, query, capture, anchor);
        s.HoverLockFrame += OnLockFrame; s.DismissGraceTimer.Tick += OnGraceTick; s.AutoDismissTimer.Tick += OnAutoDismissTick;
        s.DragStart = () => { s.IsDragging = true; s.DismissGraceTimer.Stop(); ClearHover(s); };
        s.DragEnd = pt =>
        {
            s.IsDragging = false; s.ClampAnchor = pt; s.ScheduleClamp(); SyncWatch();
            if (!s.IsLocked && !s.IsTransientNotice && _settings.Current.AutoPinEnabled && IsPointerInsideSlot(s, Cursor())) OnEnter(w);
        };
        w.ActiveViewChanged += OnActiveViewChanged;
        w.LockToggleRequested += OnToggleLock; w.SaveToggleRequested += OnSaveToggle; w.RetrySaveRequested += OnRetrySave;
        w.PointerEnteredCard += OnEnter; w.PointerLeftCard += OnLeave; w.DragStarted += s.DragStart; w.DragEnded += s.DragEnd;
        _slots.Add(s);
        return s;
    }

    private void RequestWordChild(Slot parent, CursorTextSpan span, string term, ScreenPoint anchor)
    {
        if (parent.Card.TryActivateWordTab(term) || parent.Depth + 1 >= Math.Max(1, _settings.Current.MaxPopupDepth) ||
            string.Equals(term, parent.Query, StringComparison.OrdinalIgnoreCase) || _slots.HasDirectChild(parent, term)) return;
        parent.DismissGraceTimer.Stop();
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
            if (result.Matches.Count > 0 && parent.Card.TryActivateWordTab(result.Matches[0].MatchedSurface)) return;
            apply = s => { s.ShowLookupResult(result); if (!s.IsTransientNotice) OnLookupSuccess(s); };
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
        Saving.RecordRecent(_words, child.Card, child.Capture);
    }

    private void OnToggleLock(LookupCard w)
    {
        if (SlotFor(w) is not Slot s) return;
        if (s.IsLocked && PopupHoverTracker.CanUnpin(s.AutoLockedAtMs)) CloseBranch(s);
        else if (!s.IsLocked && !s.IsTransientNotice) { s.SetLocked(true); SyncWatch(); }
    }

    private void OnSaveToggle(LookupCard card)
    {
        if (SlotFor(card) is { IsTransientNotice: false } slot &&
            Saving.HandleSaveToggle(_words, slot.Card, slot.Capture) is SaveEntryIntent)
            CloseBranch(slot);
    }

    private void OnRetrySave(object? sender, EventArgs e)
    {
        if (sender is DictionaryCard window && SlotFor(window) is { IsTransientNotice: false } slot &&
            Saving.HandleRetrySave(_words, window) is SaveEntryIntent)
            CloseBranch(slot);
    }

    private void OnActiveViewChanged(DictionaryCard w)
    { if (SlotFor(w) is Slot s && !s.IsTransientNotice) { w.ShowWriteError(null); Saving.RefreshSavedState(_words, w, s.Capture); } }

    // Recent and Explain writes never change a dictionary card's saved state.
    private void OnWordsChanged(WordsChangedEventArgs e)
    {
        if (e.Collection == WordCollectionKind.Recent || e.Mode == UnfoldMode.Explain) return;
        DispatchUi(() => { foreach (Slot s in _slots) if (!s.IsTransientNotice) Saving.RefreshSavedState(_words, s.Card, s.Capture); });
    }

    private void OnSettings(AppSettings cfg) => DispatchUi(() =>
    { foreach (Slot s in _slots) { s.Card.ApplySettings(cfg); s.ScheduleClamp(); } });

    private void DispatchUi(Action action)
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher d) return;
        d.BeginInvoke(DispatcherPriority.Normal, new Action(() => { if (!_disposed) action(); }));
    }

    private void OnEnter(LookupCard w)
    {
        if (SlotFor(w) is Slot s) BeginHover(s, _settings.Current.AutoPinEnabled);
    }

    private void OnLeave(LookupCard w)
    {
        if (SlotFor(w) is Slot s) EndHover(s);
    }

    private void OnLockFrame(object? sender, EventArgs e)
    {
        if (sender is not Slot s) return;
        if (AdvanceHoverLock(s, _settings.Current)) SyncWatch();
    }

    private void OnGraceTick(object? sender, EventArgs e)
    {
        if (SlotOf(sender) is Slot s) ProcessDismissGrace(_slots, s, CloseBranch);
    }

    private void OnWatchTick(object? sender, EventArgs e)
    {
        if (_disposed || !WatchPass(_slots, OnEnter)) _watchTimer.Stop();
    }

    private void SyncWatch()
    {
        if (_disposed || !HasUnlockedSlot(_slots)) _watchTimer.Stop();
        else if (!_watchTimer.IsEnabled) _watchTimer.Start();
    }

    private static ScreenPoint Cursor() => PopupSlot.GetCursorPhysicalPoint();
    private static void BringToFront(Slot s) { s.Window.Topmost = false; s.Window.Topmost = true; s.Window.Activate(); }
    private Slot? SlotOf(object? timer) => timer is DispatcherTimer { Tag: Slot s } && _slots.Contains(s) ? s : null;
    private Slot? SlotFor(LookupCard w) => _slots.Find(c => ReferenceEquals(c.Card, w));

    private static CancellationToken Restart(ref CancellationTokenSource? cts)
    { Cancel(ref cts); return (cts = new CancellationTokenSource()).Token; }

    private static void Cancel(ref CancellationTokenSource? cts) { cts?.Cancel(); cts?.Dispose(); cts = null; }
    private void CloseUnpinnedAll() => CloseWhere(static s => !s.IsLocked);
    private void CloseUnpinnedChildren(Slot parent) => CloseWhere(s => !s.IsLocked && IsDescendantOf(s, parent));
    private void CloseBranch(Slot target) => CloseWhere(s => ReferenceEquals(s, target) || (!s.IsLocked && IsDescendantOf(s, target)));

    private void CloseWhere(Predicate<Slot> shouldClose) =>
        CloseMatching(_slots, shouldClose, FreeSlot, SyncWatch);

    private void FreeSlot(Slot s)
    {
        DictionaryCard w = s.Card;
        w.ActiveViewChanged -= OnActiveViewChanged;
        w.LockToggleRequested -= OnToggleLock; w.SaveToggleRequested -= OnSaveToggle; w.RetrySaveRequested -= OnRetrySave;
        w.PointerEnteredCard -= OnEnter; w.PointerLeftCard -= OnLeave; w.DragStarted -= s.DragStart; w.DragEnded -= s.DragEnd;
        s.HoverLockFrame -= OnLockFrame; s.DismissGraceTimer.Tick -= OnGraceTick; s.AutoDismissTimer.Tick -= OnAutoDismissTick;
        _reopened.Forget(s); s.Dispose();
    }
}
