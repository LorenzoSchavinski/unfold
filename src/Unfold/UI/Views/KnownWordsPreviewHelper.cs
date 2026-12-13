using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Unfold.Capture;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.UI;

internal readonly record struct PreviewElements(
    TextBlock TermText,
    TextBlock TopicText,
    UIElement TopicPill,
    TextBlock SummaryText,
    TextBlock ExampleText,
    UIElement ExampleBorder,
    TextBlock MetaText);

internal static class KnownWordsPreviewHelper
{
    public static ScreenPoint ComputeCardAnchor(
        Popup? previewPopup,
        FrameworkElement? sourceElement,
        ItemsControl? itemsControl)
    {
        if (previewPopup is { IsOpen: true, Child: FrameworkElement { IsLoaded: true } previewChild } &&
            PresentationSource.FromVisual(previewChild) is not null)
        {
            Point pt = previewChild.PointToScreen(new Point(0, 0));
            return new ScreenPoint((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
        }

        if (sourceElement is not null && PresentationSource.FromVisual(sourceElement) is not null)
        {
            const double previewMarginDip = 10.0;
            Point pt = sourceElement.PointToScreen(new Point(previewMarginDip, sourceElement.ActualHeight + 6.0 + previewMarginDip));
            return new ScreenPoint((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
        }

        if (itemsControl is not null)
        {
            if (itemsControl.Items.Count > 0 &&
                itemsControl.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement firstContainer &&
                PresentationSource.FromVisual(firstContainer) is not null)
            {
                FrameworkElement target = VisualTreeHelper.GetChildrenCount(firstContainer) > 0 &&
                    VisualTreeHelper.GetChild(firstContainer, 0) is FrameworkElement firstRow &&
                    PresentationSource.FromVisual(firstRow) is not null
                    ? firstRow
                    : firstContainer;
                Point pt = target.PointToScreen(new Point(0, target.ActualHeight + 6.0));
                return new ScreenPoint((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
            }

            if (PresentationSource.FromVisual(itemsControl) is not null)
            {
                Point pt = itemsControl.PointToScreen(new Point(0, 42.0));
                return new ScreenPoint((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
            }
        }

        return NativeMethods.GetCursorPos(out NativeMethods.POINT cursor)
            ? new ScreenPoint(cursor.X, cursor.Y)
            : new ScreenPoint(200, 200);
    }

    public static bool IsInsideButton(DependencyObject? source, DependencyObject stopAt)
    {
        for (DependencyObject? current = source; current is not null && !ReferenceEquals(current, stopAt);)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            DependencyObject? parent = current is Visual or Visual3D ? VisualTreeHelper.GetParent(current) : null;
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    public static void PopulateCachedPreview(
        in PreviewElements elements,
        CachedDefinitionEntry entry,
        SettingsStore? settingsStore,
        FrameworkElement resourceHost,
        bool hasSavedChat = false)
    {
        UnfoldDefinition def = entry.Definition;
        elements.TermText.Text = def.Term;
        ApplyTopic(elements, def.Topic);

        bool bionicEnabled = settingsStore?.Current.BionicReadingEnabled == true;
        FontWeight baseWeight = settingsStore is not null
            ? ThemeApplicator.ParseFontWeight(settingsStore.Current.Appearance.PopupFontWeight)
            : (resourceHost.TryFindResource("PopupBodyFontWeight") is FontWeight weight ? weight : FontWeights.Normal);

        elements.SummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        elements.SummaryText.FontStyle = FontStyles.Normal;
        elements.SummaryText.FontWeight = baseWeight;
        ApplySummaryLineHeight(elements.SummaryText);
        elements.SummaryText.Inlines.Clear();
        SummaryInlineRenderer.Render(
            elements.SummaryText,
            def.Summary,
            Array.Empty<string>(),
            static _ => false,
            bionicEnabled,
            static _ => { },
            static () => { },
            static _ => { });

        if (!string.IsNullOrWhiteSpace(def.QuickExample))
        {
            elements.ExampleText.Text = def.QuickExample;
            elements.ExampleBorder.Visibility = Visibility.Visible;
        }
        else
        {
            elements.ExampleBorder.Visibility = Visibility.Collapsed;
        }

        string meta = $"{FormatRelativeTime(entry.SavedAtUtc)} · hover preview · from cache";
        elements.MetaText.Text = hasSavedChat ? $"{meta} · Saved chat" : meta;
        elements.MetaText.Visibility = Visibility.Visible;
    }

    public static void PopulateMissingPreview(
        in PreviewElements elements,
        string displayTerm,
        string topic,
        bool hasSavedChat = false)
    {
        elements.TermText.Text = displayTerm;
        ApplyTopic(elements, topic);

        elements.SummaryText.Inlines.Clear();
        elements.SummaryText.Text = "Summary no longer in cache";
        elements.SummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        elements.SummaryText.FontStyle = FontStyles.Italic;
        ApplySummaryLineHeight(elements.SummaryText);
        elements.ExampleBorder.Visibility = Visibility.Collapsed;
        if (hasSavedChat)
        {
            elements.MetaText.Text = "hover preview · Saved chat";
            elements.MetaText.Visibility = Visibility.Visible;
        }
        else
        {
            elements.MetaText.Text = string.Empty;
            elements.MetaText.Visibility = Visibility.Collapsed;
        }
    }

    public static string FormatRelativeTime(DateTimeOffset timestampUtc)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        TimeSpan elapsed = nowUtc - timestampUtc;

        if (elapsed.TotalSeconds < 60)
        {
            return "just now";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return $"{(int)elapsed.TotalMinutes}m ago";
        }

        if (elapsed.TotalHours < 24)
        {
            return $"{(int)elapsed.TotalHours}h ago";
        }

        if (elapsed.TotalDays < 7)
        {
            return $"{(int)elapsed.TotalDays}d ago";
        }

        DateTimeOffset local = timestampUtc.ToLocalTime();
        string format = local.Year == nowUtc.ToLocalTime().Year ? "MMM d" : "MMM d, yyyy";
        return local.ToString(format, CultureInfo.CurrentCulture);
    }

    private static void ApplyTopic(in PreviewElements elements, string? topic)
    {
        if (!string.IsNullOrWhiteSpace(topic))
        {
            elements.TopicText.Text = topic;
            elements.TopicPill.Visibility = Visibility.Visible;
        }
        else
        {
            elements.TopicPill.Visibility = Visibility.Collapsed;
        }
    }

    private static void ApplySummaryLineHeight(TextBlock summaryText)
    {
        summaryText.LineHeight = double.IsFinite(summaryText.FontSize)
            ? Math.Round(summaryText.FontSize * 1.48)
            : 19;
    }
}
