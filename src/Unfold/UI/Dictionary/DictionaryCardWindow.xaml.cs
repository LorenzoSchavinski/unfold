using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    private const int MaxEntries = 4;
    private const int MaxTagsPerEntry = 4;
    private const int MaxGlossesPerEntry = 6;
    private const int MaxKanjiMeanings = 5;

    // Same appearance scaling PopupCardLayoutHelper.ApplyAppearance gives PopupCardWindow.
    private const double MaxWidthSlack = 24.0;
    private const double BodyLineHeightRatio = 1.48;
    private const double HeadwordSizeBoost = 1.5;
    private const double KanjiGlyphSizeRatio = 2.05;

    private const string Separator = " · ";
    private const string PackSeparator = "; ";
    private const string NoticeFallbackTitle = "Notice";
    private const string NoMatchMessage = "No dictionary entry found.";
    private const string NoPacksMessage = "No dictionary packs are enabled.";

    private readonly DispatcherTimer _kanjiHoverTimer;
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

        // Body styles read these keys through DynamicResource, so rendered entries restyle in place.
        Resources["BodyFontSize"] = clean.PopupFontSize;
        Resources["BodyLineHeight"] = Math.Round(clean.PopupFontSize * BodyLineHeightRatio);
        Resources["BodyFontWeight"] = ThemeApplicator.ParseFontWeight(clean.PopupFontWeight);
        Resources["HeadwordFontSize"] = clean.PopupFontSize + HeadwordSizeBoost;
        Resources["KanjiGlyphFontSize"] = Math.Round(clean.PopupFontSize * KanjiGlyphSizeRatio);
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
        PopupCardLayoutHelper.ApplyNoticeChrome(LockButton, LockProgressTrack, LockProgressScale);
    }

    public void SetLocked(bool locked)
    {
        bool wasLocked = IsLocked;
        IsLocked = locked;
        PopupCardLayoutHelper.ApplyLockedChrome(
            CardBorder, LockButton, LockProgressTrack, LockProgressScale, locked, wasLocked);
    }

    public void SetLockProgress(double fraction) =>
        PopupMotionHelper.SetLockProgressVisual(LockProgressTrack, LockProgressScale, IsLocked ? 0.0 : fraction);

    public bool TryGetPhysicalBounds(out Rect physicalBounds, out double dpiScale) =>
        PopupCardLayoutHelper.TryGetPhysicalBounds(this, out physicalBounds, out dpiScale);

    public bool ContainsPhysicalPoint(ScreenPoint physicalPoint) =>
        PopupCardLayoutHelper.ContainsPhysicalPoint(this, physicalPoint);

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
        FooterContainer.Visibility = Visibility.Collapsed;
    }

    private void ShowSurface(DictionaryLookupResult result, string surface)
    {
        ResetContent();

        // Every candidate surface comes from at least one match, so the list is never empty.
        List<DictionaryTermMatch> entries = result.Matches
            .Where(match => string.Equals(match.MatchedSurface, surface, StringComparison.Ordinal))
            .Take(MaxEntries)
            .ToList();
        DictionaryTermMatch primary = entries[0];

        RenderHeadword(primary.Expression, primary.Reading);
        RenderCandidateStrip(result, surface);
        if (primary.InflectionReasons.Count > 0)
        {
            InflectionText.Text = "← " + surface + Separator + string.Join(Separator, primary.InflectionReasons);
            InflectionPill.Visibility = Visibility.Visible;
        }

        RenderEntries(entries);
        SetFooter(string.Join(
            PackSeparator,
            entries.DistinctBy(entry => entry.PackId).Select(entry => FormatPack(entry.PackTitle, entry.PackAttribution))));
        EntriesScroll.ScrollToTop();
    }

    private void ShowLookupKanji(DictionaryLookupResult result, DictionaryKanjiMatch kanji)
    {
        RenderKanji(kanji);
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

        FillReadingRow(OnRow, OnChips, entry.Onyomi);
        FillReadingRow(KunRow, KunChips, entry.Kunyomi);

        StatsPanel.Children.Clear();
        if (entry.Strokes is int strokes) StatsPanel.Children.Add(CreateChip($"Strokes {strokes}", "StatChipTextStyle"));
        if (entry.Grade is int grade) StatsPanel.Children.Add(CreateChip($"Grade {grade}", "StatChipTextStyle"));
        if (entry.Frequency is int frequency) StatsPanel.Children.Add(CreateChip($"Freq #{frequency}", "StatChipTextStyle"));
        bool hasStats = StatsPanel.Children.Count > 0;
        StatsPanel.Visibility = hasStats ? Visibility.Visible : Visibility.Collapsed;

        bool hasDetails = hasStats || entry.Onyomi.Length > 0 || entry.Kunyomi.Length > 0;
        KanjiPanel.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;
        SetFooter(FormatPack(match.PackTitle, match.PackAttribution));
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
            CandidateStrip.Children.Add(CreatePill(surface, isActive, () => ShowSurface(result, surface)));
        }

        if (kanjiTab is not null)
        {
            CandidateStrip.Children.Add(CreatePill(
                $"Kanji: {kanjiTab.Entry.Character}", activeSurface is null, () => ShowLookupKanji(result, kanjiTab)));
        }

        CandidateStrip.Visibility = Visibility.Visible;
    }

    private ToggleButton CreatePill(string label, bool isActive, Action select)
    {
        var pill = new ToggleButton { Style = LocalStyle("CandidatePillStyle"), Content = label, IsChecked = isActive };
        // Switching tabs can change card height, so the manager re-clamps the card to the monitor.
        pill.Click += (_, _) =>
        {
            select();
            ContentChanged?.Invoke(this);
        };
        return pill;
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

        bool showReading = IsDistinctReading(expression, reading);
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

    private void RenderEntries(List<DictionaryTermMatch> entries)
    {
        bool showEntryHeaders = entries.Count > 1;
        for (int i = 0; i < entries.Count; i++)
        {
            DictionaryTermMatch entry = entries[i];
            var body = new StackPanel();
            if (showEntryHeaders) body.Children.Add(CreateEntryHeader(entry));
            if (entry.Tags.Count > 0) body.Children.Add(CreateTagRow(entry.Tags));

            int glossCount = Math.Min(entry.Glosses.Count, MaxGlossesPerEntry);
            for (int g = 0; g < glossCount; g++) body.Children.Add(CreateGlossRow(g + 1, entry.Glosses[g]));

            var container = new Border { Child = body };
            if (i > 0) container.Style = LocalStyle("EntryDividerStyle");
            EntriesPanel.Children.Add(container);
        }

        EntriesScroll.Visibility = Visibility.Visible;
    }

    private TextBlock CreateEntryHeader(DictionaryTermMatch entry)
    {
        var header = new TextBlock { Style = LocalStyle("EntryHeaderTextStyle") };
        header.Inlines.Add(new Run(entry.Expression));
        if (!IsDistinctReading(entry.Expression, entry.Reading)) return header;

        var reading = new Run(" " + entry.Reading) { FontWeight = FontWeights.Normal };
        reading.SetResourceReference(TextElement.ForegroundProperty, "AccentTermBrush");
        header.Inlines.Add(reading);
        return header;
    }

    private WrapPanel CreateTagRow(IReadOnlyList<string> tags)
    {
        var row = new WrapPanel { Style = LocalStyle("TagRowStyle") };
        foreach (string tag in tags.Take(MaxTagsPerEntry)) row.Children.Add(CreateChip(tag, "TagChipTextStyle"));
        return row;
    }

    private Grid CreateGlossRow(int number, string gloss)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var glossText = new TextBlock { Style = LocalStyle("GlossTextStyle"), Text = gloss };
        Grid.SetColumn(glossText, 1);
        row.Children.Add(new TextBlock { Style = LocalStyle("GlossNumberTextStyle"), Text = $"{number}." });
        row.Children.Add(glossText);
        return row;
    }

    private void FillReadingRow(UIElement row, Panel chips, string[] readings)
    {
        chips.Children.Clear();
        foreach (string reading in readings) chips.Children.Add(CreateChip(reading, "ReadingChipTextStyle"));
        row.Visibility = readings.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border CreateChip(string text, string textStyleKey) => new()
    {
        Style = LocalStyle("ChipStyle"),
        Child = new TextBlock { Style = LocalStyle(textStyleKey), Text = text }
    };

    private Style LocalStyle(string key) => (Style)Resources[key];

    private void SetFooter(string text)
    {
        FooterText.Text = text;
        FooterText.ToolTip = text;
        FooterContainer.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatPack(string title, string attribution) =>
        string.IsNullOrWhiteSpace(attribution) ? title : title + Separator + attribution;

    private static bool IsDistinctReading(string expression, string reading) =>
        reading.Length > 0 && !string.Equals(reading, expression, StringComparison.Ordinal);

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
