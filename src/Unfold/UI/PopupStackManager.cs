using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;
using static Unfold.Storage.KnownWordsStore;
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
    private readonly KnownWordsStore _known;
    private readonly UnfoldLookupService _lookup;
    private readonly TranslationService _translator;
    private readonly ChatHistoryStore? _chatHistory;
    private readonly List<PopupSlot> _slots = new();
    private readonly Dictionary<PopupSlot, CancellationTokenSource> _lookupCts = new();
    private readonly LookupHost _lookupHost;
    private readonly DispatcherTimer _watchTimer;
    private string _transLang;
    private string _outLang;
    private bool _showTrans;
    private bool _disposed;

    public PopupStackManager(
        SettingsStore settingsStore, KnownWordsStore knownWordsStore,
        UnfoldLookupService lookupService, TranslationService translationService,
        ChatHistoryStore? chatHistoryStore = null)
    {
        _settings = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _known = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _lookup = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        _translator = translationService ?? throw new ArgumentNullException(nameof(translationService));
        _chatHistory = chatHistoryStore;
        _lookupHost = new LookupHost(
            _settings, _known, _lookup, _chatHistory, _lookupCts, () => _disposed, IsLive, Clamp, SyncWatch);

        AppSettings initial = _settings.Current;
        _transLang = initial.TranslateLanguage;
        _outLang = initial.OutputLanguage;
        _showTrans = initial.ShowTranslateToggle;
        _settings.SettingsChanged += OnSettings;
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
        if (_disposed) return;

        if (context.TriggerKind == CaptureTriggerKind.Hover)
        {
            for (int i = 0; i < _slots.Count; i++)
                if (_slots[i] is { Parent: null, IsLocked: false, IsTransientNotice: false } e &&
                    Eq(context.SourceAppTitle, e.Context.SourceAppTitle) && SameTerm(e, context.Term))
                    return;
        }

        CloseUnpinnedAll();
        PopupSlot s = NewSlot(null, 0, context, context.AnchorPoint);
        _slots.Add(s);
        LoadOrApplyCached(_lookupHost, s, () => PopupPositioner.ShowRoot(s.Window, context.AnchorPoint));
    }

    public void ShowSavedPinnedCard(UnfoldDefinition definition, string? sourceAppTitle, ScreenPoint anchor)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(anchor);
        if (_disposed) return;

        CloseSlotsWhere(static s => s.IsTransientNotice);
        ShowSavedPinned(_lookupHost, _slots, ctx => NewSlot(null, 0, ctx, anchor), definition, sourceAppTitle, anchor);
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
        if (_chatHistory is not null) _chatHistory.Changed -= OnChatHistoryChanged;
        CloseAllSlots();
    }

    private PopupSlot NewSlot(
        PopupSlot? parent, int depth, CaptureContext ctx, ScreenPoint anchor, bool isTransientNotice = false)
    {
        var w = new PopupCardWindow(depth);
        w.ApplyAppearance(_settings.Current.Appearance);
        var s = new PopupSlot(w, ctx, anchor, HoverLockTickIntervalMs, DismissGraceDelayMs, OnLockTick, OnGraceTick)
        { Parent = parent, Depth = depth, IsTransientNotice = isTransientNotice };

        s.DragStartedHandler = () => { s.IsDragging = true; s.StopHoverLock(); s.Window.SetLockProgress(0); s.StopDismissGrace(); };
        s.DragEndedHandler = pt =>
        {
            s.IsDragging = false; s.ClampAnchorPoint = pt; Clamp(s); SyncWatch();
            if (!s.IsLocked && !s.IsTransientNotice && _settings.Current.PopupLockMode != LockMode.ClickOrKey &&
                IsPointerInsideSlot(s, GetCursorPhysicalPoint())) OnEnter(s.Window);
        };

        w.NestedTermHovered += OnHoverTerm;
        w.NestedTermClicked += OnClickTerm;
        w.LockToggleRequested += OnToggleLock;
        w.MarkKnownRequested += OnMarkKnown;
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
        if (depth >= Math.Max(1, _settings.Current.MaxPopupDepth) || HasDirectChildWithTerm(parent, term)) return;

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
            if (s.AutoLockedAtMs != 0 && Environment.TickCount64 - s.AutoLockedAtMs < AutoLockClickGraceMs) return;
            CloseSlotAndUnpinnedDescendants(s);
            return;
        }
        LockMode mode = _settings.Current.PopupLockMode;
        if (mode == LockMode.ClickOrKey || mode == LockMode.Both) { s.SetLocked(true); SyncWatch(); }
    }

    private void OnMarkKnown(PopupCardWindow w)
    {
        if (w.CurrentDefinition is not UnfoldDefinition def || !TrySlot(w, out PopupSlot s)) return;
        if (!_known.IsKnown(def.Term))
        {
            _known.MarkKnown(def.Term, def.Topic);
            _lookup.SavePreferredDefinition(def, s.Context.TopicHint, s.GetAlternateDefinition());
        }

        CloseSlotAndUnpinnedDescendants(s);
        RefreshOpenCardsForKnownChange(_slots, _settings, _known, Clamp);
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
        PopupTranslationHelper.ToggleTranslate(s, def, _translator, _settings.Current, IsLive, Clamp);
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
        if (!TrySlot(w, out PopupSlot s)) return;
        HandleSearchWebOrToggle(_lookupHost, s);
    }

    private void OnSettings(AppSettings cfg)
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher dispatcher) return;

        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_disposed) return;

            bool transChanged = !Eq(_transLang, cfg.TranslateLanguage) || !Eq(_outLang, cfg.OutputLanguage) || _showTrans != cfg.ShowTranslateToggle;

            _transLang = cfg.TranslateLanguage;
            _outLang = cfg.OutputLanguage;
            _showTrans = cfg.ShowTranslateToggle;

            for (int i = 0; i < _slots.Count; i++)
            {
                PopupSlot s = _slots[i];
                if (transChanged) { s.ResetTranslation(); if (s.Window.IsShowingTranslation) s.Window.ShowOriginalContent(); }
                s.Window.RefreshForSettings(cfg, _known.IsKnown);
                Clamp(s);
            }
        }));
    }

    private void OnEnter(PopupCardWindow w)
    {
        if (!TrySlot(w, out PopupSlot s) || s.IsTransientNotice) return;
        s.HasPointerEntered = true;
        s.IsPointerInside = true;
        for (PopupSlot? cur = s; cur is not null; cur = cur.Parent) cur.StopDismissGrace();

        LockMode mode = _settings.Current.PopupLockMode;
        if (!s.IsLocked && !s.IsDragging && (mode == LockMode.HoverHold || mode == LockMode.Both)) s.StartHoverLock();
    }

    private void OnLeave(PopupCardWindow w)
    {
        if (!TrySlot(w, out PopupSlot s) || s.IsTransientNotice) return;
        ClearHover(s);
        if (!s.IsLocked && !s.IsDragging) s.RestartDismissGrace();
    }

    private void OnLockTick(PopupSlot s)
    {
        if (!IsLive(s) || s.IsLocked || s.IsDragging || !s.IsPointerInside) { s.StopHoverLock(); return; }
        if (!IsPointerInsideSlot(s, GetCursorPhysicalPoint())) { ClearHover(s); s.RestartDismissGrace(); return; }

        double progress = s.HoverLockStopwatch.Elapsed.TotalMilliseconds / Math.Max(1, _settings.Current.HoverLockDelayMs);
        if (progress >= 1.0) { s.AutoLockedAtMs = Environment.TickCount64; s.SetLocked(true); SyncWatch(); return; }
        s.Window.SetLockProgress(progress);
    }

    private void OnWatchTick(object? sender, EventArgs e)
    {
        if (_disposed || _slots.Count == 0) { _watchTimer.Stop(); return; }

        ScreenPoint cursor = GetCursorPhysicalPoint();
        bool anyUnlocked = false;
        bool occludedByHigherSlot = false;
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            PopupSlot s = _slots[i];
            bool inside = IsPointerInsideSlot(s, cursor);
            if (!s.IsLocked && !s.IsTransientNotice)
            {
                anyUnlocked = true;
                if (!s.IsDragging)
                {
                    if (s.IsPointerInside && !inside) ClearHover(s);
                    else if (!s.IsPointerInside && !occludedByHigherSlot && IsPointerInsideVisibleCard(s, cursor))
                        OnEnter(s.Window);
                }
                if (IsSlotPointerEngaged(_slots, s, cursor)) s.StopDismissGrace();
                else if (!s.IsDismissGraceRunning) s.RestartDismissGrace();
            }

            if (inside) occludedByHigherSlot = true;
        }

        if (!anyUnlocked) _watchTimer.Stop();
    }

    private void SyncWatch()
    {
        if (!_disposed && HasUnlockedSlot(_slots)) { if (!_watchTimer.IsEnabled) _watchTimer.Start(); return; }
        _watchTimer.Stop();
    }

    private void OnGraceTick(PopupSlot s)
    {
        s.StopDismissGrace();
        if (_disposed || s.IsLocked || s.IsTransientNotice || s.IsDragging || !_slots.Contains(s)) return;

        ScreenPoint cursor = GetCursorPhysicalPoint();
        if (s.IsPointerInside && !IsPointerInsideSlot(s, cursor)) s.IsPointerInside = false;
        if (IsSlotPointerEngaged(_slots, s, cursor)) return;

        PopupSlot? parent = s.Parent;
        CloseSlotAndUnpinnedDescendants(s);
        for (PopupSlot? a = parent; a is not null; a = a.Parent)
        {
            if (!_slots.Contains(a) || a.IsLocked || a.IsTransientNotice || IsSlotPointerEngaged(_slots, a, cursor)) continue;
            ClearHover(a);
            a.RestartDismissGrace();
        }
    }

    private bool HasDirectChildWithTerm(PopupSlot parent, string term)
    {
        for (int i = 0; i < _slots.Count; i++)
            if (ReferenceEquals(_slots[i].Parent, parent) && SameTerm(_slots[i], term)) return true;
        return false;
    }

    private bool IsLive(PopupSlot s, CancellationToken ct = default) =>
        !_disposed && !ct.IsCancellationRequested && _slots.Contains(s);

    private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameTerm(PopupSlot s, string term)
    {
        string incoming = NormalizeTerm(term);
        return incoming == NormalizeTerm(s.Context.Term) || incoming == NormalizeTerm(s.Window.CurrentTerm);
    }

    private static void ClearHover(PopupSlot s) { s.IsPointerInside = false; s.StopHoverLock(); s.Window.SetLockProgress(0); }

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

        // Detach any surviving pinned child whose parent closed so it lives independently.
        for (int i = 0; i < _slots.Count; i++)
            if (_slots[i].Parent is { } p && !_slots.Contains(p)) _slots[i].DetachFromParent();

        for (int i = 0; i < toClose.Count; i++) FreeSlot(toClose[i]);
        SyncWatch();
    }

    private void FreeSlot(PopupSlot s)
    {
        PopupCardWindow w = s.Window;
        w.NestedTermHovered -= OnHoverTerm;
        w.NestedTermClicked -= OnClickTerm;
        w.LockToggleRequested -= OnToggleLock;
        w.MarkKnownRequested -= OnMarkKnown;
        w.TranslateToggleRequested -= OnToggleTranslate;
        w.AskDeeperRequested -= OnAskDeeper;
        w.SearchWebRequested -= OnSearchWebRequested;
        w.PointerEnteredCard -= OnEnter;
        w.PointerLeftCard -= OnLeave;
        if (s.DragStartedHandler is not null) w.DragStarted -= s.DragStartedHandler;
        if (s.DragEndedHandler is not null) w.DragEnded -= s.DragEndedHandler;
        CancelLookupCts(_lookupCts, s);
        s.Dispose();
    }
}
