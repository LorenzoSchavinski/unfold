using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;
using Unfold.Capture;
using Unfold.Models;

namespace Unfold.UI;

internal sealed class PopupSlot : IDisposable
{
    private readonly EventHandler _hoverLockHandler;
    private readonly EventHandler _dismissGraceHandler;

    public PopupSlot(
        PopupCardWindow window,
        CaptureContext context,
        ScreenPoint anchorPoint,
        int hoverLockTickIntervalMs,
        int dismissGraceDelayMs,
        Action<PopupSlot> onHoverLockTick,
        Action<PopupSlot> onDismissGraceTick)
    {
        Window = window ?? throw new ArgumentNullException(nameof(window));
        Context = context ?? throw new ArgumentNullException(nameof(context));
        AnchorPoint = anchorPoint;
        LookupCts = new CancellationTokenSource();
        HoverLockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(hoverLockTickIntervalMs) };
        DismissGraceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(dismissGraceDelayMs) };
        HoverLockStopwatch = new Stopwatch();

        _hoverLockHandler = (_, _) => onHoverLockTick(this);
        _dismissGraceHandler = (_, _) => onDismissGraceTick(this);
        HoverLockTimer.Tick += _hoverLockHandler;
        DismissGraceTimer.Tick += _dismissGraceHandler;
    }

    public PopupCardWindow Window { get; }
    public CancellationTokenSource LookupCts { get; }
    public CaptureContext Context { get; }
    public ScreenPoint AnchorPoint { get; }
    public DispatcherTimer HoverLockTimer { get; }
    public DispatcherTimer DismissGraceTimer { get; }
    public Stopwatch HoverLockStopwatch { get; }
    public bool IsPointerInside { get; set; }
    public bool HasPointerEntered { get; set; }
    public bool IsDismissGraceRunning => DismissGraceTimer.IsEnabled;
    public CancellationTokenSource? TranslationCts { get; private set; }
    public string? CachedTargetLanguage { get; private set; }
    public string? CachedTranslatedSummary { get; private set; }
    public string? CachedTranslatedExample { get; private set; }
    public bool CachedExampleIncluded { get; private set; }
    public UnfoldDefinition? OriginalDefinition { get; private set; }
    public UnfoldDefinition? WebDefinition { get; private set; }
    public bool IsShowingWebDefinition { get; private set; }
    public bool HasAlternateWebVersion => OriginalDefinition is not null && WebDefinition is not null;

    public void StartHoverLock()
    {
        HoverLockStopwatch.Restart();
        HoverLockTimer.Start();
    }

    public void StopHoverLock() => HoverLockTimer.Stop();

    public void RestartDismissGrace()
    {
        DismissGraceTimer.Stop();
        DismissGraceTimer.Start();
    }

    public void StopDismissGrace() => DismissGraceTimer.Stop();

    public void StopAllTimers()
    {
        HoverLockTimer.Stop();
        DismissGraceTimer.Stop();
    }

    public void SetLocked(bool locked)
    {
        StopAllTimers();
        Window.SetLocked(locked);
        Window.SetLockProgress(0);
    }

    public void ScheduleClamp(Func<bool> isActive)
    {
        Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (isActive()) PopupPositioner.ClampToMonitor(Window, Context.AnchorPoint);
        }));
    }

    public CancellationTokenSource BeginTranslation()
    {
        CancelAndDisposeTranslationCts();
        TranslationCts = CancellationTokenSource.CreateLinkedTokenSource(LookupCts.Token);
        return TranslationCts;
    }

    public bool HasCachedTranslation(string targetLanguage, bool needsExample) =>
        string.Equals(CachedTargetLanguage, targetLanguage, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrEmpty(CachedTranslatedSummary) &&
        (!needsExample || CachedExampleIncluded);

    public void CacheTranslation(string targetLanguage, string summary, string? example, bool exampleIncluded)
    {
        CachedTargetLanguage = targetLanguage;
        CachedTranslatedSummary = summary;
        CachedTranslatedExample = example;
        CachedExampleIncluded = exampleIncluded;
    }

    public void ResetTranslation()
    {
        CancelAndDisposeTranslationCts();
        CachedTargetLanguage = null;
        CachedTranslatedSummary = null;
        CachedTranslatedExample = null;
        CachedExampleIncluded = false;
    }

    public void CancelAndDisposeTranslationCts()
    {
        if (TranslationCts is null) return;

        try { TranslationCts.Cancel(); }
        catch (ObjectDisposedException) { }

        TranslationCts.Dispose();
        TranslationCts = null;
    }

    public void SetPreliminaryDefinition(UnfoldDefinition original)
    {
        ArgumentNullException.ThrowIfNull(original);
        OriginalDefinition = original;
        WebDefinition = null;
        IsShowingWebDefinition = false;
    }

    public void SetWebUpgrade(UnfoldDefinition original, UnfoldDefinition web)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(web);
        OriginalDefinition = original;
        WebDefinition = web;
        IsShowingWebDefinition = true;
    }

    public UnfoldDefinition? ToggleWebVersion()
    {
        if (!HasAlternateWebVersion) return null;
        IsShowingWebDefinition = !IsShowingWebDefinition;
        return IsShowingWebDefinition ? WebDefinition : OriginalDefinition;
    }

    public UnfoldDefinition? GetAlternateDefinition() =>
        !HasAlternateWebVersion ? null : (IsShowingWebDefinition ? OriginalDefinition : WebDefinition);

    public void ClearWebVersions()
    {
        OriginalDefinition = null;
        WebDefinition = null;
        IsShowingWebDefinition = false;
    }

    public void Dispose()
    {
        StopAllTimers();
        HoverLockTimer.Tick -= _hoverLockHandler;
        DismissGraceTimer.Tick -= _dismissGraceHandler;

        ResetTranslation();

        try { LookupCts.Cancel(); }
        catch (ObjectDisposedException) { }

        LookupCts.Dispose();
        Window.Close();
    }

    public static ScreenPoint GetCursorPhysicalPoint()
    {
        NativeMethods.POINT pt = NativeMethods.GetCurrentCursorPos();
        return new ScreenPoint(pt.X, pt.Y);
    }

    public static bool TryGetHttpsUri(string? rawUrl, out Uri? uri)
    {
        if (!string.IsNullOrWhiteSpace(rawUrl) &&
            Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? parsed) &&
            string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(parsed.UserInfo) &&
            !parsed.IsLoopback)
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }

    public static string BuildFollowUpPrompt(UnfoldDefinition definition) =>
        string.IsNullOrWhiteSpace(definition.FollowUpPrompt)
            ? $"In the context of {definition.Topic}, can you explain {definition.Term} more deeply?"
            : definition.FollowUpPrompt.Trim();
}
