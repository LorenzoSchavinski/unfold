using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Unfold.Capture;
using Unfold.Dictionary;
using Unfold.Models;

namespace Unfold.UI.Dictionary;

public partial class DictionaryCardWindow : Window
{
    private const int KanjiHoverDelayMs = 180;
    private const int MaxKanjiMeanings = 5;

    private const double MaxWidthSlack = 24.0;
    private const double BodyLineHeightRatio = 1.48;
    private const double HeadwordLineHeightRatio = 1.38;
    private const double KanjiGlyphSizeRatio = 2.05;

    private const string Separator = " · ";
    private const string NoticeFallbackTitle = "Notice";
    private const string NoMatchMessage = "No dictionary entry found.";
    private const string NoPacksMessage = "No dictionary packs are enabled.";

    private static string? s_preferredPackId;

    private readonly DispatcherTimer _kanjiHoverTimer;
    private DictionaryLookupResult? _currentResult;
    private string? _currentSurface;
    private IReadOnlyList<DictionaryPackOption>? _currentPacks;
    private FormattedPackView? _currentPackView;
    private string _currentCardExpression = string.Empty;
    private string _currentCardReading = string.Empty;
    private bool _isExpanded;
    private string? _kanjiTabCharacter;
    private string? _pendingHoverKanji;
    private bool _hasPlayedEntrance;
    private bool _isNoticeMode;

