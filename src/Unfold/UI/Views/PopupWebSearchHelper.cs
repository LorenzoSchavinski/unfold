using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;
using static Unfold.UI.PopupCardLayoutHelper;

namespace Unfold.UI;

internal static class PopupWebSearchHelper
{
    private const long StreamDispatchThrottleMs = 45;
    private const double CardShadowMarginDip = 10.0;
    private const string RecentFailedContext = "Recording recent explain entry failed";

    internal readonly record struct LookupHost(
        SettingsStore Settings,
        WordsStore Words,
        UnfoldLookupService Lookup,
        ChatHistoryStore? ChatHistory,
        Dictionary<PopupSlot, CancellationTokenSource> LookupCts,
        Dictionary<PopupSlot, HashSet<string>> RecordIds,
        HashSet<PopupSlot> OpenedFromWords,
        Func<bool> IsDisposed,
        Func<PopupSlot, CancellationToken, bool> IsLive,
        Action<PopupSlot> Clamp,
        Action SyncWatch);

    public static bool HasSavedChat(ChatHistoryStore? chatHistory, UnfoldDefinition? def) =>
        def is not null && chatHistory?.HasChat(def.Term, def.Topic ?? string.Empty) == true;

    public static bool IsPointerInsideVisibleCard(PopupSlot s, ScreenPoint cursor)
    {
        if (!s.Window.TryGetPhysicalBounds(out Rect bounds, out double dpiScale)) return false;
        double inset = CardShadowMarginDip * dpiScale;
        return cursor.PhysicalX >= bounds.Left + inset && cursor.PhysicalX <= bounds.Right - inset &&
               cursor.PhysicalY >= bounds.Top + inset && cursor.PhysicalY <= bounds.Bottom - inset;
    }

    public static void RefreshOpenCardsForWordsChange(
        List<PopupSlot> slots, SettingsStore settings, WordsStore words, Action<PopupSlot> clamp)
    {
        AppSettings cfg = settings.Current;
        for (int i = 0; i < slots.Count; i++)
        {
            PopupSlot open = slots[i];
            if (open.Window.CurrentDefinition is not { } def) continue;
            open.Window.RefreshForSettings(cfg, words.IsExplainTermSaved, IsSlotSaved(words, open, def));
            clamp(open);
        }
    }

