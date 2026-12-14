using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Windows.Globalization;
using Windows.Media.Ocr;
using Windows.System.UserProfile;

namespace Unfold.Capture;

// Discovers installed Windows OCR recognizers and reuses one engine per language.
internal static class OcrEngineCache
{
    private const string UserProfileKey = "Auto";

    private static readonly ConcurrentDictionary<string, OcrEngine> Engines = new(StringComparer.OrdinalIgnoreCase);

    public static void Clear() => Engines.Clear();

    public static IReadOnlyList<(string Tag, string DisplayName)> GetInstalledLanguages()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages.Select(static l => (l.LanguageTag, l.DisplayName)).ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<(string Tag, string DisplayName)>();
        }
    }

    public static IReadOnlyList<string> GetUserProfileLanguageTags() => GlobalizationPreferences.Languages;

    public static IReadOnlyList<string> PlanInstalledFallbacks(string primaryTag, int maxRetries)
    {
        string[] installedTags = OcrEngine.AvailableRecognizerLanguages.Select(static l => l.LanguageTag).ToArray();
        return OcrRecognizerSelector.PlanFallbackLanguages(primaryTag, installedTags, GetUserProfileLanguageTags(), maxRetries);
    }

    // An uninstalled explicit choice uses the user-profile recognizer but stays explicit, so it never retries.
    public static OcrEngine? GetOrCreatePrimaryEngine(string? readingLanguage, out bool isExplicitSelection)
    {
        if (OcrRecognizerSelector.IsAutoLanguage(readingLanguage))
        {
            isExplicitSelection = false;
            return GetOrCreateUserProfileEngine();
        }

        isExplicitSelection = true;
        return GetOrCreateExactEngine(readingLanguage.Trim()) ?? GetOrCreateUserProfileEngine();
    }

    // Exact installed tag first, then the first with the same primary subtag ("ja" -> "ja-JP").
    public static OcrEngine? GetOrCreateExactEngine(string languageTag) =>
        GetOrCreateCachedEngine(languageTag, static tag =>
        {
            IReadOnlyList<Language> installed = OcrEngine.AvailableRecognizerLanguages;
            string primarySubtag = OcrRecognizerSelector.GetPrimarySubtag(tag);
            Language? language =
                installed.FirstOrDefault(l => string.Equals(l.LanguageTag, tag, StringComparison.OrdinalIgnoreCase))
                ?? installed.FirstOrDefault(l => string.Equals(
                    OcrRecognizerSelector.GetPrimarySubtag(l.LanguageTag), primarySubtag, StringComparison.OrdinalIgnoreCase));
            return language is null ? null : OcrEngine.TryCreateFromLanguage(language);
        });

    private static OcrEngine? GetOrCreateUserProfileEngine() =>
        GetOrCreateCachedEngine(UserProfileKey, static _ => OcrEngine.TryCreateFromUserProfileLanguages());

    // Failed creations stay uncached so recognizers installed later are found.
    private static OcrEngine? GetOrCreateCachedEngine(string key, Func<string, OcrEngine?> create)
    {
        if (Engines.TryGetValue(key, out OcrEngine? cached))
        {
            return cached;
        }

        OcrEngine? engine = create(key);
        if (engine is not null)
        {
            Engines[key] = engine;
        }

        return engine;
    }
}
