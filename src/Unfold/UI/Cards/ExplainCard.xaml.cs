using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Unfold.UI.Views;
using Unfold.Models;

namespace Unfold.UI;

public partial class ExplainCard : LookupCard
{
    private const int NestedTermHoverDelayMs = 180;

    private readonly DispatcherTimer _nestedHoverTimer;
    private string? _pendingHoverTerm;
    private string? _officialDocsUrl;
    private string _followUpPrompt = string.Empty;
    private AppSettings? _lastSettings;
    private AppearanceSettings _lastAppearance = new();
    private string _displayedTitle = string.Empty;
    private string? _displayedTopic;
    private Func<string, bool>? _isTermSaved;
    private string? _streamingPartialSummary;
    private string? _translatedSummary;
    private string? _translatedExample;
    private string _targetTranslateShortCode = "TR";
    private string _originalShortCode = "EN";
    private bool _hasSavedChat;
    private bool _isTranslating;

    public ExplainCard()
    {
        InitializeComponent();
        PointerLeftCard += _ => StopPendingHover();
        DragStarted += StopPendingHover;
        Unloaded += OnUnloaded;

        _nestedHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(NestedTermHoverDelayMs) };
        _nestedHoverTimer.Tick += NestedHoverTimer_Tick;
    }

    public bool IsShowingTranslation { get; private set; }
    public string CurrentTerm { get; private set; } = string.Empty;
    public UnfoldDefinition? CurrentDefinition { get; private set; }
    public string FollowUpPrompt => _followUpPrompt;

    public event Action<ExplainCard, string, ScreenPoint>? NestedTermHovered;
    public event Action<ExplainCard, string, ScreenPoint>? NestedTermClicked;
    public event Action<ExplainCard>? TranslateToggleRequested;
    public event Action<ExplainCard>? AskDeeperRequested;
    public event Action<ExplainCard>? SearchWebRequested;

    public void ApplyAppearance(AppearanceSettings appearance)
    {
        _lastAppearance = appearance.Sanitize();
        ApplyCardAppearance(_lastAppearance);
        RenderTitle();
    }

    public void SetLoading(string term, bool isWarming = false)
    {
        string message = isWarming ? "Warming up AI (first lookup takes longer)..." : "Looking up...";
        ResetToStatus(term, string.Empty, message, "TextMutedBrush");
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
        IsNotice = true;
        PopupCardLayoutHelper.ApplyNoticeChrome(Frame.Pin, Frame.Sweep);
    }

    public void SetStreamingSummary(string term, string partialSummary, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        ApplyAppearance(settings.Appearance);
        _lastSettings = settings;
        CurrentTerm = term ?? string.Empty;
        _displayedTitle = CurrentTerm;
        _displayedTopic = null;
        RenderTitle();
        _streamingPartialSummary = partialSummary;

        if (!string.IsNullOrWhiteSpace(partialSummary))
            RenderSummary(partialSummary, Array.Empty<string>(), settings, static _ => false);
    }

    internal void SetSavedSnapshot(ExplainSnapshotPayload payload, AppSettings settings,
        Func<string, bool> isTermSaved, bool isSaved, bool hasSavedChat,
        bool canSearchWeb = false, bool hasAlternateVersion = false)
    {
        SetDefinition(payload.DisplayedDefinition, settings, isTermSaved, isSaved, canSearchWeb, hasAlternateVersion, hasSavedChat);
        if (!payload.IsShowingTranslation || string.IsNullOrWhiteSpace(payload.TranslatedSummary)) return;

        string target = string.IsNullOrWhiteSpace(payload.TargetLanguageCode)
            ? settings.TranslateLanguage : payload.TargetLanguageCode.Trim();
        string code = target.Length <= 4 ? target.ToUpperInvariant() : ProviderModelCatalog.GetLanguageShortCode(target);
        SetTranslatedContent(payload.TranslatedSummary, payload.TranslatedExample, code);
    }

    public void SetDefinition(
        UnfoldDefinition definition, AppSettings settings, Func<string, bool> isTermSaved,
        bool isSaved = false, bool canSearchWeb = false, bool hasAlternateVersion = false, bool hasSavedChat = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(isTermSaved);

        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        StopPendingHover();
        ResetTranslationState();
        IsNotice = false;
        _hasSavedChat = hasSavedChat;

        ApplyAppearance(settings.Appearance);
        _lastSettings = settings;
        _isTermSaved = isTermSaved;
        _streamingPartialSummary = null;

        CurrentTerm = definition.Term;
        CurrentDefinition = definition;
        Frame.Pin.Visibility = Visibility.Visible;

        RenderSummary(definition.Summary, definition.RelatedTerms, settings, isTermSaved);
        ApplyExtras(definition, settings, definition.QuickExample);
        UpdateTranslateButtonVisibility(settings);
        _displayedTitle = definition.Term;
        _displayedTopic = string.IsNullOrWhiteSpace(definition.Topic) ? null : definition.Topic.Trim();
        RenderTitle();
        SetSavedState(isSaved);

        PopupCardLayoutHelper.ApplySearchWebButtonForDefinition(
            SearchWebButton, definition, canSearchWeb, hasAlternateVersion);

        Frame.SourceLabel.Text = PopupCardLayoutHelper.FormatProviderBadge(definition);
        Frame.Footer.Visibility = Visibility.Visible;
    }

    public void SetWebSearchState(bool searching, bool noExtraMatch = false) =>
        PopupCardLayoutHelper.ApplySearchWebButtonState(SearchWebButton, Frame.Footer, searching, noExtraMatch);

    public void SetTranslationLoading()
    {
        _isTranslating = true;
        TranslateToggleButton.IsEnabled = false;
        TranslateToggleButton.Content = "...";
        TranslateToggleButton.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        PopupCardLayoutHelper.StartPulse(TranslateToggleButton);
    }

    public void SetTranslatedContent(string translatedSummary, string? translatedExample, string targetShortCode)
    {
        ArgumentNullException.ThrowIfNull(translatedSummary);

        StopPendingHover();
        _isTranslating = false;
        IsShowingTranslation = true;
        _translatedSummary = translatedSummary;
        _translatedExample = translatedExample;
        if (!string.IsNullOrWhiteSpace(targetShortCode)) _targetTranslateShortCode = targetShortCode.Trim();

        AppSettings settings = _lastSettings ?? new AppSettings();
        RenderSummary(translatedSummary, Array.Empty<string>(), settings, static _ => false);
        if (CurrentDefinition is UnfoldDefinition def) ApplyExtras(def, settings, translatedExample ?? def.QuickExample);
        PopupCardLayoutHelper.SetTranslateButtonStyle(
            TranslateToggleButton, _originalShortCode, "TextPrimaryBrush", "Show original", Visibility.Visible);
    }

    public void ShowOriginalContent()
    {
        StopPendingHover();
        _isTranslating = false;
        IsShowingTranslation = false;

        AppSettings settings = _lastSettings ?? new AppSettings();
        if (CurrentDefinition is UnfoldDefinition def)
        {
            RenderSummary(def.Summary, def.RelatedTerms, settings, _isTermSaved ?? (static _ => false));
            ApplyExtras(def, settings, def.QuickExample);
        }

        PopupCardLayoutHelper.SetTranslateButtonStyle(
            TranslateToggleButton, _targetTranslateShortCode, "TextPrimaryBrush", $"Translate to {settings.TranslateLanguage}");
    }

    public void SetTranslationError(string message)
    {
        _isTranslating = false;
        IsShowingTranslation = false;
        PopupCardLayoutHelper.SetTranslateButtonStyle(
            TranslateToggleButton, _targetTranslateShortCode, "DangerBrush",
            string.IsNullOrWhiteSpace(message) ? "Translation failed" : message.Trim());
    }

    public void RefreshForSettings(AppSettings settings, Func<string, bool> isTermSaved, bool isSaved)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(isTermSaved);

        ApplyAppearance(settings.Appearance);
        _lastSettings = settings;
        _isTermSaved = isTermSaved;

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
                TranslateToggleButton, _originalShortCode, "TextPrimaryBrush", "Show original", Visibility.Visible);
        }
        else
        {
            RenderSummary(def.Summary, def.RelatedTerms, settings, isTermSaved);
            ApplyExtras(def, settings, def.QuickExample);
        }

        SetSavedState(isSaved);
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
        ResetToStatus(term, "Lookup error",
            string.IsNullOrWhiteSpace(message) ? "Could not load definition." : message.Trim(), "DangerBrush");
    }

    public bool TryGetWordAtPhysicalPoint(ScreenPoint physicalPoint, out string word) =>
        PopupCardLayoutHelper.TryGetWordAtPhysicalPoint(this, SummaryTextBlock, ExampleText, IsNotice, physicalPoint, out word);

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopPendingHover();
        PopupCardLayoutHelper.StopPulse(SearchWebButton);
        PopupCardLayoutHelper.StopPulse(TranslateToggleButton);
        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
    }

    private void ResetToStatus(string term, string fallbackTerm, string message, string brushKey)
    {
        PopupCardLayoutHelper.StopPulse(SummaryTextBlock);
        PopupCardLayoutHelper.StopPulse(SearchWebButton);
        PopupCardLayoutHelper.StopPulse(TranslateToggleButton);
        StopPendingHover();
        ResetTranslationState();
        ClearWriteError();
        IsNotice = false;
        _hasSavedChat = false;

        CurrentTerm = term ?? string.Empty;
        CurrentDefinition = null;
        _officialDocsUrl = null;
        DocsLinkButton.ToolTip = null;
        _followUpPrompt = string.Empty;
        _streamingPartialSummary = null;

        _displayedTitle = string.IsNullOrWhiteSpace(CurrentTerm) ? fallbackTerm : CurrentTerm;
        _displayedTopic = null;
        Frame.Pin.Visibility = Visibility.Visible;
        RenderTitle();

        CardText.ApplyRendering(SummaryTextBlock, message);
        SummaryTextBlock.Inlines.Clear();
        SummaryTextBlock.SetResourceReference(TextElement.ForegroundProperty, brushKey);
        SummaryTextBlock.Inlines.Add(new Run(message));

        ExtrasPanel.Visibility = Visibility.Collapsed;
        Frame.Footer.Visibility = Visibility.Collapsed;
    }

    private void RenderSummary(
        string summary, IReadOnlyList<string> relatedTerms, AppSettings settings, Func<string, bool> isTermSaved)
    {
        SummaryTextBlock.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
        CardText.ApplyRendering(SummaryTextBlock, summary);
        SummaryInlineRenderer.Render(
            SummaryTextBlock, summary, IsPreview ? [] : relatedTerms, isTermSaved, settings.BionicReadingEnabled,
            OnNestedTermHoverStart, StopPendingHover, OnNestedTermClick);
    }

    private void ApplyExtras(UnfoldDefinition def, AppSettings settings, string? exampleContent)
    {
        (_officialDocsUrl, _followUpPrompt) = PopupCardLayoutHelper.ApplyExtras(
            def, settings, exampleContent, ExampleText, ExampleBorder,
            DocsLinkButton, AskDeeperButton, ExtrasActionsPanel, ExtrasPanel, _hasSavedChat);
        if (IsPreview)
        {
            ExtrasActionsPanel.Visibility = Visibility.Collapsed;
            ExtrasPanel.Visibility = ExampleBorder.Visibility;
        }
    }

    private void UpdateTranslateButtonVisibility(AppSettings settings) =>
        PopupCardLayoutHelper.UpdateTranslateButton(
            TranslateToggleButton, settings, IsShowingTranslation, _isTranslating, ShowOriginalContent,
            out _targetTranslateShortCode, out _originalShortCode);

    private void ResetTranslationState()
    {
        PopupCardLayoutHelper.StopPulse(TranslateToggleButton);
        _isTranslating = false;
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

    private void RenderTitle() => TermText.SetContent(_displayedTitle, _displayedTopic, _lastAppearance);

    private void TranslateToggleButton_Click(object sender, RoutedEventArgs e) => TranslateToggleRequested?.Invoke(this);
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
