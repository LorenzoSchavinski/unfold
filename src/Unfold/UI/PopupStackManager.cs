using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Unfold.Capture;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;
using static Unfold.Storage.KnownWordsStore;
using static Unfold.UI.PopupHoverTracker;
using static Unfold.UI.PopupSlot;

namespace Unfold.UI;

public sealed class PopupStackManager : IDisposable
{
    private const int HoverLockTickIntervalMs = 25;
    private const int DismissGraceDelayMs = 280;
    private const int CursorWatchIntervalMs = 60;
    private const long StreamDispatchThrottleMs = 45;

    private readonly SettingsStore _settings;
    private readonly KnownWordsStore _known;
    private readonly UnfoldLookupService _lookup;
    private readonly TranslationService _translator;
    private readonly List<PopupSlot> _slots = new();
    private readonly DispatcherTimer _watchTimer;
    private string _transLang;
    private string _outLang;
    private bool _showTrans;
    private bool _disposed;

    public PopupStackManager(
        SettingsStore settingsStore, KnownWordsStore knownWordsStore,
        UnfoldLookupService lookupService, TranslationService translationService)
    {
        _settings = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _known = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _lookup = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        _translator = translationService ?? throw new ArgumentNullException(nameof(translationService));

        AppSettings initial = _settings.Current;
        _transLang = initial.TranslateLanguage;
        _outLang = initial.OutputLanguage;
        _showTrans = initial.ShowTranslateToggle;
        _settings.SettingsChanged += OnSettings;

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

    public void ShowRootLookup(CaptureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_disposed) return;

        // Avoid restarting the root card when hovering the same word or its lemmatized/returned form.
        if (_slots.Count > 0 && context.TriggerKind == CaptureTriggerKind.Hover &&
            string.Equals(context.SourceAppTitle, _slots[0].Context.SourceAppTitle, StringComparison.OrdinalIgnoreCase) &&
            SameTerm(_slots[0], context.Term))
            return;

        CloseFrom(0);
        PopupSlot s = NewSlot(0, context, context.AnchorPoint);
        s.Window.SetLoading(context.Term, isWarming: !_lookup.IsCurrentEngineWarm());
        _slots.Add(s);
        PopupPositioner.ShowRoot(s.Window, context.AnchorPoint);
        SyncWatch();
        _ = LoadAsync(s);
    }

    public void DismissTopOrAll(bool dismissAll = false)
    {
        if (_disposed || _slots.Count == 0) return;
        CloseFrom(dismissAll ? 0 : _slots.Count - 1);
    }

