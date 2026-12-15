using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using Unfold.Capture;
using Unfold.Models;
using Unfold.Storage;
using Unfold.UI.Views;

namespace Unfold.UI;

internal static class PopupCardLayoutHelper
{
    internal static void ApplyAppearance(Window window, AppearanceSettings appearance,
        TextBlock summaryText, TextBlock termText, TextBlock topicText, TextBlock providerBadgeText)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(appearance);
        ArgumentNullException.ThrowIfNull(summaryText);
        ArgumentNullException.ThrowIfNull(termText);
        ArgumentNullException.ThrowIfNull(topicText);
        ArgumentNullException.ThrowIfNull(providerBadgeText);

        AppearanceSettings clean = appearance.Sanitize();
        window.Width = clean.PopupWidth;
        window.MaxWidth = clean.PopupWidth + 24;

        FontFamily family = ThemeApplicator.CreateFontFamily(clean.FontFamily);
        summaryText.FontFamily = family;
        summaryText.FontSize = clean.PopupFontSize;
        summaryText.LineHeight = Math.Round(clean.PopupFontSize * 1.48);
        summaryText.FontWeight = ThemeApplicator.ParseFontWeight(clean.PopupFontWeight);

        termText.FontFamily = family;
        termText.FontSize = CardTypography.TitleFontSize(clean.PopupFontSize);
        topicText.FontFamily = family;
        providerBadgeText.FontFamily = family;
    }

    internal static string FormatProviderBadge(UnfoldDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        string badge = definition.UsedWebSearch && definition.FoundWebInfo
            ? $"{definition.ProviderUsed} · Web"
            : definition.ProviderUsed;
        return definition.FromCache ? $"{badge} · cached" : badge;
    }

    internal static bool TryGetPhysicalBounds(Window window, out Rect bounds, out double dpiScale)
    {
        ArgumentNullException.ThrowIfNull(window);
        bounds = Rect.Empty;
        dpiScale = 1.0;

        if (!window.IsVisible || !window.IsLoaded || window.ActualWidth <= 0 || window.ActualHeight <= 0 ||
            PresentationSource.FromVisual(window) is null)
            return false;

        Point topLeft = window.PointToScreen(new Point(0, 0));
        Point bottomRight = window.PointToScreen(new Point(window.ActualWidth, window.ActualHeight));
        double width = bottomRight.X - topLeft.X;
        double height = bottomRight.Y - topLeft.Y;
        if (width <= 0 || height <= 0) return false;

        bounds = new Rect(topLeft, bottomRight);
        dpiScale = Math.Max(1.0, width / window.ActualWidth);
        return true;
    }

    internal static bool ContainsPhysicalPoint(Window window, ScreenPoint point) =>
        TryGetPhysicalBounds(window, out Rect bounds, out _) &&
        point.PhysicalX >= bounds.Left && point.PhysicalX <= bounds.Right &&
        point.PhysicalY >= bounds.Top && point.PhysicalY <= bounds.Bottom;

    internal static bool TryGetWordAtPhysicalPoint(
        PopupCardWindow window,
        TextBlock summaryText,
        TextBlock exampleText,
        bool isNoticeMode,
        ScreenPoint physicalPoint,
        out string word)
    {
        word = string.Empty;
        if (!window.IsLoaded || isNoticeMode || window.CurrentDefinition is null) return false;

        Point screenPoint = new Point(physicalPoint.PhysicalX, physicalPoint.PhysicalY);
        if (TryExtractWordFromTextBlock(summaryText, screenPoint, out word)) return true;
        return exampleText.IsVisible && TryExtractWordFromTextBlock(exampleText, screenPoint, out word);
    }

    private static bool TryExtractWordFromTextBlock(TextBlock textBlock, Point screenPoint, out string word)
    {
        word = string.Empty;
        if (TextPositionAt(textBlock, screenPoint) is not TextPointer position ||
            SummaryInlineRenderer.TryExtractWordAtPosition(position) is not { } extracted) return false;
        word = extracted;
        return true;
    }

    internal static TextPointer? TextPositionAt(TextBlock textBlock, Point screenPoint)
    {
        if (!textBlock.IsVisible || textBlock.ActualWidth <= 0 || textBlock.ActualHeight <= 0 ||
            PresentationSource.FromVisual(textBlock) is null)
            return null;

        Point localPoint = textBlock.PointFromScreen(screenPoint);
        if (localPoint.X < 0 || localPoint.Y < 0 ||
            localPoint.X > textBlock.ActualWidth || localPoint.Y > textBlock.ActualHeight)
            return null;

        return textBlock.GetPositionFromPoint(localPoint, snapToText: false);
    }

    internal static void StartPulse(UIElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var pulse = new DoubleAnimation(1.0, 0.42, new Duration(TimeSpan.FromMilliseconds(750)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        element.BeginAnimation(UIElement.OpacityProperty, pulse);
    }

    internal static void StopPulse(UIElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1.0;
    }

    internal static void ApplySearchWebButtonState(Button button, Border footerContainer, bool searching, bool noExtraMatch)
    {
        ArgumentNullException.ThrowIfNull(button);
        ArgumentNullException.ThrowIfNull(footerContainer);

        if (searching)
        {
            ApplyButtonStyle(button, "Searching web...", false, "TextPrimaryBrush", "Searching the web...");
            footerContainer.Visibility = Visibility.Visible;
            StartPulse(button);
            return;
        }

        StopPulse(button);
        if (noExtraMatch)
        {
            ApplyButtonStyle(button, "No extra web match", false, "TextPrimaryBrush", "No matching extra web info found");
            footerContainer.Visibility = Visibility.Visible;
            return;
        }

        ApplyButtonStyle(button, "Search web", true, "TextPrimaryBrush", "Re-check this term with a live web search");
    }

    internal static void ApplySearchWebButtonForDefinition(
        Button button, UnfoldDefinition definition, bool canSearchWeb, bool hasAlternateVersion)
    {
        ArgumentNullException.ThrowIfNull(button);
        ArgumentNullException.ThrowIfNull(definition);

        StopPulse(button);
        bool showingWeb = definition.UsedWebSearch && definition.FoundWebInfo;
        if (hasAlternateVersion)
        {
            ApplyButtonStyle(button, showingWeb ? "Original" : "Web", true, "TextPrimaryBrush",
                showingWeb ? "Show pre-web answer" : "Show web-searched answer");
            return;
        }

        if (showingWeb)
        {
            button.Visibility = Visibility.Collapsed;
            return;
        }

        if (definition.UsedWebSearch && !definition.FoundWebInfo)
        {
            ApplyButtonStyle(button, "No extra web match", false, "TextPrimaryBrush", "No matching extra web info found");
            return;
        }

        ApplyButtonStyle(button, "Search web", true, "TextPrimaryBrush", "Re-check this term with a live web search",
            canSearchWeb ? Visibility.Visible : Visibility.Collapsed);
    }

    internal static void SetTranslateButtonStyle(
        Button button, string content, string foregroundKey, string tooltip, Visibility? visibility = null)
    {
        ArgumentNullException.ThrowIfNull(button);
        StopPulse(button);
        ApplyButtonStyle(button, content, true, foregroundKey, tooltip, visibility);
    }

    internal static void UpdateTranslateButton(Button button, AppSettings settings, bool isShowingTranslation,
        bool isTranslating, Action showOriginal, out string targetShortCode, out string originalShortCode)
    {
        bool showTranslate = settings.ShowTranslateToggle &&
            !string.Equals(settings.OutputLanguage, settings.TranslateLanguage, StringComparison.OrdinalIgnoreCase);

        targetShortCode = ProviderModelCatalog.GetLanguageShortCode(settings.TranslateLanguage);
        originalShortCode = settings.OutputLanguage.StartsWith("Auto", StringComparison.OrdinalIgnoreCase)
            ? "Orig" : ProviderModelCatalog.GetLanguageShortCode(settings.OutputLanguage);

        // Keep an in-flight translation's spinner.
        if (showTranslate && isTranslating) return;

        StopPulse(button);
        if (!showTranslate && isShowingTranslation) showOriginal();

        button.Visibility = showTranslate ? Visibility.Visible : Visibility.Collapsed;
        if (showTranslate && !isShowingTranslation)
            SetTranslateButtonStyle(button, targetShortCode, "TextPrimaryBrush", $"Translate to {settings.TranslateLanguage}");
    }

    internal static void ApplySaveButtonState(Button button, bool isSaved)
    {
        ArgumentNullException.ThrowIfNull(button);
        button.IsEnabled = true;
        button.Content = isSaved ? "Saved ✓" : "Save";
        button.ToolTip = isSaved ? "Saved · Click to remove" : "Save this explanation";
        button.SetResourceReference(Control.ForegroundProperty, isSaved ? "AccentMintBrush" : "TextPrimaryBrush");
    }

    internal static void ApplyWriteError(Border errorBar, TextBlock errorText, string? message)
    {
        ArgumentNullException.ThrowIfNull(errorBar);
        ArgumentNullException.ThrowIfNull(errorText);
        bool hasError = !string.IsNullOrWhiteSpace(message);
        errorText.Text = hasError ? message!.Trim() : string.Empty;
        errorBar.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static WordUpsertRequest BuildExplainUpsertRequest(
        PopupSlot slot, UnfoldDefinition displayed, WordCollectionKind collection)
    {
        UnfoldDefinition? original = slot.OriginalDefinition is not null &&
            !ReferenceEquals(slot.OriginalDefinition, displayed)
            ? slot.OriginalDefinition with { FromCache = false }
            : null;
        // Keeps the other Web/Original version even while Original is shown, so reopened cards toggle offline.
        UnfoldDefinition? alternate = slot.GetAlternateDefinition();

        bool hasTranslation = !string.IsNullOrWhiteSpace(slot.CachedTranslatedSummary);
        string? surrounding = TrimMax(slot.Context.SurroundingParagraph, 600);
        string? sourceApp = string.IsNullOrWhiteSpace(slot.Context.SourceAppTitle) ? null : slot.Context.SourceAppTitle.Trim();
        string? topicHint = !string.IsNullOrWhiteSpace(slot.Context.TopicHint)
            ? slot.Context.TopicHint.Trim()
            : (string.IsNullOrWhiteSpace(displayed.Topic) ? null : displayed.Topic.Trim());

        // Copies so reopened cards never show "cached".
        var payload = new ExplainSnapshotPayload(
            DisplayedDefinition: displayed with { FromCache = false },
            OriginalDefinition: original,
            IsShowingWebDefinition: slot.IsShowingWebDefinition,
            TranslatedSummary: hasTranslation ? slot.CachedTranslatedSummary : null,
            TranslatedExample: hasTranslation ? slot.CachedTranslatedExample : null,
            TargetLanguageCode: hasTranslation ? slot.CachedTargetLanguage : null,
            IsShowingTranslation: hasTranslation && slot.Window.IsShowingTranslation,
            SurroundingContext: surrounding,
            SourceAppTitle: sourceApp,
            TopicHint: topicHint,
            AlternateSummary: alternate?.Summary,
            AlternateExample: alternate?.QuickExample,
            AlternateIsWeb: alternate is not null && !slot.IsShowingWebDefinition);

        string snippet = BuildSnippet(displayed.Summary, 160);
        string? topic = string.IsNullOrWhiteSpace(displayed.Topic) ? topicHint : displayed.Topic.Trim();

        return new WordUpsertRequest(
            Mode: UnfoldMode.Explain,
            Collection: collection,
            Term: displayed.Term,
            Reading: null,
            Topic: topic,
            Snippet: snippet,
            SourceAppTitle: sourceApp,
            Payload: new WordRecordPayload(Explain: payload));
    }

    internal static bool IsSlotSaved(WordsStore words, PopupSlot slot, UnfoldDefinition displayed)
    {
        WordUpsertRequest req = BuildExplainUpsertRequest(slot, displayed, WordCollectionKind.Saved);
        return words.HasMatchingSave(UnfoldMode.Explain, words.ComputeDedupeKey(req));
    }

    // Web-shown snapshots keep the full OriginalDefinition; Original-shown ones keep only the web text.
    internal static bool RestoreWebVersions(PopupSlot slot, ExplainSnapshotPayload payload)
    {
        UnfoldDefinition displayed = payload.DisplayedDefinition;
        if (payload.OriginalDefinition is { } original && payload.IsShowingWebDefinition)
        {
            slot.SetWebUpgrade(original, displayed);
            return true;
        }

        if (!payload.AlternateIsWeb || string.IsNullOrWhiteSpace(payload.AlternateSummary))
        {
            slot.ClearWebVersions();
            return false;
        }

        slot.SetWebUpgrade(displayed, displayed with
        {
            Summary = payload.AlternateSummary,
            QuickExample = payload.AlternateExample,
            UsedWebSearch = true,
            FoundWebInfo = true
        });
        _ = slot.ToggleWebVersion(); // back to the Original view it was saved in
        return true;
    }

    private static string? TrimMax(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed.Substring(0, maxLen).TrimEnd();
    }

    private static string BuildSnippet(string? summary, int maxLen)
    {
        string compact = WordsJournalCodec.CollapseWhitespace(summary);
        return compact.Length <= maxLen ? compact : compact.Substring(0, maxLen - 1).TrimEnd() + "…";
    }

    public static void ApplyNoticeChrome(Button lockButton, Border lockSweepBorder)
    {
        ArgumentNullException.ThrowIfNull(lockButton);
        ArgumentNullException.ThrowIfNull(lockSweepBorder);

        lockButton.Visibility = Visibility.Collapsed;
        PopupMotionHelper.SetLockProgressVisual(lockSweepBorder, lockSweepBorder, 0.0);
    }

    public static void ApplyLockedChrome(Border cardBorder, Border shadowHost, Button lockButton,
        Border lockSweepBorder, bool locked, bool wasLocked)
    {
        cardBorder.SetResourceReference(Border.BorderBrushProperty, locked ? "BorderLockedBrush" : "BorderSubtleBrush");
        lockButton.Content = locked ? "Pinned" : "Pin";
        lockButton.ToolTip = locked ? "Unpin and close" : "Pin card";
        lockButton.SetResourceReference(Control.ForegroundProperty, locked ? "AccentMintBrush" : "TextPrimaryBrush");
        if (locked)
        {
            PopupMotionHelper.SetLockProgressVisual(lockSweepBorder, cardBorder, 0.0);
            if (!wasLocked) PopupMotionHelper.PlayLockPulse(lockButton, shadowHost);
        }
    }

    internal static bool IsInsideButton(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is ButtonBase) return true;
            current = current is Visual || current is Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    internal static (string? DocsUrl, string FollowUpPrompt) ApplyExtras(
        UnfoldDefinition def, AppSettings settings, string? exampleContent, TextBlock exampleText, Border exampleBorder,
        Button docsLinkButton, Button askDeeperButton, Panel extrasActionsPanel, Panel extrasPanel, bool hasSavedChat = false)
    {
        bool showExample = settings.ShowQuickExample && !string.IsNullOrWhiteSpace(exampleContent);
        exampleText.Text = showExample ? exampleContent!.Trim() : string.Empty;
        exampleBorder.Visibility = showExample ? Visibility.Visible : Visibility.Collapsed;

        string? docsUrl;
        Uri? docsUri = null;
        bool showDocs = settings.ShowOfficialDocsLink && PopupSlot.TryGetHttpsUri(def.OfficialDocsUrl, out docsUri);
        if (showDocs && docsUri is not null)
        {
            docsUrl = docsUri.AbsoluteUri;
            docsLinkButton.Content = string.IsNullOrWhiteSpace(def.OfficialDocsLabel)
                ? "Official docs" : def.OfficialDocsLabel.Trim();
            docsLinkButton.ToolTip = docsUri.AbsoluteUri;
            docsLinkButton.Visibility = Visibility.Visible;
        }
        else
        {
            docsUrl = null;
            docsLinkButton.ToolTip = null;
            docsLinkButton.Visibility = Visibility.Collapsed;
        }

        bool showAskDeeper = settings.ShowAskDeeperButton || hasSavedChat;
        string followUpPrompt = showAskDeeper ? PopupSlot.BuildFollowUpPrompt(def) : string.Empty;
        askDeeperButton.Content = hasSavedChat ? "Continue chat" : "Ask deeper in chat";
        askDeeperButton.Visibility = showAskDeeper ? Visibility.Visible : Visibility.Collapsed;
        extrasActionsPanel.Visibility = (showDocs || showAskDeeper) ? Visibility.Visible : Visibility.Collapsed;
        extrasPanel.Visibility = (showExample || showDocs || showAskDeeper) ? Visibility.Visible : Visibility.Collapsed;
        return (docsUrl, followUpPrompt);
    }

    private static void ApplyButtonStyle(Button button, string content, bool isEnabled,
        string foregroundKey, string toolTip, Visibility? visibility = Visibility.Visible)
    {
        button.Content = content;
        button.IsEnabled = isEnabled;
        button.SetResourceReference(Control.ForegroundProperty, foregroundKey);
        button.ToolTip = toolTip;
        if (visibility.HasValue) button.Visibility = visibility.Value;
    }
}
