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

namespace Unfold.UI;

public sealed class PopupStackManager : IDisposable
{
    private const int HoverLockTickIntervalMs = 25;
    private const int DismissGraceDelayMs = 280;
    private const long StreamDispatchThrottleMs = 45;

    private readonly SettingsStore _settingsStore;
    private readonly KnownWordsStore _knownWordsStore;
    private readonly UnfoldLookupService _lookupService;
    private readonly TranslationService _translationService;
    private readonly List<PopupSlot> _slots = new();
    private string _lastTranslateLanguage;
    private string _lastOutputLanguage;
    private bool _lastShowTranslateToggle;
    private bool _disposed;

    public PopupStackManager(
        SettingsStore settingsStore, KnownWordsStore knownWordsStore,
        UnfoldLookupService lookupService, TranslationService translationService)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _knownWordsStore = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        _translationService = translationService ?? throw new ArgumentNullException(nameof(translationService));

        AppSettings initial = _settingsStore.Current;
        _lastTranslateLanguage = initial.TranslateLanguage;
        _lastOutputLanguage = initial.OutputLanguage;
        _lastShowTranslateToggle = initial.ShowTranslateToggle;
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    public bool HasOpenPopups => _slots.Count > 0;

    public event Action<DeepChatContext>? AskDeeperRequested;

    public bool IsPointInsideAnyPopup(ScreenPoint physicalPoint)
    {
        if (_disposed) return false;
        foreach (PopupSlot slot in _slots)
            if (slot.Window.ContainsPhysicalPoint(physicalPoint)) return true;
        return false;
    }

    public void ShowRootLookup(CaptureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_disposed) return;

        // Avoid restarting the root card when hovering the same word or its lemmatized/returned form.
        if (_slots.Count > 0 &&
            context.TriggerKind == CaptureTriggerKind.Hover &&
            string.Equals(context.SourceAppTitle, _slots[0].Context.SourceAppTitle, StringComparison.OrdinalIgnoreCase))
        {
            string incoming = KnownWordsStore.NormalizeTerm(context.Term);
            if (string.Equals(incoming, KnownWordsStore.NormalizeTerm(_slots[0].Context.Term), StringComparison.Ordinal) ||
                string.Equals(incoming, KnownWordsStore.NormalizeTerm(_slots[0].Window.CurrentTerm), StringComparison.Ordinal))
                return;
        }

        CloseSlotsFromIndex(0);