    public void HandleOutsideClick(ScreenPoint physicalPoint)
    {
        if (_disposed || _slots.Count == 0 || IsPointInsideAnyPopup(physicalPoint)) return;
        DismissTopOrAll(dismissAll: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watchTimer.Stop();
        _watchTimer.Tick -= OnWatchTick;
        _settings.SettingsChanged -= OnSettings;
        CloseFrom(0);
    }

    private PopupSlot NewSlot(int depth, CaptureContext ctx, ScreenPoint anchor)
    {
        var w = new PopupCardWindow(depth);
        w.ApplyAppearance(_settings.Current.Appearance);
        var s = new PopupSlot(w, ctx, anchor, HoverLockTickIntervalMs, DismissGraceDelayMs, OnLockTick, OnGraceTick);

        w.NestedTermHovered += OnHoverTerm;
        w.NestedTermClicked += OnClickTerm;
        w.LockToggleRequested += OnToggleLock;
        w.MarkKnownRequested += OnMarkKnown;
        w.TranslateToggleRequested += OnToggleTranslate;
        w.AskDeeperRequested += OnAskDeeper;
        w.PointerEnteredCard += OnEnter;
        w.PointerLeftCard += OnLeave;
        return s;
    }

    private async Task LoadAsync(PopupSlot s)
    {
        CancellationToken ct = s.LookupCts.Token;
        long lastTick = 0;

        void OnPartial(string partial)
        {
            if (_disposed || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(partial)) return;
            long now = Environment.TickCount64;
            long prev = Volatile.Read(ref lastTick);
            if (prev != 0 && now - prev < StreamDispatchThrottleMs) return;

            Volatile.Write(ref lastTick, now);
            s.Window.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (!IsLive(s, ct) || s.Window.CurrentDefinition is not null) return;
                s.Window.SetStreamingSummary(s.Context.Term, partial, _settings.Current);
                Clamp(s);
            }));
        }

        try
        {
            UnfoldDefinition def = await _lookup.LookupAsync(s.Context, ct, OnPartial);
            if (!IsLive(s, ct)) return;
            s.Window.SetDefinition(def, _settings.Current, _known.IsKnown);
            Clamp(s);
            _lookup.PreloadRelatedTerms(def, s.Context.SourceAppTitle);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsLive(s, ct)) return;
            s.Window.SetError(s.Context.Term, ex.Message);
            Clamp(s);
        }
    }

    private void OnHoverTerm(PopupCardWindow w, string term, ScreenPoint pt)
    {
        if (!TrySlot(w, out int i, out PopupSlot parent)) return;
        int child = i + 1;
        if (child < _slots.Count && SameTerm(_slots[child], term)) return;
        OpenChild(i, parent, term, pt);
    }

    private void OnClickTerm(PopupCardWindow w, string term, ScreenPoint pt)
    {
        if (!TrySlot(w, out int i, out PopupSlot parent)) return;
        if (!parent.Window.IsLocked) { parent.SetLocked(true); SyncWatch(); }
        OpenChild(i, parent, term, pt);
    }

    private void OpenChild(int parentIdx, PopupSlot parent, string term, ScreenPoint pt)
    {
        int depth = parent.Window.Depth + 1;
        if (depth >= _settings.Current.MaxPopupDepth) return;

        CloseFrom(parentIdx + 1);
        string para = parent.Window.CurrentDefinition?.Summary ?? parent.Context.SurroundingParagraph;
        string? topic = parent.Window.CurrentDefinition?.Topic ?? parent.Context.TopicHint;
        var ctx = new CaptureContext(term, para, parent.Context.SourceAppTitle, pt, CaptureTriggerKind.NestedTerm, topic);

        PopupSlot child = NewSlot(depth, ctx, pt);
        child.Window.SetLoading(term, isWarming: !_lookup.IsCurrentEngineWarm());
        _slots.Add(child);
        PopupPositioner.ShowChild(parent.Window, child.Window, pt);
        SyncWatch();
        _ = LoadAsync(child);
    }

    private void OnToggleLock(PopupCardWindow w)
    {
        if (!TrySlot(w, out _, out PopupSlot s)) return;
        if (s.Window.IsLocked) { s.SetLocked(false); SyncWatch(); return; }
        LockMode mode = _settings.Current.PopupLockMode;
        if (mode == LockMode.ClickOrKey || mode == LockMode.Both) { s.SetLocked(true); SyncWatch(); }
    }

    private void OnMarkKnown(PopupCardWindow w)
    {
        if (_disposed || w.CurrentDefinition is not UnfoldDefinition def) return;
        int idx = IndexOf(w);
        _known.MarkKnown(def.Term, def.Topic);
        if (idx >= 0) CloseFrom(idx);

        AppSettings cfg = _settings.Current;
        for (int i = 0; i < _slots.Count; i++)
        {
            PopupSlot s = _slots[i];
            if (s.Window.CurrentDefinition is null) continue;
            s.Window.RefreshForSettings(cfg, _known.IsKnown);
            Clamp(s);
        }
    }

    private void OnToggleTranslate(PopupCardWindow w)
    {
        if (w.CurrentDefinition is not UnfoldDefinition def || !TrySlot(w, out _, out PopupSlot s)) return;
        if (w.IsShowingTranslation) { w.ShowOriginalContent(); Clamp(s); return; }

        AppSettings cfg = _settings.Current;
        string lang = cfg.TranslateLanguage;
        string code = ProviderModelCatalog.GetLanguageShortCode(lang);
        bool needEx = cfg.ShowQuickExample && !string.IsNullOrWhiteSpace(def.QuickExample);

        if (s.HasCachedTranslation(lang, needEx))
        {
            w.SetTranslatedContent(s.CachedTranslatedSummary!, s.CachedTranslatedExample, code);
            Clamp(s);
            return;
        }

        _ = TranslateAsync(s, def, cfg, code, needEx);
    }

    private void OnAskDeeper(PopupCardWindow w)
    {
        if (w.CurrentDefinition is not UnfoldDefinition def || !TrySlot(w, out _, out PopupSlot s)) return;
        var chat = new DeepChatContext(
            def.Term, def.Topic, def.Summary, s.Context.SurroundingParagraph,
            s.Context.SourceAppTitle, w.FollowUpPrompt, _settings.Current.OutputLanguage);

        CloseFrom(0);
        AskDeeperRequested?.Invoke(chat);
    }

    private async Task TranslateAsync(PopupSlot s, UnfoldDefinition def, AppSettings cfg, string code, bool withExample)
    {
        CancellationToken ct = s.BeginTranslation().Token;
        s.Window.SetTranslationLoading();

        try
        {
            string summary = await _translator.TranslateAsync(def.Summary, cfg.OutputLanguage, cfg.TranslateLanguage, def.Term, ct);
            string? ex = withExample && !string.IsNullOrWhiteSpace(def.QuickExample)
                ? await _translator.TranslateAsync(def.QuickExample, cfg.OutputLanguage, cfg.TranslateLanguage, def.Term, ct)
                : null;
            if (!IsLive(s, ct)) return;

            s.CacheTranslation(cfg.TranslateLanguage, summary, ex, withExample);
            s.Window.SetTranslatedContent(summary, ex, code);
            Clamp(s);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (IsLive(s, ct)) s.Window.SetTranslationError(ex.Message); }
    }

    private void OnSettings(AppSettings cfg)
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher dispatcher) return;

        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_disposed) return;

            bool transChanged =
                !string.Equals(_transLang, cfg.TranslateLanguage, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_outLang, cfg.OutputLanguage, StringComparison.OrdinalIgnoreCase) ||
                _showTrans != cfg.ShowTranslateToggle;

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
        if (!TrySlot(w, out int idx, out PopupSlot s)) return;
        s.HasPointerEntered = true;
        s.IsPointerInside = true;
        for (int i = 0; i <= idx; i++) _slots[i].StopDismissGrace();

        LockMode mode = _settings.Current.PopupLockMode;
        if (!s.Window.IsLocked && (mode == LockMode.HoverHold || mode == LockMode.Both)) s.StartHoverLock();
    }

    private void OnLeave(PopupCardWindow w)
    {
        if (!TrySlot(w, out _, out PopupSlot s)) return;
        ClearHover(s);
        if (!s.Window.IsLocked) s.RestartDismissGrace();
    }

    private void OnLockTick(PopupSlot s)
    {
        if (!IsLive(s) || s.Window.IsLocked || !s.IsPointerInside) { s.StopHoverLock(); return; }

        if (!IsPointerInsideSlot(s, GetCursorPhysicalPoint()))
        {
            ClearHover(s);
            s.RestartDismissGrace();
            return;
        }

        double progress = s.HoverLockStopwatch.Elapsed.TotalMilliseconds / Math.Max(1, _settings.Current.HoverLockDelayMs);
        if (progress >= 1.0) { s.SetLocked(true); SyncWatch(); return; }
        s.Window.SetLockProgress(progress);
    }

    private void OnWatchTick(object? sender, EventArgs e)
    {
        if (_disposed || _slots.Count == 0) { _watchTimer.Stop(); return; }

        ScreenPoint cursor = GetCursorPhysicalPoint();
        bool anyUnlocked = false;
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            PopupSlot s = _slots[i];
            if (s.Window.IsLocked) continue;

            anyUnlocked = true;
            if (s.IsPointerInside && !IsPointerInsideSlot(s, cursor)) ClearHover(s);

            if (IsSlotPointerEngaged(_slots, i, cursor)) s.StopDismissGrace();
            else if (!s.IsDismissGraceRunning) s.RestartDismissGrace();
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
        if (_disposed || s.Window.IsLocked) return;

        int idx = IndexOf(s.Window);
        if (idx < 0) return;

        ScreenPoint cursor = GetCursorPhysicalPoint();
        if (s.IsPointerInside && !IsPointerInsideSlot(s, cursor)) s.IsPointerInside = false;
        if (IsSlotPointerEngaged(_slots, idx, cursor)) return;

        CloseFrom(idx);
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            PopupSlot ancestor = _slots[i];
            if (ancestor.Window.IsLocked || IsSlotPointerEngaged(_slots, i, cursor)) continue;
            ClearHover(ancestor);
            ancestor.RestartDismissGrace();
        }
    }

    private bool IsLive(PopupSlot s, CancellationToken ct = default) =>
        !_disposed && !ct.IsCancellationRequested && _slots.Contains(s);

    private static bool SameTerm(PopupSlot s, string term)
    {
        string incoming = NormalizeTerm(term);
        return incoming == NormalizeTerm(s.Context.Term) || incoming == NormalizeTerm(s.Window.CurrentTerm);
    }

    private static void ClearHover(PopupSlot s)
    {
        s.IsPointerInside = false;
        s.StopHoverLock();
        s.Window.SetLockProgress(0);
    }

    private bool TrySlot(PopupCardWindow w, out int idx, out PopupSlot s)
    {
        idx = _disposed ? -1 : IndexOf(w);
        if (idx >= 0) { s = _slots[idx]; return true; }
        s = null!;
        return false;
    }

    private void Clamp(PopupSlot s) => s.ScheduleClamp(() => IsLive(s));

    private int IndexOf(PopupCardWindow w)
    {
        for (int i = 0; i < _slots.Count; i++)
            if (ReferenceEquals(_slots[i].Window, w)) return i;
        return -1;
    }

    private void CloseFrom(int startIdx)
    {
        for (int i = _slots.Count - 1; i >= startIdx; i--)
        {
            PopupSlot s = _slots[i];
            _slots.RemoveAt(i);
            FreeSlot(s);
        }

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
        w.PointerEnteredCard -= OnEnter;
        w.PointerLeftCard -= OnLeave;
        s.Dispose();
    }
}
