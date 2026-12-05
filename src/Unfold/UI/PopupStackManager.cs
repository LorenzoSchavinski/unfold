using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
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

    private readonly SettingsStore _settingsStore;
    private readonly KnownWordsStore _knownWordsStore;
    private readonly UnfoldLookupService _lookupService;
    private readonly List<PopupSlot> _slots = new List<PopupSlot>();
    private bool _disposed;

    public PopupStackManager(
        SettingsStore settingsStore,
        KnownWordsStore knownWordsStore,
        UnfoldLookupService lookupService)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _knownWordsStore = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
    }

    public bool HasOpenPopups => _slots.Count > 0;

    public bool IsPointInsideAnyPopup(ScreenPoint physicalPoint)
    {
        if (_disposed)
        {
            return false;
        }

        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].Window.ContainsPhysicalPoint(physicalPoint))
            {
                return true;
            }
        }

        return false;
    }

    public void ShowRootLookup(CaptureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_disposed)
        {
            return;
        }

        CloseSlotsFromIndex(0);

        PopupSlot slot = CreateSlot(depth: 0, context);
        slot.Window.SetLoading(context.Term);
        _slots.Add(slot);
        PopupPositioner.ShowRoot(slot.Window, context.AnchorPoint);

        _ = LoadDefinitionAsync(slot);
    }

    public void DismissTopOrAll(bool dismissAll = false)
    {
        if (_disposed || _slots.Count == 0)
        {
            return;
        }

        if (dismissAll)
        {
            CloseSlotsFromIndex(0);
            return;
        }

        CloseSlotsFromIndex(_slots.Count - 1);
    }

    public void HandleOutsideClick(ScreenPoint physicalPoint)
    {
        if (_disposed || _slots.Count == 0)
        {
            return;
        }

        if (IsPointInsideAnyPopup(physicalPoint))
        {
            return;
        }

        DismissTopOrAll(dismissAll: true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseSlotsFromIndex(0);
    }

    private PopupSlot CreateSlot(int depth, CaptureContext context)
    {
        PopupCardWindow window = new PopupCardWindow(depth);
        CancellationTokenSource cts = new CancellationTokenSource();

        DispatcherTimer hoverLockTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(HoverLockTickIntervalMs),
        };
        DispatcherTimer dismissGraceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(DismissGraceDelayMs),
        };

        PopupSlot slot = new PopupSlot(window, cts, context, hoverLockTimer, dismissGraceTimer);

        hoverLockTimer.Tick += (_, _) => OnHoverLockTick(slot);
        dismissGraceTimer.Tick += (_, _) => OnDismissGraceTick(slot);

        window.NestedTermHovered += OnNestedTermHovered;
        window.NestedTermClicked += OnNestedTermClicked;
        window.LockToggleRequested += OnLockToggleRequested;
        window.MarkKnownRequested += OnMarkKnownRequested;
        window.PointerEnteredCard += OnPointerEnteredCard;
        window.PointerLeftCard += OnPointerLeftCard;

        return slot;
    }

    private async Task LoadDefinitionAsync(PopupSlot slot)
    {
        try
        {
            UnfoldDefinition definition = await _lookupService.LookupAsync(slot.Context, slot.LookupCts.Token);
            if (_disposed || slot.LookupCts.IsCancellationRequested || !IsSlotActive(slot))
            {
                return;
            }

            AppSettings settings = _settingsStore.Current;
            slot.Window.SetDefinition(definition, settings, _knownWordsStore.IsKnown);
            ScheduleClampToMonitor(slot);

            _lookupService.PreloadRelatedTerms(definition, slot.Context.SourceAppTitle);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_disposed || slot.LookupCts.IsCancellationRequested || !IsSlotActive(slot))
            {
                return;
            }

            slot.Window.SetError(slot.Context.Term, ex.Message);
            ScheduleClampToMonitor(slot);
        }
    }

    private void OnNestedTermHovered(PopupCardWindow parentWindow, string term, ScreenPoint cursorPoint)
    {
        if (_disposed)
        {
            return;
        }

        int parentIndex = FindSlotIndex(parentWindow);
        if (parentIndex < 0)
        {
            return;
        }

        int childIndex = parentIndex + 1;
        if (childIndex < _slots.Count &&
            string.Equals(_slots[childIndex].Window.CurrentTerm, term, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        OpenChildLookup(_slots[parentIndex], term, cursorPoint);
    }

    private void OnNestedTermClicked(PopupCardWindow parentWindow, string term, ScreenPoint cursorPoint)
    {
        if (_disposed)
        {
            return;
        }

        int parentIndex = FindSlotIndex(parentWindow);
        if (parentIndex < 0)
        {
            return;
        }

        PopupSlot parentSlot = _slots[parentIndex];
        if (!parentSlot.Window.IsLocked)
        {
            LockSlot(parentSlot, locked: true);
        }

        OpenChildLookup(parentSlot, term, cursorPoint);
    }

    private void OpenChildLookup(PopupSlot parentSlot, string term, ScreenPoint cursorPoint)
    {
        int childDepth = parentSlot.Window.Depth + 1;
        int maxDepth = _settingsStore.Current.MaxPopupDepth;
        if (childDepth >= maxDepth)
        {
            return;
        }

        int parentIndex = FindSlotIndex(parentSlot.Window);
        if (parentIndex < 0)
        {
            return;
        }

        CloseSlotsFromIndex(parentIndex + 1);

        string paragraph = parentSlot.Window.CurrentDefinition?.Summary
            ?? parentSlot.Context.SurroundingParagraph;
        string? topicHint = parentSlot.Window.CurrentDefinition?.Topic
            ?? parentSlot.Context.TopicHint;

        CaptureContext childContext = new CaptureContext(
            term,
            paragraph,
            parentSlot.Context.SourceAppTitle,
            cursorPoint,
            CaptureTriggerKind.NestedTerm,
            topicHint);

        PopupSlot childSlot = CreateSlot(childDepth, childContext);
        childSlot.Window.SetLoading(term);
        _slots.Add(childSlot);
        PopupPositioner.ShowChild(parentSlot.Window, childSlot.Window, cursorPoint);

        _ = LoadDefinitionAsync(childSlot);
    }

    private void OnLockToggleRequested(PopupCardWindow window)
    {
        if (_disposed)
        {
            return;
        }

        int index = FindSlotIndex(window);
        if (index < 0)
        {
            return;
        }

        PopupSlot slot = _slots[index];
        if (slot.Window.IsLocked)
        {
            LockSlot(slot, locked: false);
            return;
        }

        LockMode mode = _settingsStore.Current.PopupLockMode;
        if (mode != LockMode.ClickOrKey && mode != LockMode.Both)
        {
            return;
        }

        LockSlot(slot, locked: true);
    }

    private void OnMarkKnownRequested(PopupCardWindow window)
    {
        if (_disposed || window.CurrentDefinition is not UnfoldDefinition definition)
        {
            return;
        }

        _knownWordsStore.MarkKnown(definition.Term, definition.Topic);

        AppSettings settings = _settingsStore.Current;
        for (int i = 0; i < _slots.Count; i++)
        {
            PopupSlot slot = _slots[i];
            if (slot.Window.CurrentDefinition is UnfoldDefinition slotDefinition)
            {
                slot.Window.SetDefinition(slotDefinition, settings, _knownWordsStore.IsKnown);
                ScheduleClampToMonitor(slot);
            }
        }
    }

    private void OnPointerEnteredCard(PopupCardWindow window)
    {
        if (_disposed)
        {
            return;
        }

        int index = FindSlotIndex(window);
        if (index < 0)
        {
            return;
        }

        PopupSlot slot = _slots[index];
        slot.IsPointerInside = true;

        // Moving into a child card cancels any pending dismiss grace on this card and its ancestors.
        for (int i = 0; i <= index; i++)
        {
            _slots[i].DismissGraceTimer.Stop();
        }

        LockMode mode = _settingsStore.Current.PopupLockMode;
        if (!slot.Window.IsLocked && (mode == LockMode.HoverHold || mode == LockMode.Both))
        {
            slot.HoverLockStopwatch.Restart();
            slot.HoverLockTimer.Start();
        }
    }

    private void OnPointerLeftCard(PopupCardWindow window)
    {
        if (_disposed)
        {
            return;
        }

        int index = FindSlotIndex(window);
        if (index < 0)
        {
            return;
        }

        PopupSlot slot = _slots[index];
        slot.IsPointerInside = false;
        slot.HoverLockTimer.Stop();

        if (!slot.Window.IsLocked)
        {
            slot.Window.SetLockProgress(0);
            slot.DismissGraceTimer.Stop();
            slot.DismissGraceTimer.Start();
        }
    }

    private void OnHoverLockTick(PopupSlot slot)
    {
        if (_disposed || !IsSlotActive(slot) || slot.Window.IsLocked || !slot.IsPointerInside)
        {
            slot.HoverLockTimer.Stop();
            return;
        }

        int delayMs = Math.Max(1, _settingsStore.Current.HoverLockDelayMs);
        double progress = slot.HoverLockStopwatch.Elapsed.TotalMilliseconds / delayMs;
        if (progress >= 1.0)
        {
            LockSlot(slot, locked: true);
            return;
        }

        slot.Window.SetLockProgress(progress);
    }

    private void OnDismissGraceTick(PopupSlot slot)
    {
        slot.DismissGraceTimer.Stop();

        if (_disposed || slot.Window.IsLocked || slot.IsPointerInside)
        {
            return;
        }

        int index = FindSlotIndex(slot.Window);
        if (index < 0)
        {
            return;
        }

        if (IsPointerInSlotOrDescendant(index) || HasLockedDescendant(index))
        {
            return;
        }

        CloseSlotsFromIndex(index);

        NativeMethods.POINT pt = NativeMethods.GetCurrentCursorPos();
        ScreenPoint cursor = new ScreenPoint(pt.X, pt.Y);
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            PopupSlot ancestor = _slots[i];
            if (!ancestor.Window.IsLocked && !ancestor.Window.ContainsPhysicalPoint(cursor))
            {
                ancestor.IsPointerInside = false;
                ancestor.DismissGraceTimer.Stop();
                ancestor.DismissGraceTimer.Start();
            }
        }
    }

    private void LockSlot(PopupSlot slot, bool locked)
    {
        slot.HoverLockTimer.Stop();
        slot.DismissGraceTimer.Stop();
        slot.Window.SetLocked(locked);
        slot.Window.SetLockProgress(0);
    }

    private bool IsPointerInSlotOrDescendant(int startIndex)
    {
        NativeMethods.POINT pt = NativeMethods.GetCurrentCursorPos();
        ScreenPoint cursor = new ScreenPoint(pt.X, pt.Y);

        for (int i = startIndex; i < _slots.Count; i++)
        {
            PopupSlot candidate = _slots[i];
            if (candidate.IsPointerInside || candidate.Window.ContainsPhysicalPoint(cursor))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasLockedDescendant(int index)
    {
        for (int i = index + 1; i < _slots.Count; i++)
        {
            if (_slots[i].Window.IsLocked)
            {
                return true;
            }
        }

        return false;
    }

    private void ScheduleClampToMonitor(PopupSlot slot)
    {
        slot.Window.Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                if (_disposed || !IsSlotActive(slot))
                {
                    return;
                }

                PopupPositioner.ClampToMonitor(slot.Window, slot.Context.AnchorPoint);
            }));
    }

    private int FindSlotIndex(PopupCardWindow window)
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            if (ReferenceEquals(_slots[i].Window, window))
            {
                return i;
            }
        }

        return -1;
    }

    private bool IsSlotActive(PopupSlot slot)
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            if (ReferenceEquals(_slots[i], slot))
            {
                return true;
            }
        }

        return false;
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
        slot.HoverLockTimer.Stop();
        slot.DismissGraceTimer.Stop();

        slot.Window.NestedTermHovered -= OnNestedTermHovered;
        slot.Window.NestedTermClicked -= OnNestedTermClicked;
        slot.Window.LockToggleRequested -= OnLockToggleRequested;
        slot.Window.MarkKnownRequested -= OnMarkKnownRequested;
        slot.Window.PointerEnteredCard -= OnPointerEnteredCard;
        slot.Window.PointerLeftCard -= OnPointerLeftCard;

        try
        {
            slot.LookupCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        slot.LookupCts.Dispose();
        slot.Window.Close();
    }

    private sealed class PopupSlot
    {
        public PopupSlot(
            PopupCardWindow window,
            CancellationTokenSource lookupCts,
            CaptureContext context,
            DispatcherTimer hoverLockTimer,
            DispatcherTimer dismissGraceTimer)
        {
            Window = window;
            LookupCts = lookupCts;
            Context = context;
            HoverLockTimer = hoverLockTimer;
            DismissGraceTimer = dismissGraceTimer;
        }

        public PopupCardWindow Window { get; }

        public CancellationTokenSource LookupCts { get; }

        public CaptureContext Context { get; }

        public DispatcherTimer HoverLockTimer { get; }

        public DispatcherTimer DismissGraceTimer { get; }

        public Stopwatch HoverLockStopwatch { get; } = new Stopwatch();

        public bool IsPointerInside { get; set; }
    }
}
