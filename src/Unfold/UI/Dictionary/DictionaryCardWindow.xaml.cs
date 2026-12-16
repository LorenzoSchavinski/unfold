using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using Unfold.Capture;
using Unfold.Dictionary;
using Unfold.Models;
using Builder = Unfold.UI.Dictionary.DictionaryCardContentBuilder;
using Snap = Unfold.UI.Dictionary.DictionaryCardSnapshotHelper;

namespace Unfold.UI.Dictionary;

public partial class DictionaryCardWindow : Window
{
    private const int MaxKanjiMeanings = 5;
    private const string Sep = " · ";

    private DictionaryLookupResult? _result;
    private string? _surface;
    private IReadOnlyList<DictionaryPackOption>? _packs;
    private DictionaryPackOption? _activePack;
    private FormattedPackView? _packView;
    private DictionaryKanjiMatch? _kanji;
    private DictionarySnapshotPayload? _snapshot;
    private string _cardExpr = string.Empty;
    private string _cardRead = string.Empty;
    private bool _expanded;
    private bool _playedEntrance;
    private bool _isNotice;
    private bool _showRoman;
    private RomanizationSource _romanSource;

    public DictionaryCardWindow(int depth)
    {
        Depth = depth;
        InitializeComponent();
        SaveErrorBar.Tag = RomanizationText.Tag = Builder.NonContentTag;
        PopupMotionHelper.PrepareEntrance(CardShell, CardSlideTransform);
        Loaded += OnWindowLoaded;
    }

    public int Depth { get; }
    public bool IsLocked { get; private set; }
    public string CurrentQuery { get; private set; } = string.Empty;
    internal SaveWriteIntent? FailedSaveIntent { get; set; }

    public event Action<DictionaryCardWindow>? LockToggleRequested;
    public event Action<DictionaryCardWindow>? SaveToggleRequested;
    public event EventHandler? RetrySaveRequested;
    public event Action<DictionaryCardWindow>? ActiveViewChanged;
    public event Action<DictionaryCardWindow>? PointerEnteredCard;
    public event Action<DictionaryCardWindow>? PointerLeftCard;
    public event Action<DictionaryCardWindow>? ContentChanged;
    public event Action? DragStarted;
    public event Action<ScreenPoint>? DragEnded;

    public void ApplySettings(AppSettings settings)
    {
        Snap.ApplyAppearance(this, settings.Appearance);
        if (_showRoman == settings.ShowDictionaryRomanization) return;
        _showRoman = settings.ShowDictionaryRomanization;
        if (_kanji is { } kanji) RenderKanjiCore(kanji);
        else if (_packView is not null) RenderWordViews();
    }

    public void SetLookupResult(DictionaryLookupResult result)
    {
        if (!result.HasAnyResult)
        {
            SetNotice(result.QueryDisplay, result.HasEnabledPacks ? "No dictionary entry found." : "No dictionary packs are enabled.");
            return;
        }

        CurrentQuery = result.QueryDisplay;
        if (result.Matches.Count == 0 && result.HoveredKanji is { } kanji) { ShowLookupKanji(result, kanji); return; }
        ShowSurface(result, result.Matches[0].MatchedSurface);
    }

    public void SetSavedSnapshot(DictionarySnapshotPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ResetContent();
        _snapshot = payload;
        if (payload.Kanji is { } kanji)
        {
            CurrentQuery = kanji.Character;
            RenderKanjiCore(Snap.HydrateKanjiMatch(kanji));
            RenderSavedTabs(payload, kanji, showingKanji: true);
            return;
        }

        string expr = string.IsNullOrWhiteSpace(payload.Expression) ? payload.Query : payload.Expression;
        string read = payload.Reading ?? string.Empty;
        CurrentQuery = string.IsNullOrWhiteSpace(payload.Query) ? expr : payload.Query;
        if (payload.KanjiTab is { } tab) RenderSavedTabs(payload, tab, showingKanji: false);
        Snap.RenderHeadword(HeadwordText, ReadingText, expr, read);
        RenderInflection(string.IsNullOrWhiteSpace(payload.InflectionSurface) ? CurrentQuery : payload.InflectionSurface, payload.InflectionReasons);

        _cardExpr = expr;
        _cardRead = read;
        _romanSource = new(payload.SourceLanguage);
        _packView = Snap.HydrateFormattedView(payload);
        RenderWordViews();
        EntriesScroll.Visibility = Visibility.Visible;
        (string footerText, string footerTooltip) = Snap.FormatOfflineFooter(payload);
        SetFooter(footerText, footerTooltip);
        EntriesScroll.ScrollToTop();
    }

    public void SetSavedState(bool isSaved) => Snap.ApplySavedButtonState(SaveButton, isSaved);

