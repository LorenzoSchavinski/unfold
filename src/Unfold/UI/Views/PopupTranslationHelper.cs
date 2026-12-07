using System;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Services;

namespace Unfold.UI;

internal static class PopupTranslationHelper
{
    public static void ToggleTranslate(
        PopupSlot slot,
        UnfoldDefinition def,
        TranslationService translator,
        AppSettings cfg,
        Func<PopupSlot, CancellationToken, bool> isLive,
        Action<PopupSlot> clamp)
    {
        PopupCardWindow w = slot.Window;
        if (w.IsShowingTranslation)
        {
            w.ShowOriginalContent();
            clamp(slot);
            return;
        }

        string lang = cfg.TranslateLanguage;
        string code = ProviderModelCatalog.GetLanguageShortCode(lang);
        bool needEx = cfg.ShowQuickExample && !string.IsNullOrWhiteSpace(def.QuickExample);

        if (slot.HasCachedTranslation(lang, needEx))
        {
            w.SetTranslatedContent(slot.CachedTranslatedSummary!, slot.CachedTranslatedExample, code);
            clamp(slot);
            return;
        }

        _ = TranslateAsync(slot, def, translator, cfg, code, needEx, isLive, clamp);
    }

    private static async Task TranslateAsync(
        PopupSlot slot,
        UnfoldDefinition def,
        TranslationService translator,
        AppSettings cfg,
        string code,
        bool withExample,
        Func<PopupSlot, CancellationToken, bool> isLive,
        Action<PopupSlot> clamp)
    {
        CancellationToken ct = slot.BeginTranslation().Token;
        slot.Window.SetTranslationLoading();

        try
        {
            string summary = await translator.TranslateAsync(
                def.Summary, cfg.OutputLanguage, cfg.TranslateLanguage, def.Term, ct);
            string? ex = withExample && !string.IsNullOrWhiteSpace(def.QuickExample)
                ? await translator.TranslateAsync(
                    def.QuickExample, cfg.OutputLanguage, cfg.TranslateLanguage, def.Term, ct)
                : null;
            if (!isLive(slot, ct)) return;

            slot.CacheTranslation(cfg.TranslateLanguage, summary, ex, withExample);
            slot.Window.SetTranslatedContent(summary, ex, code);
            clamp(slot);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (isLive(slot, ct)) slot.Window.SetTranslationError(ex.Message);
        }
    }
}
