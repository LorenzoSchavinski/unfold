using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Unfold.Dictionary;
using Unfold.Models;
using Builder = Unfold.UI.Dictionary.DictionaryCardContentBuilder;
using Snap = Unfold.UI.Dictionary.DictionaryCardSnapshotHelper;

namespace Unfold.UI.Dictionary;

public partial class DictionaryCardWindow
{
    private static string? s_preferredPackId;

    public bool TryActivateWordTab(string term)
    {
        if (_result is not { } r || FindSurface(term) is not { } surface) return false;
        if (surface != _surface) SelectCandidate(() => ShowSurface(r, surface));
        return true;
    }

    private void ShowSurface(DictionaryLookupResult result, string surface)
    {
        List<DictionaryTermMatch> matches = result.Matches
            .Where(m => string.Equals(m.MatchedSurface, surface, StringComparison.Ordinal)).ToList();
        IReadOnlyList<DictionaryPackOption> packs = Builder.BuildPackOptions(matches, result.Packs);
        string activePackId = packs.Count > 1 && s_preferredPackId is not null
            && packs.Any(p => string.Equals(p.PackId, s_preferredPackId, StringComparison.Ordinal))
            ? s_preferredPackId : packs[0].PackId;
        ShowPack(result, surface, packs, activePackId);
    }

    private void ShowPack(DictionaryLookupResult result, string surface, IReadOnlyList<DictionaryPackOption> packs, string activePackId)
    {
        ResetContent();
        _result = result; _surface = surface; _packs = packs;
        DictionaryPackOption active = packs.First(p => string.Equals(p.PackId, activePackId, StringComparison.Ordinal));
        _activePack = active;
        DictionaryTermMatch primary = active.Entries[0];

        Snap.RenderHeadword(HeadwordText, ReadingText, primary.Expression, primary.Reading);
        RenderCandidateStrip(result, surface);
        RenderInflection(surface, primary.InflectionReasons);

        _cardExpr = primary.Expression;
        _cardRead = primary.Reading;
        _romanSource = new(primary.PackSourceLanguage, primary.Tags);
        _packView = DictionarySenseFormatter.FormatPackView(active.Entries, active.PackMatch, primary.Expression, primary.Reading);
        RenderWordViews();
        EntriesScroll.Visibility = Visibility.Visible;
        Builder.RenderFooterPacks(FooterPacksPanel, FooterText, packs, active.PackId, SelectPack, Resources);
        FooterContainer.Visibility = packs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EntriesScroll.ScrollToTop();
    }

    private void SelectPack(string packId)
    {
        if (_result is not { } r || _surface is not { } s || _packs is not { } p) return;
        s_preferredPackId = packId;
        SelectCandidate(() => ShowPack(r, s, p, packId));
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

    internal void AddKanjiTab(DictionarySnapshotPayload word, SavedKanjiSnapshot kanji)
    {
        if (!ReferenceEquals(_snapshot, word)) return;
        _snapshot = word with { KanjiTab = kanji };
        RenderSavedTabs(_snapshot, kanji, showingKanji: false);
        ContentChanged?.Invoke(this);
    }

    private void RenderSavedTabs(DictionarySnapshotPayload payload, SavedKanjiSnapshot kanji, bool showingKanji)
    {
        if (payload.Kanji is null)
        {
            AddTab(payload.InflectionSurface ?? payload.Expression, !showingKanji, () => SetSavedSnapshot(payload));
        }

        AddKanjiPill(kanji.Character, showingKanji, () =>
        {
            ResetContent();
            RenderKanjiCore(Snap.HydrateKanjiMatch(kanji));
            RenderSavedTabs(payload, kanji, showingKanji: true);
        });
    }

    private void SelectCandidate(Action select)
    {
        select();
        ActiveViewChanged?.Invoke(this);
        ContentChanged?.Invoke(this);
    }

    private string? FindSurface(string term) =>
        _result?.CandidateSurfaces.FirstOrDefault(s => string.Equals(s, term, StringComparison.OrdinalIgnoreCase));
}