        PopupSlot slot = CreateSlot(0, context);
        slot.Window.SetLoading(context.Term);
        _slots.Add(slot);
        PopupPositioner.ShowRoot(slot.Window, context.AnchorPoint);
        _ = LoadDefinitionAsync(slot);
    }

    public void DismissTopOrAll(bool dismissAll = false)
    {
        if (_disposed || _slots.Count == 0) return;
        CloseSlotsFromIndex(dismissAll ? 0 : _slots.Count - 1);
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
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        CloseSlotsFromIndex(0);
    }

    private PopupSlot CreateSlot(int depth, CaptureContext context)
    {
        var window = new PopupCardWindow(depth);
        window.ApplyAppearance(_settingsStore.Current.Appearance);
        var slot = new PopupSlot(window, context, HoverLockTickIntervalMs, DismissGraceDelayMs, OnHoverLockTick, OnDismissGraceTick);

        window.NestedTermHovered += OnNestedTermHovered;
        window.NestedTermClicked += OnNestedTermClicked;
        window.LockToggleRequested += OnLockToggleRequested;
        window.MarkKnownRequested += OnMarkKnownRequested;
        window.TranslateToggleRequested += OnTranslateToggleRequested;
        window.AskDeeperRequested += OnCardAskDeeperRequested;
        window.PointerEnteredCard += OnPointerEnteredCard;
        window.PointerLeftCard += OnPointerLeftCard;
        return slot;
    }

    private async Task LoadDefinitionAsync(PopupSlot slot)
    {
        CancellationToken token = slot.LookupCts.Token;
        long lastStreamTick = 0;

        void HandlePartialSummary(string partial)
        {
            if (_disposed || token.IsCancellationRequested || string.IsNullOrWhiteSpace(partial)) return;

            long now = Environment.TickCount64;
            long prev = Volatile.Read(ref lastStreamTick);
            if (prev != 0 && now - prev < StreamDispatchThrottleMs) return;

            Volatile.Write(ref lastStreamTick, now);
            slot.Window.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (_disposed || token.IsCancellationRequested || !_slots.Contains(slot) || slot.Window.CurrentDefinition is not null)
                    return;

                slot.Window.SetStreamingSummary(slot.Context.Term, partial, _settingsStore.Current);
                ScheduleClamp(slot);
            }));
        }

        try
        {
            UnfoldDefinition def = await _lookupService.LookupAsync(slot.Context, token, HandlePartialSummary);
            if (_disposed || token.IsCancellationRequested || !_slots.Contains(slot)) return;

            slot.Window.SetDefinition(def, _settingsStore.Current, _knownWordsStore.IsKnown);
            ScheduleClamp(slot);
            _lookupService.PreloadRelatedTerms(def, slot.Context.SourceAppTitle);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_disposed || token.IsCancellationRequested || !_slots.Contains(slot)) return;
            slot.Window.SetError(slot.Context.Term, ex.Message);
            ScheduleClamp(slot);
        }
    }

    private void OnNestedTermHovered(PopupCardWindow parentWindow, string term, ScreenPoint cursorPoint)
    {
        if (_disposed) return;
        int parentIndex = FindSlotIndex(parentWindow);
        if (parentIndex < 0) return;

        int childIndex = parentIndex + 1;
        if (childIndex < _slots.Count)
        {
            string incoming = KnownWordsStore.NormalizeTerm(term);
            if (incoming == KnownWordsStore.NormalizeTerm(_slots[childIndex].Context.Term) ||
                incoming == KnownWordsStore.NormalizeTerm(_slots[childIndex].Window.CurrentTerm))
                return;
        }

        OpenChildLookup(_slots[parentIndex], term, cursorPoint);
    }

    private void OnNestedTermClicked(PopupCardWindow parentWindow, string term, ScreenPoint cursorPoint)
    {
        if (_disposed) return;
        int parentIndex = FindSlotIndex(parentWindow);
        if (parentIndex < 0) return;

        PopupSlot parentSlot = _slots[parentIndex];
        if (!parentSlot.Window.IsLocked) parentSlot.SetLocked(true);
        OpenChildLookup(parentSlot, term, cursorPoint);
    }

    private void OpenChildLookup(PopupSlot parentSlot, string term, ScreenPoint cursorPoint)
    {
        int childDepth = parentSlot.Window.Depth + 1;
        if (childDepth >= _settingsStore.Current.MaxPopupDepth) return;

        int parentIndex = FindSlotIndex(parentSlot.Window);
        if (parentIndex < 0) return;

        CloseSlotsFromIndex(parentIndex + 1);

        string paragraph = parentSlot.Window.CurrentDefinition?.Summary ?? parentSlot.Context.SurroundingParagraph;
        string? topicHint = parentSlot.Window.CurrentDefinition?.Topic ?? parentSlot.Context.TopicHint;
        var childContext = new CaptureContext(
            term, paragraph, parentSlot.Context.SourceAppTitle, cursorPoint, CaptureTriggerKind.NestedTerm, topicHint);

        PopupSlot childSlot = CreateSlot(childDepth, childContext);
        childSlot.Window.SetLoading(term);
        _slots.Add(childSlot);
        PopupPositioner.ShowChild(parentSlot.Window, childSlot.Window, cursorPoint);
        _ = LoadDefinitionAsync(childSlot);
    }

    private void OnLockToggleRequested(PopupCardWindow window)
    {
        if (_disposed) return;
        int index = FindSlotIndex(window);
        if (index < 0) return;

        PopupSlot slot = _slots[index];
        if (slot.Window.IsLocked) { slot.SetLocked(false); return; }

        LockMode mode = _settingsStore.Current.PopupLockMode;
        if (mode == LockMode.ClickOrKey || mode == LockMode.Both) slot.SetLocked(true);
    }

    private void OnMarkKnownRequested(PopupCardWindow window)
    {
        if (_disposed || window.CurrentDefinition is not UnfoldDefinition def) return;

        int slotIndex = FindSlotIndex(window);
        _knownWordsStore.MarkKnown(def.Term, def.Topic);
        if (slotIndex >= 0) CloseSlotsFromIndex(slotIndex);

        AppSettings settings = _settingsStore.Current;
        for (int i = 0; i < _slots.Count; i++)
        {
            PopupSlot slot = _slots[i];
            if (slot.Window.CurrentDefinition is null) continue;
            slot.Window.RefreshForSettings(settings, _knownWordsStore.IsKnown);
            ScheduleClamp(slot);
        }
    }

    private void OnTranslateToggleRequested(PopupCardWindow window)
    {
        if (_disposed || window.CurrentDefinition is not UnfoldDefinition def) return;
        int index = FindSlotIndex(window);
        if (index < 0) return;

        PopupSlot slot = _slots[index];
        if (window.IsShowingTranslation)
        {
            window.ShowOriginalContent();
            ScheduleClamp(slot);
            return;
        }

        AppSettings settings = _settingsStore.Current;
        string targetLang = settings.TranslateLanguage;
        string targetCode = ProviderModelCatalog.GetLanguageShortCode(targetLang);
        bool needsExample = settings.ShowQuickExample && !string.IsNullOrWhiteSpace(def.QuickExample);

        if (slot.HasCachedTranslation(targetLang, needsExample))
        {
            window.SetTranslatedContent(slot.CachedTranslatedSummary!, slot.CachedTranslatedExample, targetCode);
            ScheduleClamp(slot);
            return;
        }

        _ = TranslateSlotAsync(slot, def, settings, targetCode, needsExample);
    }

    private void OnCardAskDeeperRequested(PopupCardWindow sender)
    {
        if (_disposed || sender.CurrentDefinition is not UnfoldDefinition def) return;
        int index = FindSlotIndex(sender);
        if (index < 0) return;

        PopupSlot slot = _slots[index];
        var chatContext = new DeepChatContext(
            def.Term, def.Topic, def.Summary, slot.Context.SurroundingParagraph,
            slot.Context.SourceAppTitle, sender.FollowUpPrompt, _settingsStore.Current.OutputLanguage);

        CloseSlotsFromIndex(0);
        AskDeeperRequested?.Invoke(chatContext);
    }

    private async Task TranslateSlotAsync(
        PopupSlot slot, UnfoldDefinition def, AppSettings settings, string targetCode, bool translateExample)
    {
        CancellationToken ct = slot.BeginTranslation().Token;
        slot.Window.SetTranslationLoading();

        try
        {
            string summary = await _translationService.TranslateAsync(
                def.Summary, settings.OutputLanguage, settings.TranslateLanguage, def.Term, ct);

            string? example = null;
            if (translateExample && !string.IsNullOrWhiteSpace(def.QuickExample))
                example = await _translationService.TranslateAsync(
                    def.QuickExample, settings.OutputLanguage, settings.TranslateLanguage, def.Term, ct);

            if (_disposed || ct.IsCancellationRequested || !_slots.Contains(slot)) return;

            slot.CacheTranslation(settings.TranslateLanguage, summary, example, translateExample);
            slot.Window.SetTranslatedContent(summary, example, targetCode);
            ScheduleClamp(slot);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_disposed || ct.IsCancellationRequested || !_slots.Contains(slot)) return;
            slot.Window.SetTranslationError(ex.Message);
        }
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        if (_disposed || Application.Current?.Dispatcher is not Dispatcher dispatcher) return;

        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_disposed) return;

            bool translationChanged =
                !string.Equals(_lastTranslateLanguage, settings.TranslateLanguage, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_lastOutputLanguage, settings.OutputLanguage, StringComparison.OrdinalIgnoreCase) ||
                _lastShowTranslateToggle != settings.ShowTranslateToggle;

            _lastTranslateLanguage = settings.TranslateLanguage;
            _lastOutputLanguage = settings.OutputLanguage;
            _lastShowTranslateToggle = settings.ShowTranslateToggle;

            foreach (PopupSlot slot in _slots)
            {
                if (translationChanged)
                {
                    slot.ResetTranslation();
                    if (slot.Window.IsShowingTranslation) slot.Window.ShowOriginalContent();
                }

                slot.Window.RefreshForSettings(settings, _knownWordsStore.IsKnown);
                ScheduleClamp(slot);
            }
        }));
    }

    private void OnPointerEnteredCard(PopupCardWindow window)
    {
        if (_disposed) return;
        int index = FindSlotIndex(window);
        if (index < 0) return;

        PopupSlot slot = _slots[index];
        slot.IsPointerInside = true;
        for (int i = 0; i <= index; i++) _slots[i].StopDismissGrace();

        LockMode mode = _settingsStore.Current.PopupLockMode;
        if (!slot.Window.IsLocked && (mode == LockMode.HoverHold || mode == LockMode.Both)) slot.StartHoverLock();
    }

    private void OnPointerLeftCard(PopupCardWindow window)
    {
        if (_disposed) return;
        int index = FindSlotIndex(window);
        if (index < 0) return;

        PopupSlot slot = _slots[index];
        slot.IsPointerInside = false;
        slot.StopHoverLock();

        if (!slot.Window.IsLocked)
        {
            slot.Window.SetLockProgress(0);
            slot.RestartDismissGrace();
        }
    }

    private void OnHoverLockTick(PopupSlot slot)
    {
        if (_disposed || !_slots.Contains(slot) || slot.Window.IsLocked || !slot.IsPointerInside)
        {
            slot.StopHoverLock();
            return;
        }

        double progress = slot.HoverLockStopwatch.Elapsed.TotalMilliseconds / Math.Max(1, _settingsStore.Current.HoverLockDelayMs);
        if (progress >= 1.0) { slot.SetLocked(true); return; }
        slot.Window.SetLockProgress(progress);
    }

    private void OnDismissGraceTick(PopupSlot slot)
    {
        slot.StopDismissGrace();
        if (_disposed || slot.Window.IsLocked || slot.IsPointerInside) return;

        int index = FindSlotIndex(slot.Window);
        if (index < 0 || IsPointerInSlotOrDescendant(index) || HasLockedDescendant(index)) return;

        CloseSlotsFromIndex(index);

        ScreenPoint cursor = PopupSlot.GetCursorPhysicalPoint();
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            PopupSlot ancestor = _slots[i];
            if (ancestor.Window.IsLocked || ancestor.Window.ContainsPhysicalPoint(cursor)) continue;
            ancestor.IsPointerInside = false;
            ancestor.RestartDismissGrace();
        }
    }

    private bool IsPointerInSlotOrDescendant(int startIndex)
    {
        ScreenPoint cursor = PopupSlot.GetCursorPhysicalPoint();
        for (int i = startIndex; i < _slots.Count; i++)
            if (_slots[i].IsPointerInside || _slots[i].Window.ContainsPhysicalPoint(cursor)) return true;
        return false;
    }

    private bool HasLockedDescendant(int index)
    {
        for (int i = index + 1; i < _slots.Count; i++)
            if (_slots[i].Window.IsLocked) return true;
        return false;
    }

    private void ScheduleClamp(PopupSlot slot) => slot.ScheduleClamp(() => !_disposed && _slots.Contains(slot));

    private int FindSlotIndex(PopupCardWindow window)
    {
        for (int i = 0; i < _slots.Count; i++)
            if (ReferenceEquals(_slots[i].Window, window)) return i;
        return -1;
    }

    private void CloseSlotsFromIndex(int startIndex)
    {
        for (int i = _slots.Count - 1; i >= startIndex; i--)
        {
            PopupSlot slot = _slots[i];
            _slots.RemoveAt(i);
            DisposeSlot(slot);
        }
    }

    private void DisposeSlot(PopupSlot slot)
    {
        slot.Window.NestedTermHovered -= OnNestedTermHovered;
        slot.Window.NestedTermClicked -= OnNestedTermClicked;
        slot.Window.LockToggleRequested -= OnLockToggleRequested;
        slot.Window.MarkKnownRequested -= OnMarkKnownRequested;
        slot.Window.TranslateToggleRequested -= OnTranslateToggleRequested;
        slot.Window.AskDeeperRequested -= OnCardAskDeeperRequested;
        slot.Window.PointerEnteredCard -= OnPointerEnteredCard;
        slot.Window.PointerLeftCard -= OnPointerLeftCard;
        slot.Dispose();
    }
}