    public DictionaryCardWindow(int depth)
    {
        Depth = depth;
        InitializeComponent();
        PopupMotionHelper.PrepareEntrance(CardBorder, CardSlideTransform);
        Loaded += OnWindowLoaded;

        _kanjiHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(KanjiHoverDelayMs) };
        _kanjiHoverTimer.Tick += KanjiHoverTimer_Tick;
    }

    public int Depth { get; }
    public bool IsLocked { get; private set; }
    public string CurrentQuery { get; private set; } = string.Empty;

    public event Action<DictionaryCardWindow>? LockToggleRequested;
    public event Action<DictionaryCardWindow>? PointerEnteredCard;
    public event Action<DictionaryCardWindow>? PointerLeftCard;
    public event Action<DictionaryCardWindow>? ContentChanged;
    public event Action<DictionaryCardWindow, string, ScreenPoint>? KanjiHovered;
    public event Action<DictionaryCardWindow, string, ScreenPoint>? KanjiClicked;
    public event Action? DragStarted;
    public event Action<ScreenPoint>? DragEnded;

    public void ApplyAppearance(AppearanceSettings appearance)
    {
        AppearanceSettings clean = appearance.Sanitize();
        Width = clean.PopupWidth;
        MaxWidth = clean.PopupWidth + MaxWidthSlack;
        FontFamily = ThemeApplicator.CreateFontFamily(clean.FontFamily);

        double bodySize = clean.PopupFontSize;
        double headwordSize = bodySize + 2.0;
        double readingSize = Math.Max(13.0, bodySize);
        Resources["BodyFontSize"] = bodySize;
        Resources["BodyLineHeight"] = Math.Round(bodySize * BodyLineHeightRatio);
        Resources["BodyFontWeight"] = ThemeApplicator.ParseFontWeight(clean.PopupFontWeight);
        Resources["HeadwordFontSize"] = headwordSize;
        Resources["HeadwordLineHeight"] = Math.Round(headwordSize * HeadwordLineHeightRatio);
        Resources["ReadingFontSize"] = readingSize;
        Resources["ReadingLineHeight"] = Math.Round(readingSize * BodyLineHeightRatio);
        Resources["ReadingChipFontSize"] = Math.Max(13.0, bodySize - 0.5);
        Resources["CandidatePillFontSize"] = Math.Max(12.5, bodySize - 1.0);
        Resources["HeadingFontSize"] = Math.Max(11.5, bodySize - 2.0);
        Resources["WarningChipFontSize"] = Math.Max(10.5, bodySize - 2.5);
        Resources["KanjiGlyphFontSize"] = Math.Round(bodySize * KanjiGlyphSizeRatio);
    }

    public void SetLookupResult(DictionaryLookupResult result)
    {
        if (!result.HasAnyResult)
        {
            SetNotice(result.QueryDisplay, result.HasEnabledPacks ? NoMatchMessage : NoPacksMessage);
            return;
        }

        CurrentQuery = result.QueryDisplay;
        if (result.Matches.Count == 0 && result.HoveredKanji is { } kanji)
        {
            ShowLookupKanji(result, kanji);
            return;
        }

        ShowSurface(result, result.Matches[0].MatchedSurface);
    }

    public void SetKanjiResult(DictionaryKanjiMatch match)
    {
        CurrentQuery = match.Entry.Character;
        RenderKanji(match);
    }

    public void SetNotice(string title, string message)
    {
        ResetContent();
        _isNoticeMode = true;
        CurrentQuery = title;
        HeadwordText.Inlines.Add(new Run(string.IsNullOrWhiteSpace(title) ? NoticeFallbackTitle : title));
        NoticeText.Text = message;
        NoticeText.Visibility = Visibility.Visible;
        PopupCardLayoutHelper.ApplyNoticeChrome(LockButton, LockSweepBorder);
    }

    public void SetLocked(bool locked)
    {
        bool wasLocked = IsLocked;
        IsLocked = locked;
        PopupCardLayoutHelper.ApplyLockedChrome(
            CardBorder, LockButton, LockSweepBorder, locked, wasLocked);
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
        _kanjiHoverTimer.Stop();
        _kanjiHoverTimer.Tick -= KanjiHoverTimer_Tick;
        base.OnClosed(e);
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_hasPlayedEntrance) return;
        _hasPlayedEntrance = true;
        PopupMotionHelper.PlayEntrance(CardBorder, CardSlideTransform);
    }

    private void ResetContent()
    {
        StopPendingKanjiHover();
        _isNoticeMode = false;
        _currentResult = null;
        _currentSurface = null;
        _currentPacks = null;
        _currentPackView = null;
        _currentCardExpression = string.Empty;
        _currentCardReading = string.Empty;
        _isExpanded = false;
        LockButton.Visibility = Visibility.Visible;
        WordHeaderPanel.Visibility = Visibility.Visible;
        KanjiHeaderGrid.Visibility = Visibility.Collapsed;
        HeadwordText.Inlines.Clear();
        ReadingText.Visibility = Visibility.Collapsed;
        _kanjiTabCharacter = null;
        CandidateStrip.Children.Clear();
        CandidateStrip.Visibility = Visibility.Collapsed;
        InflectionPill.Visibility = Visibility.Collapsed;
        NoticeText.Visibility = Visibility.Collapsed;
        EntriesPanel.Children.Clear();
        EntriesScroll.Visibility = Visibility.Collapsed;
        KanjiPanel.Visibility = Visibility.Collapsed;
        FooterPacksPanel.Children.Clear();
        FooterPacksPanel.Visibility = Visibility.Collapsed;
        FooterText.Visibility = Visibility.Collapsed;
        FooterContainer.Visibility = Visibility.Collapsed;
    }

    public bool TryActivateWordTab(string term)
    {
        if (_currentResult is not { } result) return false;
        string? surface = result.CandidateSurfaces.FirstOrDefault(s => string.Equals(s, term, StringComparison.OrdinalIgnoreCase));
        if (surface is null) return false;
        if (surface != _currentSurface) SelectCandidate(() => ShowSurface(result, surface));
        return true;
    }

    private void ShowSurface(DictionaryLookupResult result, string surface)
    {
        List<DictionaryTermMatch> surfaceMatches = result.Matches
            .Where(m => string.Equals(m.MatchedSurface, surface, StringComparison.Ordinal))
            .ToList();
        IReadOnlyList<DictionaryPackOption> packs = DictionaryCardContentBuilder.BuildPackOptions(surfaceMatches, result.Packs);
        string activePackId = packs.Count > 1 && s_preferredPackId is not null
            && packs.Any(p => string.Equals(p.PackId, s_preferredPackId, StringComparison.Ordinal))
            ? s_preferredPackId
            : packs[0].PackId;
        ShowPack(result, surface, packs, activePackId);
    }

    private void ShowPack(DictionaryLookupResult result, string surface, IReadOnlyList<DictionaryPackOption> packs, string activePackId)
    {
        ResetContent();
        _currentResult = result;
        _currentSurface = surface;
        _currentPacks = packs;

        DictionaryPackOption activePack = packs.First(p => string.Equals(p.PackId, activePackId, StringComparison.Ordinal));
        DictionaryTermMatch primary = activePack.Entries[0];

        RenderHeadword(primary.Expression, primary.Reading);
        RenderCandidateStrip(result, surface);
        if (primary.InflectionReasons.Count > 0)
        {
            InflectionText.Text = "← " + surface + Separator + string.Join(Separator, primary.InflectionReasons);
            InflectionPill.Visibility = Visibility.Visible;
        }

        _currentCardExpression = primary.Expression;
        _currentCardReading = primary.Reading;
        _currentPackView = DictionarySenseFormatter.FormatPackView(
            activePack.Entries, activePack.PackMatch, primary.Expression, primary.Reading);
        RenderCurrentPackView();
        EntriesScroll.Visibility = Visibility.Visible;

        DictionaryCardContentBuilder.RenderFooterPacks(
            FooterPacksPanel, FooterText, packs, activePack.PackId, SelectPack, Resources);
        FooterContainer.Visibility = packs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EntriesScroll.ScrollToTop();
    }

    private void RenderCurrentPackView()
    {
        if (_currentPackView is null) return;
        DictionaryCardContentBuilder.RenderPackView(
            EntriesPanel, _currentPackView, _isExpanded, _currentCardExpression, _currentCardReading, ToggleExpand, Resources);
    }

    private void ToggleExpand()
    {
        if (_currentPackView is null) return;
        _isExpanded = !_isExpanded;
        RenderCurrentPackView();
        ContentChanged?.Invoke(this);
    }

    private void SelectPack(string packId)
    {
        if (_currentResult is null || _currentSurface is null || _currentPacks is null) return;
        s_preferredPackId = packId;
        ShowPack(_currentResult, _currentSurface, _currentPacks, packId);
        ContentChanged?.Invoke(this);
    }

    private void ShowLookupKanji(DictionaryLookupResult result, DictionaryKanjiMatch kanji)
    {
        RenderKanji(kanji);
        _currentResult = result;
        RenderCandidateStrip(result, activeSurface: null);
    }

    private void RenderKanji(DictionaryKanjiMatch match)
    {
        ResetContent();
        DictionaryKanjiEntry entry = match.Entry;

        WordHeaderPanel.Visibility = Visibility.Collapsed;
        KanjiHeaderGrid.Visibility = Visibility.Visible;
        KanjiGlyphText.Text = entry.Character;
        KanjiMeaningsText.Text = string.Join(", ", entry.Meanings.Take(MaxKanjiMeanings));

        DictionaryCardContentBuilder.FillReadingRow(OnRow, OnChips, entry.Onyomi, Resources);
        DictionaryCardContentBuilder.FillReadingRow(KunRow, KunChips, entry.Kunyomi, Resources);

        StatsPanel.Children.Clear();
        if (entry.Strokes is int strokes) StatsPanel.Children.Add(DictionaryCardContentBuilder.CreateChip($"Strokes {strokes}", "StatChipTextStyle", Resources));
        if (entry.Grade is int grade) StatsPanel.Children.Add(DictionaryCardContentBuilder.CreateChip($"Grade {grade}", "StatChipTextStyle", Resources));
        if (entry.Frequency is int frequency) StatsPanel.Children.Add(DictionaryCardContentBuilder.CreateChip($"Freq #{frequency}", "StatChipTextStyle", Resources));
        bool hasStats = StatsPanel.Children.Count > 0;
        StatsPanel.Visibility = hasStats ? Visibility.Visible : Visibility.Collapsed;

        bool hasDetails = hasStats || entry.Onyomi.Length > 0 || entry.Kunyomi.Length > 0;
        KanjiPanel.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;
        SetFooter(DictionaryCardContentBuilder.FormatKanjiFooter(match.PackTitle, match.PackAttribution));
    }

    // A null activeSurface marks the hovered kanji tab as the selected one.
    private void RenderCandidateStrip(DictionaryLookupResult result, string? activeSurface)
    {
        DictionaryKanjiMatch? kanjiTab = result.Matches.Count > 0 ? result.HoveredKanji : null;
        _kanjiTabCharacter = kanjiTab?.Entry.Character;
        if (result.CandidateSurfaces.Count <= 1 && kanjiTab is null) return;

        foreach (string surface in result.CandidateSurfaces)
        {
            bool isActive = string.Equals(surface, activeSurface, StringComparison.Ordinal);
            CandidateStrip.Children.Add(DictionaryCardContentBuilder.CreatePill(
                surface, isActive, () => SelectCandidate(() => ShowSurface(result, surface)), Resources));
        }

        if (kanjiTab is not null)
        {
            CandidateStrip.Children.Add(DictionaryCardContentBuilder.CreatePill(
                $"Kanji: {kanjiTab.Entry.Character}",
                activeSurface is null,
                () => SelectCandidate(() => ShowLookupKanji(result, kanjiTab)),
                Resources));
        }

        CandidateStrip.Visibility = Visibility.Visible;
    }

    // Switching tabs can change card height, so the manager re-clamps the card to the monitor.
    private void SelectCandidate(Action select)
    {
        select();
        ContentChanged?.Invoke(this);
    }

    private void RenderHeadword(string expression, string reading)
    {
        int plainStart = 0;
        int index = 0;
        while (index < expression.Length)
        {
            Rune.DecodeFromUtf16(expression.AsSpan(index), out Rune rune, out int length);
            if (WordScanHelpers.IsCjkIdeograph(rune))
            {
                if (index > plainStart) HeadwordText.Inlines.Add(new Run(expression[plainStart..index]));
                HeadwordText.Inlines.Add(CreateKanjiRun(expression.Substring(index, length)));
                plainStart = index + length;
            }

            index += length;
        }

        if (plainStart < expression.Length) HeadwordText.Inlines.Add(new Run(expression[plainStart..]));

        bool showReading = DictionaryCardContentBuilder.IsDistinctReading(expression, reading);
        ReadingText.Text = showReading ? reading : string.Empty;
        ReadingText.Visibility = showReading ? Visibility.Visible : Visibility.Collapsed;
    }

    private KanjiRun CreateKanjiRun(string character)
    {
        var run = new KanjiRun(character) { Cursor = Cursors.Hand };
        run.MouseEnter += KanjiRun_MouseEnter;
        run.MouseLeave += KanjiRun_MouseLeave;
        run.MouseLeftButtonDown += KanjiRun_MouseLeftButtonDown;
        return run;
    }

    private void SetFooter(string text)
    {
        FooterPacksPanel.Children.Clear();
        FooterPacksPanel.Visibility = Visibility.Collapsed;
        FooterText.Text = text;
        FooterText.ToolTip = text;
        FooterText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FooterContainer.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void KanjiRun_MouseEnter(object sender, MouseEventArgs e)
    {
        var run = (KanjiRun)sender;
        TextDecoration underline = TextDecorations.Underline[0].Clone();
        underline.Pen = new Pen((Brush)FindResource("AccentTermBrush"), 1.0);
        run.SetResourceReference(TextElement.ForegroundProperty, "AccentTermBrush");
        run.TextDecorations = new TextDecorationCollection { underline };

        if (run.Character == _kanjiTabCharacter) return;
        _pendingHoverKanji = run.Character;
        _kanjiHoverTimer.Stop();
        _kanjiHoverTimer.Start();
    }

    private void KanjiRun_MouseLeave(object sender, MouseEventArgs e)
    {
        var run = (KanjiRun)sender;
        run.ClearValue(TextElement.ForegroundProperty);
        run.ClearValue(Inline.TextDecorationsProperty);
        StopPendingKanjiHover();
    }

    private void KanjiRun_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        StopPendingKanjiHover();
        KanjiClicked?.Invoke(this, ((KanjiRun)sender).Character, PopupSlot.GetCursorPhysicalPoint());
    }

    private void KanjiHoverTimer_Tick(object? sender, EventArgs e)
    {
        _kanjiHoverTimer.Stop();
        if (_pendingHoverKanji is not { } character) return;
        _pendingHoverKanji = null;
        KanjiHovered?.Invoke(this, character, PopupSlot.GetCursorPhysicalPoint());
    }

    private void StopPendingKanjiHover()
    {
        _kanjiHoverTimer.Stop();
        _pendingHoverKanji = null;
    }

    private void CardContentGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        PopupMotionHelper.UpdateRoundedClip(CardContentGrid, 11.0);

    private void CardBorder_MouseEnter(object sender, MouseEventArgs e) => PointerEnteredCard?.Invoke(this);

    private void CardBorder_MouseLeave(object sender, MouseEventArgs e)
    {
        StopPendingKanjiHover();
        PointerLeftCard?.Invoke(this);
    }

    private void HeaderDragArea_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isNoticeMode || e.OriginalSource is KanjiRun) return;
        if (PopupCardLayoutHelper.IsInsideButton(e.OriginalSource as DependencyObject)) return;
        StopPendingKanjiHover();
        DragStarted?.Invoke();
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { DragEnded?.Invoke(PopupPositioner.GetWindowCenterPhysical(this)); }
    }

    private void LockButton_Click(object sender, RoutedEventArgs e) => LockToggleRequested?.Invoke(this);

    // Headword runs that open kanji cards; header dragging steps aside for them so clicks land.
    private sealed class KanjiRun : Run
    {
        public KanjiRun(string character) : base(character) => Character = character;

        public string Character { get; }
    }
}
