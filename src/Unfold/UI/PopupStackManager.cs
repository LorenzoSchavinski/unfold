using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;
using static Unfold.UI.PopupCardLayoutHelper;
using static Unfold.UI.PopupHoverTracker;
using static Unfold.UI.PopupSlot;
using static Unfold.UI.PopupWebSearchHelper;

namespace Unfold.UI;

public sealed class PopupStackManager : IDisposable
{
    private const int HoverLockTickIntervalMs = 25;
    private const int DismissGraceDelayMs = 280;
    private const int CursorWatchIntervalMs = 60;
    private const int CaptureNoticeDurationMs = 3200;
    private const long AutoLockClickGraceMs = 450;

    private readonly SettingsStore _settings;
    private readonly UnfoldLookupService _lookup;
    private readonly WordsStore _words;
    private readonly TranslationService _translator;
    private readonly ChatHistoryStore? _chatHistory;
    private readonly List<PopupSlot> _slots = new();
    private readonly Dictionary<PopupSlot, CancellationTokenSource> _lookupCts = new();
    private readonly Dictionary<PopupSlot, HashSet<string>> _recordIds = new();
    private readonly HashSet<PopupSlot> _openedFromWords = new();
    private readonly Dictionary<PopupSlot, PendingWrite> _failedWrites = new();
    private readonly LookupHost _lookupHost;
    private readonly DispatcherTimer _watchTimer;
    private AppSettings _applied;
    private bool _disposed;

