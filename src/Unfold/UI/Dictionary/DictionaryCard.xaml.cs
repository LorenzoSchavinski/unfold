using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Unfold.Capture;
using Unfold.Dictionary;
using Unfold.Models;
using Builder = Unfold.UI.Dictionary.DictionaryCardContentBuilder;
using Snap = Unfold.UI.Dictionary.DictionaryCardSnapshotHelper;

namespace Unfold.UI.Dictionary;

public partial class DictionaryCard : LookupCard
{
    private const int MaxKanjiMeanings = 5;
    private const string Sep = " · ";

    private DictionaryLookupResult? _result;
    private string? _surface;
    private DictionaryPackOption? _activePack;
    private FormattedPackView? _packView;
    private DictionaryKanjiMatch? _kanji;
    private DictionarySnapshotPayload? _snapshot;
    private string _cardExpr = string.Empty;
    private string _cardRead = string.Empty;
    private bool _expanded;
    private bool _showRoman;
    private RomanizationSource _romanSource;

    public DictionaryCard()
    {
        InitializeComponent();
        Frame.WriteError.Tag = RomanizationText.Tag = Builder.NonContentTag;
    }

    public string CurrentQuery { get; private set; } = string.Empty;
    internal SaveWriteIntent? FailedSaveIntent { get; set; }

    public event Action<DictionaryCard>? ActiveViewChanged;

    public void ApplySettings(AppSettings settings)
    {
        AppearanceSettings appearance = settings.Appearance.Sanitize();
        ApplyCardAppearance(appearance);
        Snap.ApplyAppearance(this, appearance);
        if (_showRoman == settings.ShowDictionaryRomanization) return;
        _showRoman = settings.ShowDictionaryRomanization;
        if (_kanji is { } kanji) RenderKanjiCore(kanji);
        else if (_packView is not null) RenderWordViews();
    }

    public void SetLookupResult(DictionaryLookupResult result)
    {
        if (!result.HasAnyResult)
        {
            if (result.HasEnabledPacks)
                SetNotice(result.QueryDisplay, "No entry found in enabled dictionaries.");
            else
                SetNotice("No dictionary enabled", "Open Settings > General > Dictionaries. Download a dictionary or turn on one you already installed.");
            return;
        }

        CurrentQuery = result.QueryDisplay;
        if (result.HoveredKanji is { } kanji && (result.Matches.Count == 0 || result.QueryDisplay == kanji.Entry.Character))
        {
            ShowLookupKanji(result, kanji);
            return;
        }
        ShowSurface(result, result.Matches[0].MatchedSurface);
    }

    public void SetSavedSnapshot(DictionarySnapshotPayload payload, bool deferWordTabs = false)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ResetContent();
        _snapshot = payload;
        if (payload.Kanji is { } kanji)
        {
            CurrentQuery = kanji.Character;
            RenderKanjiCore(Snap.HydrateKanjiMatch(kanji));
            if (!deferWordTabs) RenderSavedTabs(payload, kanji, showingKanji: true);
            return;
        }

        string expr = string.IsNullOrWhiteSpace(payload.Expression) ? payload.Query : payload.Expression;
        string read = payload.Reading ?? string.Empty;
        CurrentQuery = string.IsNullOrWhiteSpace(payload.Query) ? expr : payload.Query;
        if (!deferWordTabs && payload.KanjiTab is { } tab) RenderSavedTabs(payload, tab, showingKanji: false);
        Snap.RenderHeadword(HeadwordText, ReadingText, expr, read);
        RenderInflection(string.IsNullOrWhiteSpace(payload.InflectionSurface) ? CurrentQuery : payload.InflectionSurface, payload.InflectionReasons);