    public void ShowSaveError(string? message)
    {
        bool show = !string.IsNullOrWhiteSpace(message);
        bool changed = SaveErrorBar.Visibility != (show ? Visibility.Visible : Visibility.Collapsed);
        SaveErrorText.Text = show ? message!.Trim() : string.Empty;
        SaveErrorBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (changed) ContentChanged?.Invoke(this);
    }

    public WordUpsertRequest? TryBuildSnapshotRequest(WordCollectionKind collection, CaptureContext? capture)
    {
        if (_isNotice) return null;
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
        _isNotice = true;
        CurrentQuery = title;
        SaveButton.Visibility = Visibility.Collapsed;
        HeadwordText.Inlines.Add(new Run(string.IsNullOrWhiteSpace(title) ? "Notice" : title));
        NoticeText.Text = message;
        NoticeText.Visibility = Visibility.Visible;
        PopupCardLayoutHelper.ApplyNoticeChrome(LockButton, LockSweepBorder);
    }

    public void SetLocked(bool locked)
    {
        bool wasLocked = IsLocked;
        IsLocked = locked;
        PopupCardLayoutHelper.ApplyLockedChrome(CardBorder, CardShadowBorder, LockButton, LockSweepBorder, locked, wasLocked);
    }

    public void SetLockProgress(double fraction) =>
        PopupMotionHelper.SetLockProgressVisual(LockSweepBorder, CardBorder, IsLocked ? 0.0 : fraction);

    public bool TryGetPhysicalBounds(out Rect physicalBounds, out double dpiScale) =>
        PopupCardLayoutHelper.TryGetPhysicalBounds(this, out physicalBounds, out dpiScale);

    public bool ContainsPhysicalPoint(ScreenPoint physicalPoint) =>
        PopupCardLayoutHelper.ContainsPhysicalPoint(this, physicalPoint);

    internal bool TryGetLookupAtPhysicalPoint(
        ScreenPoint physicalPoint, [NotNullWhen(true)] out CursorTextSpan? span, out string term) =>
        DictionaryCardHitTester.TryGetLookupAtPhysicalPoint(this, physicalPoint, out span, out term);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.MakeNoActivateToolWindow(new WindowInteropHelper(this).Handle);
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= OnWindowLoaded;
        base.OnClosed(e);
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_playedEntrance) return;
        _playedEntrance = true;
        PopupMotionHelper.PlayEntrance(CardShell, CardSlideTransform);
    }

    private void ResetContent()
    {
        _isNotice = _expanded = false;
        _result = null; _surface = null; _packs = null; _activePack = null;
        _packView = null; _kanji = null; _snapshot = null; FailedSaveIntent = null;
        _cardExpr = _cardRead = SaveErrorText.Text = string.Empty;
        _romanSource = default;

        SaveButton.Visibility = LockButton.Visibility = WordHeaderPanel.Visibility = Visibility.Visible;
        HeadwordText.Inlines.Clear();
        CandidateStrip.Children.Clear();
        EntriesPanel.Children.Clear();
        FooterPacksPanel.Children.Clear();
        SaveErrorBar.Visibility = KanjiHeaderGrid.Visibility = ReadingText.Visibility = RomanizationText.Visibility =
            CandidateStrip.Visibility = InflectionPill.Visibility = NoticeText.Visibility =
            EntriesScroll.Visibility = KanjiPanel.Visibility = FooterPacksPanel.Visibility =
            FooterText.Visibility = FooterContainer.Visibility = Visibility.Collapsed;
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
        Builder.RenderPackView(EntriesPanel, _packView, _expanded, _cardExpr, _cardRead, Roman, ToggleExpand, Resources);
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
        ContentChanged?.Invoke(this);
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
        FooterText.Text = text;
        FooterText.ToolTip = string.IsNullOrWhiteSpace(tooltip) ? text : tooltip;
        FooterText.Visibility = FooterContainer.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CardContentGrid_SizeChanged(object sender, SizeChangedEventArgs e) => PopupMotionHelper.UpdateRoundedClip(CardContentGrid);
    private void CardBorder_MouseEnter(object sender, MouseEventArgs e) => PointerEnteredCard?.Invoke(this);
    private void CardBorder_MouseLeave(object sender, MouseEventArgs e) => PointerLeftCard?.Invoke(this);

    private void HeaderDragArea_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isNotice) return;
        if (PopupCardLayoutHelper.IsInsideButton(e.OriginalSource as DependencyObject)) return;
        DragStarted?.Invoke();
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { DragEnded?.Invoke(PopupPositioner.GetWindowCenterPhysical(this)); }
    }

    private void LockButton_Click(object sender, RoutedEventArgs e) => LockToggleRequested?.Invoke(this);
    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveToggleRequested?.Invoke(this);
    private void SaveRetryButton_Click(object sender, RoutedEventArgs e) => RetrySaveRequested?.Invoke(this, EventArgs.Empty);
}