    public PopupStackManager(
        SettingsStore settingsStore, UnfoldLookupService lookupService, WordsStore wordsStore,
        TranslationService translationService, ChatHistoryStore? chatHistoryStore = null)
    {
        _settings = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _lookup = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        _words = wordsStore ?? throw new ArgumentNullException(nameof(wordsStore));
        _translator = translationService ?? throw new ArgumentNullException(nameof(translationService));
        _chatHistory = chatHistoryStore;
        _lookupHost = new LookupHost(
            _settings, _words, _lookup, _chatHistory, _lookupCts, _recordIds, _openedFromWords, () => _disposed, IsLive, Clamp, SyncWatch);
        _applied = _settings.Current;
        _settings.SettingsChanged += OnSettings;
        _words.Changed += OnWordsChanged;
        if (_chatHistory is not null) _chatHistory.Changed += OnChatHistoryChanged;

        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(CursorWatchIntervalMs) };
        _watchTimer.Tick += OnWatchTick;
    }

    public bool HasOpenPopups => _slots.Count > 0;

    public event Action<DeepChatContext>? AskDeeperRequested;

    public bool IsPointInsideAnyPopup(ScreenPoint physicalPoint)
    {
        if (_disposed) return false;
        for (int i = 0; i < _slots.Count; i++)
            if (_slots[i].Window.ContainsPhysicalPoint(physicalPoint)) return true;
        return false;
    }

    public bool TryLookupWordInPopup(ScreenPoint physicalPoint) =>
        PopupWebSearchHelper.TryLookupWordInPopup(_disposed, _slots, physicalPoint, OpenChild);

    public void ShowRootLookup(CaptureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_disposed || (context.TriggerKind == CaptureTriggerKind.Hover && HasUnlockedRootFor(_slots, context))) return;
        CloseUnpinnedAll();
        PopupSlot s = NewSlot(null, 0, context, context.AnchorPoint);
        _slots.Add(s);
        LoadOrApplyCached(_lookupHost, s, () => PopupPositioner.ShowRoot(s.Window, context.AnchorPoint));
    }

    public void ShowSavedPinnedCard(WordRecordHeader header, ExplainSnapshotPayload payload, ScreenPoint anchorPoint)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(payload.DisplayedDefinition);
        ArgumentNullException.ThrowIfNull(anchorPoint);
        if (_disposed) return;
        CloseSlotsWhere(static s => s.IsTransientNotice);
        ShowSavedPinned(_lookupHost, _slots, ctx => NewSlot(null, 0, ctx, anchorPoint), header, payload, anchorPoint);
    }

    public void ShowCaptureFailureNotice(string title, string guidance, ScreenPoint anchor, bool isHover = false)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (_disposed || (isHover && _slots.Exists(static s => !s.IsTransientNotice && !s.IsLocked))) return;

        CloseUnpinnedAll();
        string t = title ?? string.Empty;
        string g = guidance ?? string.Empty;
        PopupSlot s = NewSlot(null, 0, new CaptureContext(t, g, "Unfold", anchor, CaptureTriggerKind.Selection), anchor, true);
        s.Window.SetNotice(t, g);
        _slots.Add(s);
        PopupPositioner.ShowRoot(s.Window, anchor);
        s.StartAutoDismiss(TimeSpan.FromMilliseconds(CaptureNoticeDurationMs), () =>
        { if (!_disposed && _slots.Contains(s)) CloseSlotAndUnpinnedDescendants(s); });
        SyncWatch();
    }

    public void DismissTopOrAll(bool dismissAll = false)
    {
        if (_disposed || _slots.Count == 0) return;
        if (dismissAll) { CloseAllSlots(); return; }
        for (int i = _slots.Count - 1; i >= 0; i--)
            if (!_slots[i].IsLocked) { CloseSlotAndUnpinnedDescendants(_slots[i]); return; }
    }

    public void HandleOutsideClick(ScreenPoint physicalPoint)
    {
        if (_disposed || _slots.Count == 0 || IsPointInsideAnyPopup(physicalPoint)) return;
        CloseUnpinnedAll();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watchTimer.Stop();
        _watchTimer.Tick -= OnWatchTick;
        _settings.SettingsChanged -= OnSettings;
        _words.Changed -= OnWordsChanged;
        if (_chatHistory is not null) _chatHistory.Changed -= OnChatHistoryChanged;
        CloseAllSlots();
    }

    private PopupSlot NewSlot(PopupSlot? parent, int depth, CaptureContext ctx, ScreenPoint anchor, bool isTransientNotice = false)
    {
        var w = new PopupCardWindow(depth);
        w.ApplyAppearance(_settings.Current.Appearance);
        var s = new PopupSlot(w, ctx, anchor, HoverLockTickIntervalMs, DismissGraceDelayMs, OnLockTick, OnGraceTick)
        { Parent = parent, Depth = depth, IsTransientNotice = isTransientNotice };

        s.DragStartedHandler = () => { s.IsDragging = true; s.StopHoverLock(); s.Window.SetLockProgress(0); s.StopDismissGrace(); };
        s.DragEndedHandler = pt =>
        {
            s.IsDragging = false; s.ClampAnchorPoint = pt; Clamp(s); SyncWatch();
            if (!s.IsLocked && !s.IsTransientNotice && _settings.Current.AutoPinEnabled &&
                IsPointerInsideSlot(s, GetCursorPhysicalPoint())) OnEnter(s.Window);
        };

        w.NestedTermHovered += OnHoverTerm;
        w.NestedTermClicked += OnClickTerm;
        w.LockToggleRequested += OnToggleLock;
        w.SaveToggleRequested += OnSaveToggle;
        w.RetrySaveRequested += OnRetrySave;
        w.TranslateToggleRequested += OnToggleTranslate;
        w.AskDeeperRequested += OnAskDeeper;
        w.SearchWebRequested += OnSearchWebRequested;
        w.PointerEnteredCard += OnEnter;
        w.PointerLeftCard += OnLeave;
        w.DragStarted += s.DragStartedHandler;
        w.DragEnded += s.DragEndedHandler;
        return s;
    }

    private void OnHoverTerm(PopupCardWindow w, string term, ScreenPoint pt)
    {
        if (TrySlot(w, out PopupSlot parent)) OpenChild(parent, term, pt);
    }

    private void OnClickTerm(PopupCardWindow w, string term, ScreenPoint pt)
    {
        if (!TrySlot(w, out PopupSlot parent)) return;
        if (!parent.IsLocked) { parent.SetLocked(true); SyncWatch(); }
        OpenChild(parent, term, pt);
    }

    private void OpenChild(PopupSlot parent, string term, ScreenPoint pt)
    {
        int depth = parent.Depth + 1;
        if (depth >= Math.Max(1, _settings.Current.MaxPopupDepth) || HasDirectChildWithTerm(_slots, parent, term)) return;
        CloseUnpinnedDescendants(parent);
        string para = parent.Window.CurrentDefinition?.Summary ?? parent.Context.SurroundingParagraph;
        string? topic = parent.Window.CurrentDefinition?.Topic ?? parent.Context.TopicHint;
        var ctx = new CaptureContext(term, para, parent.Context.SourceAppTitle, pt, CaptureTriggerKind.NestedTerm, topic);

        PopupSlot child = NewSlot(parent, depth, ctx, pt);
        _slots.Add(child);
        LoadOrApplyCached(_lookupHost, child, () => PopupPositioner.ShowChild(parent.Window, child.Window, pt));
    }

    private void OnToggleLock(PopupCardWindow w)
    {
        if (!TrySlot(w, out PopupSlot s)) return;
        if (s.IsLocked)
        {
            if (s.AutoLockedAtMs == 0 || Environment.TickCount64 - s.AutoLockedAtMs >= AutoLockClickGraceMs)
                CloseSlotAndUnpinnedDescendants(s);
            return;
        }
        s.SetLocked(true);
        SyncWatch();
    }

    private void OnSaveToggle(PopupCardWindow w)
    {
        if (w.CurrentDefinition is not UnfoldDefinition def || !TrySlot(w, out PopupSlot s)) return;
        WordUpsertRequest request = BuildExplainUpsertRequest(s, def, WordCollectionKind.Saved);
        string dedupeKey = _words.ComputeDedupeKey(request);
        PendingWrite write = _words.FindMatchingSave(UnfoldMode.Explain, dedupeKey) is { } existing
            ? new RemoveWrite(existing.Id, dedupeKey)
            : new SaveWrite(request, dedupeKey);
        ExecuteWrite(s, write);
    }

    // Retry repeats the exact failed intent; it never re-toggles.
    private void OnRetrySave(object? sender, EventArgs e)
    {
        if (sender is PopupCardWindow w && TrySlot(w, out PopupSlot s) && _failedWrites.TryGetValue(s, out PendingWrite? write))
            ExecuteWrite(s, write);
    }

    private void ExecuteWrite(PopupSlot s, PendingWrite write)
    {
        if (!write.Run(_words).Succeeded)
        {
            _failedWrites[s] = write;
            s.Window.ShowWriteError(write.FailureMessage);
            Clamp(s);
            return;
        }

        // A save completes the card; a remove keeps it open for re-saving and drops its stale record ids.
        if (write is SaveWrite) CloseSlotAndUnpinnedDescendants(s);
        else { _failedWrites.Remove(s); _recordIds.Remove(s); s.Window.ClearWriteError(); }
        RefreshOpenCardsForWordsChange(_slots, _settings, _words, Clamp);
    }

    private void OnWordsChanged(WordsChangedEventArgs e)
    {
        // Recent and dictionary writes never change Explain saved state.
        if (e.Collection == WordCollectionKind.Recent || e.Mode == UnfoldMode.Dictionary) return;
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher d) return;
        d.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_disposed) return;
            ClearSatisfiedWrites();
            RefreshOpenCardsForWordsChange(_slots, _settings, _words, Clamp);
        }));
    }

    private void ClearSatisfiedWrites()
    {
        // Removing while enumerating is safe since .NET Core 3.0.
        foreach ((PopupSlot s, PendingWrite write) in _failedWrites)
        {
            if (!write.IsSatisfied(_words)) continue;
            _failedWrites.Remove(s);
            s.Window.ClearWriteError();
        }
    }

    private void OnChatHistoryChanged()
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher d) return;
        d.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (!_disposed) RefreshOpenChatStates(_slots, _chatHistory, Clamp);
        }));
    }

    private void OnToggleTranslate(PopupCardWindow w)
    {
        if (w.CurrentDefinition is not UnfoldDefinition def || !TrySlot(w, out PopupSlot s)) return;
        PopupTranslationHelper.ToggleTranslate(s, def, _translator, _settings.Current, IsLive, SyncSaveStateAndClamp);
    }

    private void SyncSaveStateAndClamp(PopupSlot slot)
    {
        if (slot.Window.CurrentDefinition is { } def)
            slot.Window.SetSavedState(IsSlotSaved(_words, slot, def));
        Clamp(slot);
    }

    private void OnAskDeeper(PopupCardWindow w)
    {
        if (w.CurrentDefinition is not UnfoldDefinition def || !TrySlot(w, out PopupSlot s)) return;
        var chat = new DeepChatContext(
            def.Term, def.Topic, def.Summary, s.Context.SurroundingParagraph,
            s.Context.SourceAppTitle, w.FollowUpPrompt, _settings.Current.OutputLanguage);

        CloseUnpinnedAll();
        AskDeeperRequested?.Invoke(chat);
    }

    private void OnSearchWebRequested(PopupCardWindow w)
    {
        if (TrySlot(w, out PopupSlot s)) HandleSearchWebOrToggle(_lookupHost, s);
    }

    private void OnSettings(AppSettings cfg)
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher d) return;
        d.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_disposed) return;
            bool transChanged = !Eq(_applied.TranslateLanguage, cfg.TranslateLanguage) ||
                !Eq(_applied.OutputLanguage, cfg.OutputLanguage) || _applied.ShowTranslateToggle != cfg.ShowTranslateToggle;
            _applied = cfg;
            RefreshOpenCardsForSettings(_slots, cfg, _words, transChanged, Clamp);
        }));
    }

    private void OnEnter(PopupCardWindow w)
    {
        if (!TrySlot(w, out PopupSlot s) || s.IsTransientNotice) return;
        BeginHover(s, _settings.Current.AutoPinEnabled);
    }

    private void OnLeave(PopupCardWindow w)
    {
        if (!TrySlot(w, out PopupSlot s) || s.IsTransientNotice) return;
        ClearHover(s);
        if (!s.IsLocked && !s.IsDragging) s.RestartDismissGrace();
    }

    private void OnLockTick(PopupSlot s)
    {
        if (!IsLive(s)) { s.StopHoverLock(); return; }
        if (!_settings.Current.AutoPinEnabled) { s.StopHoverLock(); s.Window.SetLockProgress(0); return; }
        if (AdvanceHoverLock(s, _settings.Current.HoverLockDelayMs)) SyncWatch();
    }

    private void OnWatchTick(object? sender, EventArgs e)
    {
        if (_disposed || _slots.Count == 0 || !WatchPass(_slots, OnEnter)) _watchTimer.Stop();
    }

    private void SyncWatch()
    {
        if (!_disposed && HasUnlockedSlot(_slots)) { if (!_watchTimer.IsEnabled) _watchTimer.Start(); return; }
        _watchTimer.Stop();
    }

    private void OnGraceTick(PopupSlot s)
    {
        s.StopDismissGrace();
        if (!_disposed) ProcessDismissGrace(_slots, s, CloseSlotAndUnpinnedDescendants);
    }

    private bool IsLive(PopupSlot s, CancellationToken ct = default) => !_disposed && !ct.IsCancellationRequested && _slots.Contains(s);

    private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private bool TrySlot(PopupCardWindow w, out PopupSlot s)
    {
        if (!_disposed)
            for (int i = 0; i < _slots.Count; i++)
                if (ReferenceEquals(_slots[i].Window, w)) { s = _slots[i]; return true; }
        s = null!;
        return false;
    }

    private void Clamp(PopupSlot s) => s.ScheduleClamp(() => IsLive(s));
    private void CloseUnpinnedAll() => CloseSlotsWhere(static s => !s.IsLocked);
    private void CloseUnpinnedDescendants(PopupSlot parent) => CloseSlotsWhere(s => !s.IsLocked && IsDescendantOf(s, parent));
    private void CloseSlotAndUnpinnedDescendants(PopupSlot target) =>
        CloseSlotsWhere(s => ReferenceEquals(s, target) || (!s.IsLocked && IsDescendantOf(s, target)));
    private void CloseAllSlots() => CloseSlotsWhere(static _ => true);

    private void CloseSlotsWhere(Func<PopupSlot, bool> shouldClose)
    {
        List<PopupSlot>? toClose = null;
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            PopupSlot s = _slots[i];
            if (!shouldClose(s)) continue;
            _slots.RemoveAt(i);
            (toClose ??= new List<PopupSlot>()).Add(s);
        }
        if (toClose is null) return;
        DetachOrphans(_slots);
        for (int i = 0; i < toClose.Count; i++) FreeSlot(toClose[i]);
        SyncWatch();
    }

    private void FreeSlot(PopupSlot s)
    {
        PopupCardWindow w = s.Window;
        w.NestedTermHovered -= OnHoverTerm;
        w.NestedTermClicked -= OnClickTerm;
        w.LockToggleRequested -= OnToggleLock;
        w.SaveToggleRequested -= OnSaveToggle;
        w.RetrySaveRequested -= OnRetrySave;
        w.TranslateToggleRequested -= OnToggleTranslate;
        w.AskDeeperRequested -= OnAskDeeper;
        w.SearchWebRequested -= OnSearchWebRequested;
        w.PointerEnteredCard -= OnEnter;
        w.PointerLeftCard -= OnLeave;
        if (s.DragStartedHandler is not null) w.DragStarted -= s.DragStartedHandler;
        if (s.DragEndedHandler is not null) w.DragEnded -= s.DragEndedHandler;
        _recordIds.Remove(s);
        _openedFromWords.Remove(s);
        _failedWrites.Remove(s);
        CancelLookupCts(_lookupCts, s);
        s.Dispose();
    }

    private abstract record PendingWrite(string FailureMessage)
    {
        public abstract WordsWriteResult Run(WordsStore words);
        public abstract bool IsSatisfied(WordsStore words);
    }

    private sealed record SaveWrite(WordUpsertRequest Request, string DedupeKey) : PendingWrite("Could not save word.")
    {
        public override WordsWriteResult Run(WordsStore words) => words.TrySave(Request);
        public override bool IsSatisfied(WordsStore words) => words.HasMatchingSave(UnfoldMode.Explain, DedupeKey);
    }

    private sealed record RemoveWrite(string RecordId, string DedupeKey) : PendingWrite("Could not remove saved word.")
    {
        public override WordsWriteResult Run(WordsStore words) => words.TryRemove(RecordId);
        public override bool IsSatisfied(WordsStore words) => !words.HasMatchingSave(UnfoldMode.Explain, DedupeKey);
    }
}