        _cardExpr = expr;
        _cardRead = read;
        _romanSource = new(payload.SourceLanguage);
        _packView = DictionaryDefinitions.FromSnapshot(payload, compactOnly: IsPreview);
        RenderWordViews();
        if (IsPreview) EntriesScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        EntriesScroll.Visibility = Visibility.Visible;
        (string footerText, string footerTooltip) = Snap.FormatOfflineFooter(payload);
        SetFooter(footerText, footerTooltip);
        EntriesScroll.ScrollToTop();
    }

    public WordUpsertRequest? TryBuildSnapshotRequest(WordCollectionKind collection, CaptureContext? capture)
    {
        if (IsNotice) return null;
        if (_snapshot is not null) return Snap.BuildFromSnapshot(collection, _snapshot, capture);
        if (_kanji is not null) return Snap.BuildKanjiRequest(collection, _kanji, capture);
        if (_packView is not null && _activePack is { } active)
            return Snap.BuildWordRequest(collection, CurrentQuery, _cardExpr, _cardRead,
                active.PackMatch, _packView, active.Entries[0], _result?.HoveredKanji, capture);
        return null;
    }

    public void SetNotice(string title, string message)
    {
        ResetContent();
        IsNotice = true;
        CurrentQuery = title;
        HeadwordText.Inlines.Add(new Run(string.IsNullOrWhiteSpace(title) ? "Notice" : title));
        NoticeText.Text = message;
        NoticeText.Visibility = Visibility.Visible;
        PopupCardLayoutHelper.ApplyNoticeChrome(Frame.Pin, Frame.Sweep);
    }

    private void ResetContent()
    {
        IsNotice = _expanded = false;
        _result = null; _surface = null; _activePack = null;
        _packView = null; _kanji = null; _snapshot = null; FailedSaveIntent = null;
        _cardExpr = _cardRead = Frame.ErrorText.Text = string.Empty;
        _romanSource = default;

        Frame.Pin.Visibility = WordHeaderPanel.Visibility = Visibility.Visible;
        HeadwordText.Inlines.Clear();
        CandidateStrip.Children.Clear();
        EntriesPanel.Children.Clear();
        FooterPacksPanel.Children.Clear();
        Frame.WriteError.Visibility = KanjiHeaderGrid.Visibility = ReadingText.Visibility = RomanizationText.Visibility =
            CandidateStrip.Visibility = InflectionPill.Visibility = NoticeText.Visibility =
            EntriesScroll.Visibility = KanjiPanel.Visibility = FooterPacksPanel.Visibility =
            Frame.SourceLabel.Visibility = Frame.Footer.Visibility = Visibility.Collapsed;
    }

    private void RenderInflection(string surface, IReadOnlyList<string>? reasons)
    {
        if (reasons is not { Count: > 0 }) return;
        InflectionText.Text = "← " + surface + Sep + string.Join(Sep, reasons);
        InflectionPill.Visibility = Visibility.Visible;
    }

    private void RenderCurrentPackView()
    {
        if (_packView is null) return;
        Builder.RenderPackView(EntriesPanel, _packView, _expanded, _cardExpr, _cardRead, Roman, IsPreview ? null : ToggleExpand, Resources);
    }

    private RomanizationSource? Roman => _showRoman ? _romanSource : null;

    private void RenderWordViews()
    {
        Snap.RenderRomanization(RomanizationText, ReadingText, _cardExpr, _cardRead, Roman);
        RenderCurrentPackView();
    }

    private void ToggleExpand()
    {
        if (_packView is null) return;
        _expanded = !_expanded;
        RenderCurrentPackView();
        NotifyContentChanged();
    }

    private void RenderKanjiCore(DictionaryKanjiMatch match)
    {
        _kanji = match;
        DictionaryKanjiEntry entry = match.Entry;
        WordHeaderPanel.Visibility = Visibility.Collapsed;
        KanjiHeaderGrid.Visibility = Visibility.Visible;
        KanjiGlyphText.Text = entry.Character;
        KanjiMeaningsText.Text = string.Join(", ", entry.Meanings.Take(MaxKanjiMeanings));

        _romanSource = new(Builder.KanjiReadingLanguage);
        Builder.FillReadingRow(OnRow, OnChips, entry.Onyomi, Roman, Resources);
        Builder.FillReadingRow(KunRow, KunChips, entry.Kunyomi, Roman, Resources);
        Snap.FillKanjiStats(StatsPanel, entry, Resources);
        KanjiPanel.Visibility = (StatsPanel.Children.Count > 0 || entry.Onyomi.Length > 0 || entry.Kunyomi.Length > 0)
            ? Visibility.Visible : Visibility.Collapsed;
        SetFooter(Builder.FormatKanjiFooter(match.PackId, match.PackTitle, match.PackAttribution));
    }

    private void SetFooter(string text, string? tooltip = null)
    {
        FooterPacksPanel.Children.Clear();
        FooterPacksPanel.Visibility = Visibility.Collapsed;
        SourceLinks.SetText(Frame.SourceLabel, text);
        Frame.SourceLabel.ToolTip = string.IsNullOrWhiteSpace(tooltip) ? text : tooltip;
        Frame.SourceLabel.Visibility = Frame.Footer.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
