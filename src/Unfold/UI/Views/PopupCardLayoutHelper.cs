using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using Unfold.Capture;
using Unfold.Models;

namespace Unfold.UI;

internal static class PopupCardLayoutHelper
{
    internal static void ApplyAppearance(
        Window window,
        AppearanceSettings appearance,
        TextBlock summaryText,
        TextBlock termText,
        TextBlock topicText,
        TextBlock providerBadgeText)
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
        termText.FontSize = clean.PopupFontSize + 1.5;
        topicText.FontFamily = family;
        providerBadgeText.FontFamily = family;
    }

    internal static string FormatProviderBadge(UnfoldDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        string badge = definition.UsedWebSearch && definition.FoundWebInfo
            ? $"{definition.ProviderUsed} · Web"
            : definition.ProviderUsed;
        return definition.FromCache ? $"{badge} · saved" : badge;
    }

    internal static bool TryGetPhysicalBounds(Window window, out Rect bounds, out double dpiScale)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (!window.IsVisible || !window.IsLoaded || window.ActualWidth <= 0 || window.ActualHeight <= 0 ||
            PresentationSource.FromVisual(window) is null)
        {
            bounds = Rect.Empty;
            dpiScale = 1.0;
            return false;
        }

        Point topLeft = window.PointToScreen(new Point(0, 0));
        Point bottomRight = window.PointToScreen(new Point(window.ActualWidth, window.ActualHeight));
        double width = bottomRight.X - topLeft.X;
        double height = bottomRight.Y - topLeft.Y;
        if (width <= 0 || height <= 0)
        {
            bounds = Rect.Empty;
            dpiScale = 1.0;
            return false;
        }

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
        Button button,
        UnfoldDefinition definition,
        bool canSearchWeb,
        bool hasAlternateVersion)
    {
        ArgumentNullException.ThrowIfNull(button);
        ArgumentNullException.ThrowIfNull(definition);

        StopPulse(button);
        if (hasAlternateVersion)
        {
            if (definition.UsedWebSearch && definition.FoundWebInfo)
                ApplyButtonStyle(button, "Original", true, "TextPrimaryBrush", "Show pre-web answer");
            else
                ApplyButtonStyle(button, "Web", true, "TextPrimaryBrush", "Show web-searched answer");
            return;
        }

        if (definition.UsedWebSearch && definition.FoundWebInfo)
        {
            button.Visibility = Visibility.Collapsed;
            return;
        }

        if (definition.UsedWebSearch && !definition.FoundWebInfo)
        {
            ApplyButtonStyle(button, "No extra web match", false, "TextPrimaryBrush", "No matching extra web info found");
            return;
        }

        ApplyButtonStyle(
            button,
            "Search web",
            true,
            "TextPrimaryBrush",
            "Re-check this term with a live web search",
            canSearchWeb ? Visibility.Visible : Visibility.Collapsed);
    }

    internal static void SetTranslateButtonStyle(Button button, string content, string foregroundKey, string tooltip)
    {
        ArgumentNullException.ThrowIfNull(button);
        StopPulse(button);
        ApplyButtonStyle(button, content, true, foregroundKey, tooltip, visibility: null);
    }

    internal static void ApplyKnownButtonState(Button button, bool alreadyKnown)
    {
        ArgumentNullException.ThrowIfNull(button);
        button.IsEnabled = true;
        button.Content = alreadyKnown ? "Close" : "Got it";
        button.ToolTip = alreadyKnown
            ? "Already marked known. Click to close"
            : "Mark as known and close";
    }

    public static void ApplyNoticeChrome(
        Button lockButton,
        Border lockSweepBorder)
    {
        ArgumentNullException.ThrowIfNull(lockButton);
        ArgumentNullException.ThrowIfNull(lockSweepBorder);

        lockButton.Visibility = Visibility.Collapsed;
        PopupMotionHelper.SetLockProgressVisual(lockSweepBorder, lockSweepBorder, 0.0);
    }

    public static void ApplyLockedChrome(
        Border cardBorder,
        Button lockButton,
        Border lockSweepBorder,
        bool locked,
        bool wasLocked)
    {
        cardBorder.SetResourceReference(
            Border.BorderBrushProperty,
            locked ? "BorderLockedBrush" : "BorderSubtleBrush");
        lockButton.Content = locked ? "Pinned" : "Pin";
        lockButton.ToolTip = locked ? "Unpin and close" : "Pin card";
        lockButton.SetResourceReference(Control.ForegroundProperty, locked ? "AccentMintBrush" : "TextPrimaryBrush");
        if (locked)
        {
            PopupMotionHelper.SetLockProgressVisual(lockSweepBorder, cardBorder, 0.0);
            if (!wasLocked) PopupMotionHelper.PlayLockPulse(cardBorder, lockButton);
        }
    }

    internal static bool IsInsideButton(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            current = current is Visual || current is Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    internal static (string? DocsUrl, string FollowUpPrompt) ApplyExtras(
        UnfoldDefinition def,
        AppSettings settings,
        string? exampleContent,
        TextBlock exampleText,
        Border exampleBorder,
        Button docsLinkButton,
        Button askDeeperButton,
        Panel extrasActionsPanel,
        Panel extrasPanel,
        bool hasSavedChat = false)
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

    private static void ApplyButtonStyle(
        Button button,
        string content,
        bool isEnabled,
        string foregroundKey,
        string toolTip,
        Visibility? visibility = Visibility.Visible)
    {
        button.Content = content;
        button.IsEnabled = isEnabled;
        button.SetResourceReference(Control.ForegroundProperty, foregroundKey);
        button.ToolTip = toolTip;
        if (visibility.HasValue) button.Visibility = visibility.Value;
    }
}
