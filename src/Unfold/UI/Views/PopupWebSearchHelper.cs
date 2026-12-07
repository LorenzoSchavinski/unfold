using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI;

internal static class PopupWebSearchHelper
{
    private const long StreamDispatchThrottleMs = 45;

    internal readonly record struct LookupHost(
        SettingsStore Settings,
        KnownWordsStore Known,
        UnfoldLookupService Lookup,
        Dictionary<PopupSlot, CancellationTokenSource> LookupCts,
        Func<bool> IsDisposed,
        Func<PopupSlot, CancellationToken, bool> IsLive,
        Action<PopupSlot> Clamp,
        Action SyncWatch);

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
            host.Known.IsKnown,
            canSearchWeb: host.Lookup.SupportsWebSearch(),
            hasAlternateVersion: hasAlt);
        host.Clamp(s);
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
                    host.Known.IsKnown,
                    canSearchWeb: host.Lookup.SupportsWebSearch(),
                    hasAlternateVersion: true);
                host.Clamp(s);
            }
            return;
        }

        if (!host.Lookup.SupportsWebSearch()) return;
        s.SetLocked(true);
        host.SyncWatch();

        UnfoldDefinition? existingDef = s.Window.CurrentDefinition;
        string? defTerm = existingDef?.Term;
        CaptureContext ctx = s.Context with { Term = !string.IsNullOrWhiteSpace(defTerm) ? defTerm : s.Context.Term };
        s.Window.SetWebSearchState(searching: true);
        host.Clamp(s);
        _ = SearchWebAsync(host, s, ctx, existingDef);
    }

    public static void CancelLookupCts(Dictionary<PopupSlot, CancellationTokenSource> lookupCts, PopupSlot s)
    {
        if (!lookupCts.Remove(s, out CancellationTokenSource? cts)) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private static async Task SearchWebAsync(
        LookupHost host, PopupSlot s, CaptureContext searchCtx, UnfoldDefinition? existingDef)
    {
        if (await ExecuteLookupAsync(
            host, s, searchCtx, (ct, p, st, _) => host.Lookup.SearchWebAsync(searchCtx, ct, p, st)) is not { } def)
            return;

        if (def.FoundWebInfo)
        {
            if (existingDef is not null) s.SetWebUpgrade(existingDef, def);
            else s.ClearWebVersions();

            s.ResetTranslation();
            s.Window.SetDefinition(
                def,
                host.Settings.Current,
                host.Known.IsKnown,
                canSearchWeb: false,
                hasAlternateVersion: s.HasAlternateWebVersion);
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
                host.Known.IsKnown,
                canSearchWeb: false,
                hasAlternateVersion: false);
        }

        host.Clamp(s);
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
                    host.Known.IsKnown,
                    canSearchWeb: host.Lookup.SupportsWebSearch(),
                    hasAlternateVersion: false);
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
