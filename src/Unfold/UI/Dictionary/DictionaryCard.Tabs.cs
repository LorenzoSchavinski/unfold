using System;
using System.Linq;
using System.Windows;
using Unfold.Dictionary;
using Unfold.Models;
using Builder = Unfold.UI.Dictionary.DictionaryCardContentBuilder;
using Snap = Unfold.UI.Dictionary.DictionaryCardSnapshotHelper;

namespace Unfold.UI.Dictionary;

public partial class DictionaryCard
{
    private static string? s_preferredPackId;

    public bool TryActivateWordTab(string term)
    {
        if (_result is not { } r || FindSurface(term) is not { } surface) return false;
        if (surface != _surface) SelectCandidate(() => ShowSurface(r, surface));
        return true;
    }

    private void ShowSurface(DictionaryLookupResult result, string surface, DictionarySnapshotPayload? saved = null)
    {
        var matches = result.Matches.Where(m => m.MatchedSurface == surface).ToList();
        var packs = Builder.BuildPackOptions(matches, result.Packs);
        var savedWord = saved is { Kanji: null } ? saved : null;
        string original = savedWord?.PackId ?? string.Empty;
        if (savedWord is not null && !packs.Any(p => p.PackId == original))
        {
            // The saved answer remains available even if its dictionary was removed.
            var (footer, tooltip) = Snap.FormatOfflineFooter(savedWord);
            packs.Insert(0, new(original, Builder.CleanPackTitle(savedWord.PackTitle), tooltip, footer, [], null));
        }

        void ShowPack(string id)
        {
            if (savedWord is not null && id == original)
            {
                if (!ReferenceEquals(_snapshot, savedWord)) SetSavedSnapshot(savedWord, deferWordTabs: true);
            }
            else
            {
                ResetContent();
                if (saved is null)
                {
                    _result = result;
                    _surface = surface;
                    RenderCandidateStrip(result, surface);
                }
                else CurrentQuery = surface;
                RenderPack(packs.First(p => p.PackId == id), surface);
            }

            if (saved is not null && (saved.Kanji ?? saved.KanjiTab) is { } tab)
                RenderSavedTabs(saved, tab, false, () => ShowPack(id));
            if (savedWord is not null && packs.Count == 1) return;
            Builder.RenderFooterPacks(FooterPacksPanel, Frame.SourceLabel, packs, id, SelectPack, Resources);
            Frame.Footer.Visibility = Visibility.Visible;
        }

        void SelectPack(string id)
        {
            if (saved is null) s_preferredPackId = FallbackPack.PrimaryId(id);
            SelectCandidate(() => ShowPack(id));
        }

        ShowPack(savedWord is not null ? original :
            packs.FirstOrDefault(p => FallbackPack.PrimaryId(p.PackId) == s_preferredPackId)?.PackId ?? packs[0].PackId);
    }

    private void RenderPack(DictionaryPackOption active, string surface)
    {
        _activePack = active;
        DictionaryTermMatch primary = active.Entries[0];
        Snap.RenderHeadword(HeadwordText, ReadingText, primary.Expression, primary.Reading);
        RenderInflection(surface, primary.InflectionReasons);

        _cardExpr = primary.Expression;
        _cardRead = primary.Reading;
        _romanSource = new(primary.PackSourceLanguage);
        _packView = DictionarySenseFormatter.FormatPackView(active.Entries, active.PackMatch, primary.Expression, primary.Reading);
        RenderWordViews();
        EntriesScroll.Visibility = Visibility.Visible;
        EntriesScroll.ScrollToTop();
    }

    private void ShowLookupKanji(DictionaryLookupResult result, DictionaryKanjiMatch kanji)
    {
        ResetContent();
        _result = result;
        RenderKanjiCore(kanji);
        RenderCandidateStrip(result, activeSurface: null);
    }

    private void RenderCandidateStrip(DictionaryLookupResult result, string? activeSurface)
    {
        DictionaryKanjiMatch? kanjiTab = result.HoveredKanji;
        if (result.CandidateSurfaces.Count <= 1 && kanjiTab is null) return;

        foreach (string surface in result.CandidateSurfaces)
        {
            bool active = string.Equals(surface, activeSurface, StringComparison.Ordinal);
            AddTab(surface, active, () => ShowSurface(result, surface));
        }

        if (kanjiTab is not null)
        {
            AddKanjiPill(kanjiTab.Entry.Character, activeSurface is null, () => ShowLookupKanji(result, kanjiTab));
        }
    }

    private void AddTab(string label, bool active, Action select)
    {
        CandidateStrip.Children.Add(Builder.CreatePill(label, active, () => SelectCandidate(select), Resources));
        CandidateStrip.Visibility = Visibility.Visible;
    }

    private void AddKanjiPill(string character, bool active, Action select) =>
        AddTab($"Kanji: {character}", active, select);

    internal void AddAlternatives(DictionarySnapshotPayload word, DictionaryLookupResult result, DictionaryKanjiMatch? kanji)
    {
        if (!ReferenceEquals(_snapshot, word)) return;
        if (word.Kanji is { } savedKanji)
        {
            bool hasWord = result.Matches.Any(m => m.MatchedSurface == word.Expression);
            RenderSavedTabs(word, savedKanji, true, hasWord ? () => ShowSurface(result, word.Expression, word) : null);
        }
        else
        {
            if (kanji is not null) _snapshot = word = word with { KanjiTab = Snap.SnapshotKanji(kanji) };
            ShowSurface(result, word.InflectionSurface ?? word.Expression, word);
        }
        NotifyContentChanged();
    }

    private void RenderSavedTabs(DictionarySnapshotPayload payload, SavedKanjiSnapshot kanji, bool showingKanji, Action? returnToWord = null)
    {
        if (returnToWord is not null || payload.Kanji is null)
        {
            AddTab(payload.InflectionSurface ?? payload.Expression, !showingKanji, returnToWord ?? (() => SetSavedSnapshot(payload)));
        }

        AddKanjiPill(kanji.Character, showingKanji, () =>
        {
            if (payload.Kanji is not null) SetSavedSnapshot(payload, deferWordTabs: true);
            else
            {
                ResetContent();
                RenderKanjiCore(Snap.HydrateKanjiMatch(kanji));
            }
            RenderSavedTabs(payload, kanji, showingKanji: true, returnToWord);
        });
    }

    private void SelectCandidate(Action select)
    {
        select();
        ActiveViewChanged?.Invoke(this);
        NotifyContentChanged();
    }

    private string? FindSurface(string term) =>
        _result?.CandidateSurfaces.FirstOrDefault(s => string.Equals(s, term, StringComparison.OrdinalIgnoreCase));
}
