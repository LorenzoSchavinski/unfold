using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Unfold.Capture;
using Unfold.Models;

namespace Unfold.UI;

public partial class PopupCardWindow : Window
{
    private const int NestedTermHoverDelayMs = 180;

    private readonly DispatcherTimer _nestedHoverTimer;
    private string? _pendingHoverTerm;
    private string? _officialDocsUrl;
    private string _followUpPrompt = string.Empty;
    private AppSettings? _lastSettings;
    private Func<string, bool>? _lastIsKnown;
    private string? _streamingPartialSummary;
    private string? _translatedSummary;
    private string? _translatedExample;
    private string _targetTranslateShortCode = "TR";
    private string _originalShortCode = "EN";
    private bool _hasPlayedEntrance;
    private bool _isNoticeMode;
    private bool _hasSavedChat;

    public PopupCardWindow(int depth)
    {
        Depth = depth;
        InitializeComponent();
        PopupMotionHelper.PrepareEntrance(CardBorder, CardSlideTransform);
        Loaded += OnWindowLoaded;

        _nestedHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(NestedTermHoverDelayMs) };
        _nestedHoverTimer.Tick += NestedHoverTimer_Tick;
    }

    public int Depth { get; }
    public bool IsLocked { get; private set; }
    public bool IsShowingTranslation { get; private set; }
    public string CurrentTerm { get; private set; } = string.Empty;
    public UnfoldDefinition? CurrentDefinition { get; private set; }
    public string FollowUpPrompt => _followUpPrompt;

    public event Action<PopupCardWindow, string, ScreenPoint>? NestedTermHovered;
    public event Action<PopupCardWindow, string, ScreenPoint>? NestedTermClicked;
    public event Action<PopupCardWindow>? LockToggleRequested;
    public event Action<PopupCardWindow>? MarkKnownRequested;
    public event Action<PopupCardWindow>? TranslateToggleRequested;
    public event Action<PopupCardWindow>? AskDeeperRequested;
    public event Action<PopupCardWindow>? SearchWebRequested;
    public event Action<PopupCardWindow>? PointerEnteredCard;
    public event Action<PopupCardWindow>? PointerLeftCard;
    public event Action? DragStarted;
    public event Action<ScreenPoint>? DragEnded;

    public void ApplyAppearance(AppearanceSettings appearance) =>
        PopupCardLayoutHelper.ApplyAppearance(
            this, appearance, SummaryTextBlock, TermText, TopicText, ProviderBadgeText);

    public void SetLoading(string term, bool isWarming = false)
    {
        ResetToStatus(
            term,
            string.Empty,
            isWarming ? "Warming up AI (first lookup takes longer)..." : "Looking up...",
            "TextMutedBrush");
        PopupCardLayoutHelper.StartPulse(SummaryTextBlock);
    }

    public void SetStatus(string term, string message)
    {
        ResetToStatus(term, string.Empty, message, "TextMutedBrush");
        PopupCardLayoutHelper.StartPulse(SummaryTextBlock);
    }

    public void SetNotice(string title, string guidance)
    {
        ResetToStatus(title, "Notice", guidance ?? string.Empty, "TextSecondaryBrush");
        _isNoticeMode = true;
        PopupCardLayoutHelper.ApplyNoticeChrome(LockButton, LockProgressTrack, LockProgressScale);
    }

    public void SetStreamingSummary(string term, string partialSummary, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        ApplyAppearance(settings.Appearance);
        _lastSettings = settings;
        CurrentTerm = term ?? string.Empty;
        TermText.Text = CurrentTerm;
        _streamingPartialSummary = partialSummary;

        if (!string.IsNullOrWhiteSpace(partialSummary))
            RenderSummary(partialSummary, Array.Empty<string>(), settings, static _ => false);
    }

    public void SetDefinition(
        UnfoldDefinition definition,
        AppSettings settings,
        Func<string, bool> isKnown,
        bool canSearchWeb = false,
        bool hasAlternateVersion = false,
        bool hasSavedChat = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(isKnown);

        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        StopPendingHover();
        ResetTranslationState();
        _isNoticeMode = false;
        _hasSavedChat = hasSavedChat;

        ApplyAppearance(settings.Appearance);
        _lastSettings = settings;
        _lastIsKnown = isKnown;
        _streamingPartialSummary = null;

        CurrentTerm = definition.Term;
        CurrentDefinition = definition;
        TermText.Text = definition.Term;
        LockButton.Visibility = Visibility.Visible;

        bool hasTopic = !string.IsNullOrWhiteSpace(definition.Topic);
        TopicText.Text = hasTopic ? definition.Topic.Trim() : string.Empty;
        TopicPill.Visibility = hasTopic ? Visibility.Visible : Visibility.Collapsed;

        RenderSummary(definition.Summary, definition.RelatedTerms, settings, isKnown);
        ApplyExtras(definition, settings, definition.QuickExample);
        UpdateTranslateButtonVisibility(settings);
        UpdateKnownButtonState(isKnown(definition.Term));

        PopupCardLayoutHelper.ApplySearchWebButtonForDefinition(
            SearchWebButton, definition, canSearchWeb, hasAlternateVersion);

        ProviderBadgeText.Text = PopupCardLayoutHelper.FormatProviderBadge(definition);
        FooterContainer.Visibility = Visibility.Visible;
    }

    public void SetWebSearchState(bool searching, bool noExtraMatch = false) =>
        PopupCardLayoutHelper.ApplySearchWebButtonState(SearchWebButton, FooterContainer, searching, noExtraMatch);

    public void SetTranslationLoading()
    {
        TranslateToggleButton.IsEnabled = false;
        TranslateToggleButton.Content = "...";
        TranslateToggleButton.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        PopupCardLayoutHelper.StartPulse(TranslateToggleButton);
    }

    public void SetTranslatedContent(string translatedSummary, string? translatedExample, string targetShortCode)
    {
        ArgumentNullException.ThrowIfNull(translatedSummary);

        StopPendingHover();
        IsShowingTranslation = true;
        _translatedSummary = translatedSummary;
        _translatedExample = translatedExample;
        if (!string.IsNullOrWhiteSpace(targetShortCode)) _targetTranslateShortCode = targetShortCode.Trim();

        AppSettings settings = _lastSettings ?? new AppSettings();
        RenderSummary(translatedSummary, Array.Empty<string>(), settings, static _ => false);
        if (CurrentDefinition is UnfoldDefinition def) ApplyExtras(def, settings, translatedExample ?? def.QuickExample);
        PopupCardLayoutHelper.SetTranslateButtonStyle(
            TranslateToggleButton, _originalShortCode, "TextPrimaryBrush", "Show original");
    }

    public void ShowOriginalContent()
    {
        StopPendingHover();
        IsShowingTranslation = false;

        AppSettings settings = _lastSettings ?? new AppSettings();
        if (CurrentDefinition is UnfoldDefinition def)
        {
            RenderSummary(def.Summary, def.RelatedTerms, settings, _lastIsKnown ?? (static _ => false));
            ApplyExtras(def, settings, def.QuickExample);
        }

        PopupCardLayoutHelper.SetTranslateButtonStyle(
            TranslateToggleButton, _targetTranslateShortCode, "TextPrimaryBrush", $"Translate to {settings.TranslateLanguage}");
    }

    public void SetTranslationError(string message)
    {
        IsShowingTranslation = false;
        PopupCardLayoutHelper.SetTranslateButtonStyle(
            TranslateToggleButton,
            _targetTranslateShortCode,
            "DangerBrush",
            string.IsNullOrWhiteSpace(message) ? "Translation failed" : message.Trim());
    }

    public void RefreshForSettings(AppSettings settings, Func<string, bool> isKnown)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(isKnown);

        ApplyAppearance(settings.Appearance);
        _lastSettings = settings;
        _lastIsKnown = isKnown;

        if (CurrentDefinition is not UnfoldDefinition def)
        {
            if (!string.IsNullOrWhiteSpace(_streamingPartialSummary))
                SetStreamingSummary(CurrentTerm, _streamingPartialSummary, settings);
            return;
        }

        UpdateTranslateButtonVisibility(settings);
        if (IsShowingTranslation && !string.IsNullOrEmpty(_translatedSummary))
        {
            RenderSummary(_translatedSummary, Array.Empty<string>(), settings, static _ => false);
            ApplyExtras(def, settings, _translatedExample ?? def.QuickExample);
            PopupCardLayoutHelper.SetTranslateButtonStyle(
                TranslateToggleButton, _originalShortCode, "TextPrimaryBrush", "Show original");
        }
        else
        {
            RenderSummary(def.Summary, def.RelatedTerms, settings, isKnown);
            ApplyExtras(def, settings, def.QuickExample);
        }

        UpdateKnownButtonState(isKnown(def.Term));
    }

    public void SetHasSavedChat(bool hasSavedChat)
    {
        if (_hasSavedChat == hasSavedChat) return;
        _hasSavedChat = hasSavedChat;
        if (CurrentDefinition is UnfoldDefinition def && _lastSettings is AppSettings settings)
            ApplyExtras(def, settings, IsShowingTranslation ? _translatedExample ?? def.QuickExample : def.QuickExample);
    }

    public void SetError(string term, string message)
    {
        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        ResetToStatus(
            term, "Lookup error",
            string.IsNullOrWhiteSpace(message) ? "Could not load definition." : message.Trim(),
            "DangerBrush");
    }

    public void SetLocked(bool locked)
    {
        bool wasLocked = IsLocked;
        IsLocked = locked;
        PopupCardLayoutHelper.ApplyLockedChrome(
            CardBorder, LockButton, LockProgressTrack, LockProgressScale, locked, wasLocked);
    }

    public void SetLockProgress(double progress01) =>
        PopupMotionHelper.SetLockProgressVisual(LockProgressTrack, LockProgressScale, IsLocked ? 0.0 : progress01);

    internal bool TryGetPhysicalBounds(out Rect bounds, out double dpiScale) =>
        PopupCardLayoutHelper.TryGetPhysicalBounds(this, out bounds, out dpiScale);

    public bool ContainsPhysicalPoint(ScreenPoint point) =>
        PopupCardLayoutHelper.ContainsPhysicalPoint(this, point);

    public bool TryGetWordAtPhysicalPoint(ScreenPoint physicalPoint, out string word) =>
        PopupCardLayoutHelper.TryGetWordAtPhysicalPoint(this, SummaryTextBlock, ExampleText, _isNoticeMode, physicalPoint, out word);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.MakeNoActivateToolWindow(new WindowInteropHelper(this).Handle);
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= OnWindowLoaded;
        _nestedHoverTimer.Stop();
        _nestedHoverTimer.Tick -= NestedHoverTimer_Tick;
        PopupCardLayoutHelper.StopPulse(SearchWebButton);
        PopupCardLayoutHelper.StopPulse(TranslateToggleButton);
        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        base.OnClosed(e);
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_hasPlayedEntrance) return;
        _hasPlayedEntrance = true;
        PopupMotionHelper.PlayEntrance(CardBorder, CardSlideTransform);
    }

    private void ResetToStatus(string term, string fallbackTerm, string message, string brushKey)
    {
        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        PopupCardLayoutHelper.StopPulse(SearchWebButton);
        PopupCardLayoutHelper.StopPulse(TranslateToggleButton);
        StopPendingHover();
        ResetTranslationState();
        _isNoticeMode = false;
        _hasSavedChat = false;

        CurrentTerm = term ?? string.Empty;
        CurrentDefinition = null;
        _officialDocsUrl = null;
        DocsLinkButton.ToolTip = null;
        _followUpPrompt = string.Empty;
        _streamingPartialSummary = null;

        TermText.Text = string.IsNullOrWhiteSpace(CurrentTerm) ? fallbackTerm : CurrentTerm;
        TopicPill.Visibility = Visibility.Collapsed;
        LockButton.Visibility = Visibility.Visible;

        SummaryTextBlock.Inlines.Clear();
        SummaryTextBlock.SetResourceReference(TextElement.ForegroundProperty, brushKey);
        SummaryTextBlock.Inlines.Add(new Run(message));

        ExtrasPanel.Visibility = Visibility.Collapsed;
        FooterContainer.Visibility = Visibility.Collapsed;
    }

    private void RenderSummary(
        string summary,
        IReadOnlyList<string> relatedTerms,
        AppSettings settings,
        Func<string, bool> isKnown)
    {
        SummaryTextBlock.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
        SummaryInlineRenderer.Render(
            SummaryTextBlock, summary, relatedTerms, isKnown, settings.BionicReadingEnabled,
            OnNestedTermHoverStart, StopPendingHover, OnNestedTermClick);
    }

    private void ApplyExtras(UnfoldDefinition def, AppSettings settings, string? exampleContent) =>
        (_officialDocsUrl, _followUpPrompt) = PopupCardLayoutHelper.ApplyExtras(
            def, settings, exampleContent, ExampleText, ExampleBorder,
            DocsLinkButton, AskDeeperButton, ExtrasActionsPanel, ExtrasPanel, _hasSavedChat);

    private void UpdateTranslateButtonVisibility(AppSettings settings)
    {
        PopupCardLayoutHelper.StopPulse(TranslateToggleButton);
        bool showTranslate = settings.ShowTranslateToggle &&
            !string.Equals(settings.OutputLanguage, settings.TranslateLanguage, StringComparison.OrdinalIgnoreCase);

        _targetTranslateShortCode = ProviderModelCatalog.GetLanguageShortCode(settings.TranslateLanguage);
        _originalShortCode = settings.OutputLanguage.StartsWith("Auto", StringComparison.OrdinalIgnoreCase)
            ? "Orig" : ProviderModelCatalog.GetLanguageShortCode(settings.OutputLanguage);

        if (!showTranslate && IsShowingTranslation) ShowOriginalContent();

        TranslateToggleButton.Visibility = showTranslate ? Visibility.Visible : Visibility.Collapsed;
        if (showTranslate && !IsShowingTranslation)
            PopupCardLayoutHelper.SetTranslateButtonStyle(
                TranslateToggleButton, _targetTranslateShortCode, "TextPrimaryBrush", $"Translate to {settings.TranslateLanguage}");
    }

    private void UpdateKnownButtonState(bool alreadyKnown) =>
        PopupCardLayoutHelper.ApplyKnownButtonState(GotItButton, alreadyKnown);

    private void ResetTranslationState()
    {
        PopupCardLayoutHelper.StopPulse(TranslateToggleButton);
        IsShowingTranslation = false;
        _translatedSummary = null;
        _translatedExample = null;
        TranslateToggleButton.Visibility = Visibility.Collapsed;
        TranslateToggleButton.IsEnabled = true;
        TranslateToggleButton.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
    }

    private void OnNestedTermHoverStart(string canonicalTerm)
    {
        _pendingHoverTerm = canonicalTerm;
        _nestedHoverTimer.Stop();
        _nestedHoverTimer.Start();
    }

    private void OnNestedTermClick(string canonicalTerm)
    {
        StopPendingHover();
        NestedTermClicked?.Invoke(this, canonicalTerm, PopupSlot.GetCursorPhysicalPoint());
    }

    private void NestedHoverTimer_Tick(object? sender, EventArgs e)
    {
        _nestedHoverTimer.Stop();
        if (string.IsNullOrWhiteSpace(_pendingHoverTerm)) return;
        string term = _pendingHoverTerm;
        _pendingHoverTerm = null;
        NestedTermHovered?.Invoke(this, term, PopupSlot.GetCursorPhysicalPoint());
    }

    private void StopPendingHover() { _nestedHoverTimer.Stop(); _pendingHoverTerm = null; }

    private void CardContentGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        PopupMotionHelper.UpdateRoundedClip(CardContentGrid, 11.0);

    private void CardBorder_MouseEnter(object sender, MouseEventArgs e) => PointerEnteredCard?.Invoke(this);

    private void CardBorder_MouseLeave(object sender, MouseEventArgs e) { StopPendingHover(); PointerLeftCard?.Invoke(this); }

    private void HeaderDragArea_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isNoticeMode) return;
        if (PopupCardLayoutHelper.IsInsideButton(e.OriginalSource as DependencyObject)) return;
        StopPendingHover();
        DragStarted?.Invoke();
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { DragEnded?.Invoke(PopupPositioner.GetWindowCenterPhysical(this)); }
    }

    private void LockButton_Click(object sender, RoutedEventArgs e) => LockToggleRequested?.Invoke(this);

    private void TranslateToggleButton_Click(object sender, RoutedEventArgs e) => TranslateToggleRequested?.Invoke(this);

    private void GotItButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateKnownButtonState(alreadyKnown: true);
        MarkKnownRequested?.Invoke(this);
    }

    private void SearchWebButton_Click(object sender, RoutedEventArgs e) => SearchWebRequested?.Invoke(this);

    private void DocsLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!PopupSlot.TryGetHttpsUri(_officialDocsUrl, out Uri? uri) || uri is null) return;
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception) { }
        catch (InvalidOperationException) { }
    }

    private void AskDeeperButton_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentDefinition is null) return;
        AskDeeperRequested?.Invoke(this);
    }
}
