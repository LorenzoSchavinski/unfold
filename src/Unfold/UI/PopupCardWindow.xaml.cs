using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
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
    private const int CopiedConfirmationDurationMs = 1500;
    private const string DefaultAskDeeperText = "Ask deeper in chat";
    private const string CopiedAskDeeperText = "Copied for chat";
    private const string ClipboardBusyText = "Clipboard busy";

    private readonly DispatcherTimer _nestedHoverTimer;
    private readonly DispatcherTimer _copiedResetTimer;

    private string? _pendingHoverTerm;
    private string? _officialDocsUrl;
    private string? _followUpPrompt;

    public PopupCardWindow(int depth)
    {
        Depth = depth;
        InitializeComponent();

        _nestedHoverTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(NestedTermHoverDelayMs),
        };
        _nestedHoverTimer.Tick += NestedHoverTimer_Tick;

        _copiedResetTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(CopiedConfirmationDurationMs),
        };
        _copiedResetTimer.Tick += CopiedResetTimer_Tick;
    }

    public int Depth { get; }

    public bool IsLocked { get; private set; }

    public string CurrentTerm { get; private set; } = string.Empty;

    public UnfoldDefinition? CurrentDefinition { get; private set; }

    public event Action<PopupCardWindow, string, ScreenPoint>? NestedTermHovered;

    public event Action<PopupCardWindow, string, ScreenPoint>? NestedTermClicked;

    public event Action<PopupCardWindow>? LockToggleRequested;

    public event Action<PopupCardWindow>? MarkKnownRequested;

    public event Action<PopupCardWindow>? PointerEnteredCard;

    public event Action<PopupCardWindow>? PointerLeftCard;

    public void SetLoading(string term)
    {
        StopPendingHover();
        ResetAskDeeperButton();

        CurrentTerm = term ?? string.Empty;
        CurrentDefinition = null;
        _officialDocsUrl = null;
        _followUpPrompt = null;

        TermText.Text = CurrentTerm;
        TopicPill.Visibility = Visibility.Collapsed;

        SummaryTextBlock.Inlines.Clear();
        SummaryTextBlock.SetResourceReference(TextElement.ForegroundProperty, "TextMutedBrush");
        SummaryTextBlock.Inlines.Add(new Run("Looking up..."));

        ExtrasPanel.Visibility = Visibility.Collapsed;
        FooterContainer.Visibility = Visibility.Collapsed;
    }

    public void SetDefinition(UnfoldDefinition definition, AppSettings settings, Func<string, bool> isKnown)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(isKnown);

        StopPendingHover();
        ResetAskDeeperButton();

        CurrentTerm = definition.Term;
        CurrentDefinition = definition;

        TermText.Text = definition.Term;

        if (!string.IsNullOrWhiteSpace(definition.Topic))
        {
            TopicText.Text = definition.Topic.Trim();
            TopicPill.Visibility = Visibility.Visible;
        }
        else
        {
            TopicPill.Visibility = Visibility.Collapsed;
        }

        SummaryTextBlock.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
        RenderSummaryWithNestedTerms(definition.Summary, definition.RelatedTerms, isKnown);

        bool showExample = settings.ShowQuickExample && !string.IsNullOrWhiteSpace(definition.QuickExample);
        if (showExample)
        {
            ExampleText.Text = definition.QuickExample!.Trim();
            ExampleBorder.Visibility = Visibility.Visible;
        }
        else
        {
            ExampleText.Text = string.Empty;
            ExampleBorder.Visibility = Visibility.Collapsed;
        }

        bool showDocs = settings.ShowOfficialDocsLink && TryGetHttpsUri(definition.OfficialDocsUrl, out Uri? docsUri);
        if (showDocs && docsUri is not null)
        {
            _officialDocsUrl = docsUri.AbsoluteUri;
            DocsLinkButton.Content = string.IsNullOrWhiteSpace(definition.OfficialDocsLabel)
                ? "Official docs"
                : definition.OfficialDocsLabel.Trim();
            DocsLinkButton.Visibility = Visibility.Visible;
        }
        else
        {
            _officialDocsUrl = null;
            DocsLinkButton.Visibility = Visibility.Collapsed;
        }

        bool showAskDeeper = settings.ShowAskDeeperButton;
        if (showAskDeeper)
        {
            _followUpPrompt = string.IsNullOrWhiteSpace(definition.FollowUpPrompt)
                ? $"In the context of {definition.Topic}, can you explain {definition.Term} more deeply?"
                : definition.FollowUpPrompt.Trim();
            AskDeeperButton.Visibility = Visibility.Visible;
        }
        else
        {
            _followUpPrompt = null;
            AskDeeperButton.Visibility = Visibility.Collapsed;
        }

        ExtrasActionsPanel.Visibility = (showDocs || showAskDeeper) ? Visibility.Visible : Visibility.Collapsed;
        ExtrasPanel.Visibility = (showExample || showDocs || showAskDeeper) ? Visibility.Visible : Visibility.Collapsed;

        bool alreadyKnown = isKnown(definition.Term);
        GotItButton.Content = alreadyKnown ? "Known" : "Got it";
        GotItButton.IsEnabled = !alreadyKnown;

        ProviderBadgeText.Text = definition.FromCache
            ? $"{definition.ProviderUsed} · saved"
            : definition.ProviderUsed;
        FooterContainer.Visibility = Visibility.Visible;
    }

    public void SetError(string term, string message)
    {
        StopPendingHover();
        ResetAskDeeperButton();

        CurrentTerm = term ?? string.Empty;
        CurrentDefinition = null;
        _officialDocsUrl = null;
        _followUpPrompt = null;

        TermText.Text = string.IsNullOrWhiteSpace(CurrentTerm) ? "Lookup error" : CurrentTerm;
        TopicPill.Visibility = Visibility.Collapsed;

        SummaryTextBlock.Inlines.Clear();
        SummaryTextBlock.SetResourceReference(TextElement.ForegroundProperty, "DangerBrush");
        SummaryTextBlock.Inlines.Add(new Run(
            string.IsNullOrWhiteSpace(message) ? "Could not load definition." : message.Trim()));

        ExtrasPanel.Visibility = Visibility.Collapsed;
        FooterContainer.Visibility = Visibility.Collapsed;
    }

    public void SetLocked(bool locked)
    {
        IsLocked = locked;
        CardBorder.SetResourceReference(
            System.Windows.Controls.Border.BorderBrushProperty,
            locked ? "BorderLockedBrush" : "BorderSubtleBrush");

        LockButton.Content = locked ? "Pinned" : "Pin";
        LockButton.SetResourceReference(
            ForegroundProperty,
            locked ? "AccentMintBrush" : "TextSecondaryBrush");

        if (locked)
        {
            LockProgressTrack.Visibility = Visibility.Collapsed;
            LockProgressScale.ScaleX = 0;
        }
    }

    public void SetLockProgress(double progress01)
    {
        double clamped = Math.Clamp(progress01, 0.0, 1.0);
        if (IsLocked || clamped <= 0.0)
        {
            LockProgressTrack.Visibility = Visibility.Collapsed;
            LockProgressScale.ScaleX = 0;
            return;
        }

        LockProgressTrack.Visibility = Visibility.Visible;
        LockProgressScale.ScaleX = clamped;
    }

    public bool ContainsPhysicalPoint(ScreenPoint point)
    {
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return false;
        }

        if (PresentationSource.FromVisual(this) is null)
        {
            return false;
        }

        Point topLeft = PointToScreen(new Point(0, 0));
        Point bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));

        return point.PhysicalX >= topLeft.X &&
               point.PhysicalX <= bottomRight.X &&
               point.PhysicalY >= topLeft.Y &&
               point.PhysicalY <= bottomRight.Y;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        NativeMethods.MakeNoActivateToolWindow(handle);
    }

    protected override void OnClosed(EventArgs e)
    {
        _nestedHoverTimer.Stop();
        _nestedHoverTimer.Tick -= NestedHoverTimer_Tick;

        _copiedResetTimer.Stop();
        _copiedResetTimer.Tick -= CopiedResetTimer_Tick;

        base.OnClosed(e);
    }

    private void RenderSummaryWithNestedTerms(
        string summary,
        IReadOnlyList<string>? relatedTerms,
        Func<string, bool> isKnown)
    {
        SummaryTextBlock.Inlines.Clear();

        if (string.IsNullOrEmpty(summary))
        {
            return;
        }

        Dictionary<string, string> termLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (relatedTerms is not null)
        {
            foreach (string rawTerm in relatedTerms)
            {
                if (string.IsNullOrWhiteSpace(rawTerm))
                {
                    continue;
                }

                string trimmed = rawTerm.Trim();
                if (isKnown(trimmed))
                {
                    continue;
                }

                termLookup.TryAdd(trimmed, trimmed);
            }
        }

        if (termLookup.Count == 0)
        {
            SummaryTextBlock.Inlines.Add(new Run(summary));
            return;
        }

        string pattern = string.Join(
            "|",
            termLookup.Keys
                .OrderByDescending(static term => term.Length)
                .Select(Regex.Escape));

        // Word-character lookarounds preserve whole-term boundaries even for symbol terms like C++ or .NET.
        Regex matcher = new Regex(
            $@"(?<![\p{{L}}\p{{N}}_])(?:{pattern})(?![\p{{L}}\p{{N}}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        TextDecorationCollection underlineDecorations = CreateNestedTermUnderline();

        int cursor = 0;
        foreach (Match match in matcher.Matches(summary))
        {
            if (match.Index > cursor)
            {
                SummaryTextBlock.Inlines.Add(new Run(summary.Substring(cursor, match.Index - cursor)));
            }

            string matchedText = match.Value;
            string canonicalTerm = termLookup.TryGetValue(matchedText, out string? mapped) ? mapped : matchedText;
            SummaryTextBlock.Inlines.Add(CreateNestedTermRun(matchedText, canonicalTerm, underlineDecorations));

            cursor = match.Index + match.Length;
        }

        if (cursor < summary.Length)
        {
            SummaryTextBlock.Inlines.Add(new Run(summary.Substring(cursor)));
        }
    }

    private Run CreateNestedTermRun(
        string displayText,
        string canonicalTerm,
        TextDecorationCollection underlineDecorations)
    {
        Run run = new Run(displayText)
        {
            Cursor = Cursors.Hand,
            TextDecorations = underlineDecorations,
        };
        run.SetResourceReference(TextElement.ForegroundProperty, "AccentTermBrush");

        run.MouseEnter += (_, _) =>
        {
            run.SetResourceReference(TextElement.BackgroundProperty, "AccentTermHoverBgBrush");
            _pendingHoverTerm = canonicalTerm;
            _nestedHoverTimer.Stop();
            _nestedHoverTimer.Start();
        };

        run.MouseLeave += (_, _) =>
        {
            run.ClearValue(TextElement.BackgroundProperty);
            if (string.Equals(_pendingHoverTerm, canonicalTerm, StringComparison.OrdinalIgnoreCase))
            {
                StopPendingHover();
            }
        };

        run.MouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            StopPendingHover();
            NestedTermClicked?.Invoke(this, canonicalTerm, GetCurrentPhysicalCursorPoint());
        };

        return run;
    }

    private TextDecorationCollection CreateNestedTermUnderline()
    {
        if (TryFindResource("AccentTermBrush") is Brush accentBrush)
        {
            Pen pen = new Pen(accentBrush, 1.0)
            {
                DashStyle = DashStyles.Dot,
            };

            TextDecoration decoration = new TextDecoration
            {
                Location = TextDecorationLocation.Underline,
                Pen = pen,
                PenThicknessUnit = TextDecorationUnit.Pixel,
                PenOffset = 1.5,
                PenOffsetUnit = TextDecorationUnit.Pixel,
            };

            return new TextDecorationCollection { decoration };
        }

        return TextDecorations.Underline;
    }

    private void NestedHoverTimer_Tick(object? sender, EventArgs e)
    {
        _nestedHoverTimer.Stop();
        if (string.IsNullOrWhiteSpace(_pendingHoverTerm))
        {
            return;
        }

        string term = _pendingHoverTerm;
        _pendingHoverTerm = null;
        NestedTermHovered?.Invoke(this, term, GetCurrentPhysicalCursorPoint());
    }

    private void CopiedResetTimer_Tick(object? sender, EventArgs e)
    {
        ResetAskDeeperButton();
    }

    private void StopPendingHover()
    {
        _nestedHoverTimer.Stop();
        _pendingHoverTerm = null;
    }

    private void ResetAskDeeperButton()
    {
        _copiedResetTimer.Stop();
        AskDeeperButton.Content = DefaultAskDeeperText;
    }

    private void CardBorder_MouseEnter(object sender, MouseEventArgs e)
    {
        PointerEnteredCard?.Invoke(this);
    }

    private void CardBorder_MouseLeave(object sender, MouseEventArgs e)
    {
        StopPendingHover();
        PointerLeftCard?.Invoke(this);
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        LockToggleRequested?.Invoke(this);
    }

    private void GotItButton_Click(object sender, RoutedEventArgs e)
    {
        GotItButton.Content = "Known";
        GotItButton.IsEnabled = false;
        MarkKnownRequested?.Invoke(this);
    }

    private void DocsLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetHttpsUri(_officialDocsUrl, out Uri? uri) || uri is null)
        {
            return;
        }

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
        {
            UseShellExecute = true,
        });
    }

    private void AskDeeperButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_followUpPrompt))
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(_followUpPrompt);
            AskDeeperButton.Content = CopiedAskDeeperText;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            AskDeeperButton.Content = ClipboardBusyText;
        }

        _copiedResetTimer.Stop();
        _copiedResetTimer.Start();
    }

    private static bool TryGetHttpsUri(string? rawUrl, out Uri? uri)
    {
        if (!string.IsNullOrWhiteSpace(rawUrl) &&
            Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? parsed) &&
            string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            uri = parsed;
            return true;
        }

        uri = null;
        return false;
    }

    private static ScreenPoint GetCurrentPhysicalCursorPoint()
    {
        NativeMethods.POINT pt = NativeMethods.GetCurrentCursorPos();
        return new ScreenPoint(pt.X, pt.Y);
    }
}