    public static void RefreshOpenCardsForSettings(
        List<PopupSlot> slots, AppSettings cfg, WordsStore words, bool translationChanged, Action<PopupSlot> clamp)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            PopupSlot s = slots[i];
            // ShowOriginalContent also releases the spinner of a translation ResetTranslation just cancelled.
            if (translationChanged) { s.ResetTranslation(); s.Window.ShowOriginalContent(); }
            bool isSaved = s.Window.CurrentDefinition is { } def && IsSlotSaved(words, s, def);
            s.Window.RefreshForSettings(cfg, words.IsExplainTermSaved, isSaved);
            clamp(s);
        }
    }

    public static void RefreshOpenChatStates(
        List<PopupSlot> slots, ChatHistoryStore? chatHistory, Action<PopupSlot> clamp)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            PopupSlot s = slots[i];
            if (s.Window.CurrentDefinition is not { } def) continue;
            s.Window.SetHasSavedChat(HasSavedChat(chatHistory, def));
            clamp(s);
        }
    }

    public static void LoadOrApplyCached(LookupHost host, PopupSlot s, Action showWindow)
    {
        if (host.Lookup.TryGetCached(s.Context, out UnfoldDefinition? cached) && cached is not null)
        {
            s.Window.SetDefinition(
                cached,
                host.Settings.Current,
                host.Words.IsExplainTermSaved,
                isSaved: IsSlotSaved(host.Words, s, cached),
                canSearchWeb: host.Lookup.SupportsWebSearch(),
                hasAlternateVersion: false,
                hasSavedChat: HasSavedChat(host.ChatHistory, cached));
            showWindow();
            host.Clamp(s);
            host.SyncWatch();
            host.Lookup.PreloadRelatedTerms(cached, s.Context.SourceAppTitle);
            if (!host.Lookup.ShouldAutoUpgradeCached(cached))
            {
                RecordRecent(host, s, cached);
                return;
            }

            // Recent is recorded once by SearchWebAsync when the upgrade settles.
            s.SetPreliminaryDefinition(cached);
            s.Window.SetWebSearchState(searching: true);
            _ = SearchWebAsync(host, s, s.Context, cached, fallbackPass1: cached);
            return;
        }

        s.Window.SetLoading(s.Context.Term, isWarming: !host.Lookup.IsCurrentEngineWarm());
        showWindow();
        host.SyncWatch();
        _ = LoadAsync(host, s);
    }

    public static void ShowSavedPinned(
        LookupHost host,
        List<PopupSlot> slots,
        Func<CaptureContext, PopupSlot> createSlot,
        WordRecordHeader header,
        ExplainSnapshotPayload payload,
        ScreenPoint anchor)
    {
        List<ScreenPoint>? pinnedTopLefts = null;
        for (int i = 0; i < slots.Count; i++)
        {
            PopupSlot o = slots[i];
            if (!o.IsLocked || o.Parent is not null) continue;
            if (!o.IsTransientNotice && host.RecordIds.TryGetValue(o, out HashSet<string>? openIds) && openIds.Contains(header.Id))
            {
                o.Window.Topmost = false;
                o.Window.Topmost = true;
                slots.RemoveAt(i);
                slots.Add(o);
                return;
            }

            (pinnedTopLefts ??= new List<ScreenPoint>()).Add(PopupPositioner.GetWindowTopLeftPhysical(o.Window));
        }

        UnfoldDefinition displayed = payload.DisplayedDefinition;
        string sourceApp = !string.IsNullOrWhiteSpace(payload.SourceAppTitle)
            ? payload.SourceAppTitle.Trim()
            : (!string.IsNullOrWhiteSpace(header.SourceAppTitle) ? header.SourceAppTitle.Trim() : "Words");
        string surrounding = !string.IsNullOrWhiteSpace(payload.SurroundingContext)
            ? payload.SurroundingContext.Trim()
            : displayed.Summary;
        string? topicHint = !string.IsNullOrWhiteSpace(payload.TopicHint)
            ? payload.TopicHint.Trim()
            : displayed.Topic;

        var ctx = new CaptureContext(
            displayed.Term,
            surrounding,
            sourceApp,
            anchor,
            CaptureTriggerKind.Selection,
            topicHint);

        PopupSlot s = createSlot(ctx);
        host.RecordIds[s] = new HashSet<string> { header.Id };
        host.OpenedFromWords.Add(s);
        s.SetLocked(true);

        bool hasAlt = RestoreWebVersions(s, payload);
        AppSettings cfg = host.Settings.Current;
        bool hasTranslation = !string.IsNullOrWhiteSpace(payload.TranslatedSummary);
        string? targetLang = null;
        if (hasTranslation)
        {
            targetLang = !string.IsNullOrWhiteSpace(payload.TargetLanguageCode)
                ? payload.TargetLanguageCode.Trim()
                : cfg.TranslateLanguage;
            bool exampleIncluded = !string.IsNullOrWhiteSpace(payload.TranslatedExample) ||
                string.IsNullOrWhiteSpace(displayed.QuickExample);
            s.CacheTranslation(targetLang, payload.TranslatedSummary!, payload.TranslatedExample, exampleIncluded);
        }

        s.Window.SetDefinition(
            displayed,
            cfg,
            host.Words.IsExplainTermSaved,
            isSaved: IsSlotSaved(host.Words, s, displayed),
            canSearchWeb: host.Lookup.SupportsWebSearch(),
            hasAlternateVersion: hasAlt,
            hasSavedChat: HasSavedChat(host.ChatHistory, displayed));

        if (hasTranslation && payload.IsShowingTranslation)
        {
            string shortCode = targetLang!.Length <= 4
                ? targetLang.ToUpperInvariant()
                : ProviderModelCatalog.GetLanguageShortCode(targetLang);
            s.Window.SetTranslatedContent(payload.TranslatedSummary!, payload.TranslatedExample, shortCode);
        }

        slots.Add(s);
        PopupPositioner.ShowSavedPinned(s.Window, anchor, pinnedTopLefts?.Count ?? 0, pinnedTopLefts);
        s.ClampAnchorPoint = PopupPositioner.GetWindowTopLeftPhysical(s.Window);
        host.SyncWatch();
    }

    public static async Task LoadAsync(LookupHost host, PopupSlot s)
    {
        if (await ExecuteLookupAsync(
            host, s, s.Context, (ct, p, st, pr) => host.Lookup.LookupAsync(s.Context, ct, p, st, pr)) is not { } def)
            return;

        bool hasAlt = def.UsedWebSearch && def.FoundWebInfo && s.OriginalDefinition is not null;
        if (hasAlt)
        {
            s.SetWebUpgrade(s.OriginalDefinition!, def);
            s.ResetTranslation();
        }
        else
        {
            s.ClearWebVersions();
        }

        s.Window.SetDefinition(
            def,
            host.Settings.Current,
            host.Words.IsExplainTermSaved,
            isSaved: IsSlotSaved(host.Words, s, def),
            canSearchWeb: host.Lookup.SupportsWebSearch(),
            hasAlternateVersion: hasAlt,
            hasSavedChat: HasSavedChat(host.ChatHistory, def));
        host.Clamp(s);
        RecordRecent(host, s, def);
        host.Lookup.PreloadRelatedTerms(def, s.Context.SourceAppTitle);
    }

    public static void HandleSearchWebOrToggle(LookupHost host, PopupSlot s)
    {
        if (s.HasAlternateWebVersion)
        {
            if (s.ToggleWebVersion() is { } next)
            {
                s.ResetTranslation();
                s.Window.SetDefinition(
                    next,
                    host.Settings.Current,
                    host.Words.IsExplainTermSaved,
                    isSaved: IsSlotSaved(host.Words, s, next),
                    canSearchWeb: host.Lookup.SupportsWebSearch(),
                    hasAlternateVersion: true,
                    hasSavedChat: HasSavedChat(host.ChatHistory, next));
                host.Clamp(s);
            }
            return;
        }

        if (!host.Lookup.SupportsWebSearch()) return;
        if (!s.IsLocked)
        {
            s.SetLocked(true);
            host.SyncWatch();
        }

        UnfoldDefinition? existingDef = s.Window.CurrentDefinition;
        string? defTerm = existingDef?.Term;
        CaptureContext ctx = s.Context with { Term = !string.IsNullOrWhiteSpace(defTerm) ? defTerm : s.Context.Term };
        s.Window.SetWebSearchState(searching: true);
        host.Clamp(s);
        _ = SearchWebAsync(host, s, ctx, existingDef);
    }

    public static bool TryLookupWordInPopup(
        bool isDisposed,
        List<PopupSlot> slots,
        ScreenPoint physicalPoint,
        Action<PopupSlot, string, ScreenPoint> openChild)
    {
        if (isDisposed || slots.Count == 0) return false;

        for (int i = slots.Count - 1; i >= 0; i--)
        {
            PopupSlot slot = slots[i];
            // Excludes the transparent shadow margin so hovering app text near a card edge falls through.
            if (!IsPointerInsideVisibleCard(slot, physicalPoint)) continue;

            if (!slot.IsTransientNotice &&
                slot.Window.TryGetWordAtPhysicalPoint(physicalPoint, out string word))
            {
                openChild(slot, word, physicalPoint);
            }

            return true;
        }

        return false;
    }

    public static void CancelLookupCts(Dictionary<PopupSlot, CancellationTokenSource> lookupCts, PopupSlot s)
    {
        if (!lookupCts.Remove(s, out CancellationTokenSource? cts)) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private static async Task SearchWebAsync(
        LookupHost host, PopupSlot s, CaptureContext searchCtx, UnfoldDefinition? existingDef, UnfoldDefinition? fallbackPass1 = null)
    {
        // Auto-upgrades (fallbackPass1 set) defer Pass 1's Recent entry until the search settles.
        UnfoldDefinition? recent = fallbackPass1;
        if (await ExecuteLookupAsync(
            host, s, searchCtx, (ct, p, st, _) => host.Lookup.SearchWebAsync(searchCtx, ct, p, st, fallbackPass1)) is { } def)
        {
            if (def.FoundWebInfo)
            {
                if (existingDef is not null) s.SetWebUpgrade(existingDef, def);
                else s.ClearWebVersions();

                s.ResetTranslation();
                s.Window.SetDefinition(
                    def,
                    host.Settings.Current,
                    host.Words.IsExplainTermSaved,
                    isSaved: IsSlotSaved(host.Words, s, def),
                    canSearchWeb: false,
                    hasAlternateVersion: s.HasAlternateWebVersion,
                    hasSavedChat: HasSavedChat(host.ChatHistory, def));
                recent = def;
            }
            else if (existingDef is not null)
            {
                s.Window.SetWebSearchState(searching: false, noExtraMatch: true);
            }
            else
            {
                s.Window.SetDefinition(
                    def,
                    host.Settings.Current,
                    host.Words.IsExplainTermSaved,
                    isSaved: IsSlotSaved(host.Words, s, def),
                    canSearchWeb: false,
                    hasAlternateVersion: false,
                    hasSavedChat: HasSavedChat(host.ChatHistory, def));
                recent = def;
            }

            host.Clamp(s);
        }

        if (recent is not null && !host.IsDisposed()) RecordRecent(host, s, recent);
    }

    private static void RecordRecent(LookupHost host, PopupSlot s, UnfoldDefinition displayed)
    {
        if (host.OpenedFromWords.Contains(s)) return;
        WordUpsertRequest request = BuildExplainUpsertRequest(s, displayed, WordCollectionKind.Recent);
        WordsStore words = host.Words;
        // Recent writes flush to disk; keep them off the UI thread so popups never wait on IO.
        _ = Task.Run(() =>
        {
            try
            {
                WordsWriteResult result = words.TryRecordRecent(request);
                if (!result.Succeeded) AppErrorLog.Write(RecentFailedContext, new IOException(result.ErrorMessage));
            }
            catch (Exception ex) { AppErrorLog.Write(RecentFailedContext, ex); }
        });
    }

    private static async Task<UnfoldDefinition?> ExecuteLookupAsync(
        LookupHost host,
        PopupSlot s,
        CaptureContext context,
        Func<CancellationToken, Action<string>, Action<string>, Action<UnfoldDefinition>, Task<UnfoldDefinition>> run)
    {
        CancelLookupCts(host.LookupCts, s);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(s.LookupCts.Token);
        host.LookupCts[s] = cts;
        CancellationToken ct = cts.Token;
        long lastTick = 0;
        bool completed = false;
        UnfoldDefinition? capturedPreliminary = null;

        void DispatchUi(Action update) =>
            s.Window.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                if (completed || !host.IsLive(s, ct)) return;
                update();
            }));

        void OnPartial(string partial)
        {
            if (host.IsDisposed() || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(partial)) return;
            long now = Environment.TickCount64;
            long prev = Volatile.Read(ref lastTick);
            if (prev != 0 && now - prev < StreamDispatchThrottleMs) return;
            Volatile.Write(ref lastTick, now);
            DispatchUi(() =>
            {
                if (s.Window.CurrentDefinition is not null) return;
                s.Window.SetStreamingSummary(context.Term, partial, host.Settings.Current);
                host.Clamp(s);
            });
        }

        void OnStatus(string message)
        {
            if (host.IsDisposed() || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(message)) return;
            DispatchUi(() =>
            {
                if (s.Window.CurrentDefinition is not null)
                    s.Window.SetWebSearchState(searching: true);
                else
                    s.Window.SetStatus(context.Term, message);
                host.Clamp(s);
            });
        }

        void OnPreliminary(UnfoldDefinition preliminary)
        {
            if (host.IsDisposed() || ct.IsCancellationRequested) return;
            Volatile.Write(ref capturedPreliminary, preliminary);
            DispatchUi(() =>
            {
                s.SetPreliminaryDefinition(preliminary);
                s.Window.SetDefinition(
                    preliminary,
                    host.Settings.Current,
                    host.Words.IsExplainTermSaved,
                    isSaved: IsSlotSaved(host.Words, s, preliminary),
                    canSearchWeb: host.Lookup.SupportsWebSearch(),
                    hasAlternateVersion: false,
                    hasSavedChat: HasSavedChat(host.ChatHistory, preliminary));
                s.Window.SetWebSearchState(searching: true);
                host.Clamp(s);
            });
        }

        try
        {
            UnfoldDefinition def = await run(ct, OnPartial, OnStatus, OnPreliminary);
            if (!host.IsLive(s, ct)) return null;
            if (s.OriginalDefinition is null && Volatile.Read(ref capturedPreliminary) is { } preliminary)
                s.SetPreliminaryDefinition(preliminary);
            return def;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            if (!host.IsLive(s, ct)) return null;
            if (s.Window.CurrentDefinition is not null)
                s.Window.SetWebSearchState(searching: false, noExtraMatch: false);
            else
                s.Window.SetError(context.Term, ex.Message);
            host.Clamp(s);
            return null;
        }
        finally
        {
            completed = true;
            if (host.LookupCts.TryGetValue(s, out CancellationTokenSource? active) && ReferenceEquals(active, cts))
            {
                host.LookupCts.Remove(s);
                cts.Dispose();
            }
        }
    }
}
