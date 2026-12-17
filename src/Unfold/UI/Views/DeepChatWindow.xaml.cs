using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI;

namespace Unfold.UI.Views;

public sealed partial class DeepChatWindow : Window
{
    private const int StreamRenderIntervalMs = 50;
    private const double AutoScrollThresholdPx = 36.0;

    private static readonly Func<string, bool> NeverKnown = static _ => false;
    private static readonly Action<string> NoOpTerm = static _ => { };
    private static readonly Action NoOp = static () => { };

    private readonly DeepChatContext _context;
    private readonly SettingsStore _settingsStore;
    private readonly ChatHistoryStore? _chatHistoryStore;
    private readonly DeepChatSession _session;
    private readonly List<DeepChatTurn> _turns = new();
    private readonly List<AssistantBubbleEntry> _assistantBubbles = new();
    private readonly object _streamGate = new();
    private readonly StringBuilder _streamBuffer = new();
    private readonly DispatcherTimer _streamRenderTimer;

    private CancellationTokenSource? _activeTurnCts;
    private AssistantBubbleEntry? _streamingBubble;
    private bool _streamDirty;
    private bool _isStreaming;
    private bool _isClosed;

    public string ChatKey => ChatHistoryStore.BuildKey(_context.Term, _context.Topic);

    public DeepChatWindow(DeepChatContext context, DeepChatService chatService, SettingsStore settingsStore,
        ChatHistoryStore? chatHistoryStore = null, IReadOnlyList<DeepChatTurn>? savedTurns = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(chatService);
        ArgumentNullException.ThrowIfNull(settingsStore);

        _context = context;
        _settingsStore = settingsStore;
        _chatHistoryStore = chatHistoryStore;
        _session = chatService.CreateSession(_context, savedTurns);

        InitializeComponent();
        _streamRenderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(StreamRenderIntervalMs) };
        _streamRenderTimer.Tick += StreamRenderTimer_Tick;

        PopulateHeader();
        RestoreSavedTurns(savedTurns);
        _settingsStore.SettingsChanged += OnSettingsChanged;
        Loaded += OnWindowLoaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowChromeHelper.ApplyThemeTitleBar(this, _settingsStore.Current.Appearance);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        Loaded -= OnWindowLoaded;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _streamRenderTimer.Stop();
        CancelActiveTurn();
        _session.Dispose();
        base.OnClosed(e);
    }

    private void PopulateHeader()
    {
        string term = string.IsNullOrWhiteSpace(_context.Term) ? string.Empty : _context.Term.Trim();
        TermTitleText.Text = term.Length == 0 ? "Ask Deeper" : term;
        CardTypography.BindTitle(TermTitleText, _settingsStore.Current.Appearance);
        EmptyStateHint.Text = term.Length == 0
            ? "Ask anything about this card. Its context is already loaded."
            : $"Ask anything about \"{term}\". The card above is already included as context.";

        if (!string.IsNullOrWhiteSpace(_context.Topic))
        {
            TopicPillText.Text = _context.Topic.Trim();
            TopicPill.Visibility = Visibility.Visible;
        }

        string contextLine = FormatSourceLine(_context.SourceAppTitle);
        if (contextLine.Length > 0)
        {
            ContextSummaryText.Text = contextLine;
            var tipText = new TextBlock
            {
                Text = contextLine,
                MaxWidth = 360,
                TextWrapping = TextWrapping.Wrap,
            };
            tipText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var tip = new ToolTip { Content = tipText, Padding = new Thickness(10, 8, 10, 8) };
            tip.SetResourceReference(Control.BackgroundProperty, "SurfaceElevatedBrush");
            tip.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");
            ContextSummaryText.ToolTip = tip;
            ContextSummaryText.Visibility = Visibility.Visible;
        }
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        if (_turns.Count > 0) MessagesScrollViewer.ScrollToEnd();
        InputTextBox.Focus();
        Keyboard.Focus(InputTextBox);
    }

    private void RestoreSavedTurns(IReadOnlyList<DeepChatTurn>? savedTurns)
    {
        if (savedTurns is not { Count: > 0 }) return;
        foreach (DeepChatTurn turn in savedTurns)
        {
            if (turn is null || string.IsNullOrWhiteSpace(turn.Text)) continue;
            string text = turn.Text.Trim();
            _turns.Add(new DeepChatTurn(turn.IsUser, text));
            if (turn.IsUser) AddUserBubble(text);
            else RenderAssistantText(CreateAssistantBubble(), text);
        }

        if (_turns.Count > 0) EmptyStateHint.Visibility = Visibility.Collapsed;
    }

    private void OnSettingsChanged(AppSettings updated)
    {
        if (_isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(new Action(ApplySettingsUpdate));
            return;
        }

        ApplySettingsUpdate();
    }

    private void ApplySettingsUpdate()
    {
        if (_isClosed) return;
        WindowChromeHelper.ApplyThemeTitleBar(this, _settingsStore.Current.Appearance);
        CardTypography.BindTitle(TermTitleText, _settingsStore.Current.Appearance);
        foreach (AssistantBubbleEntry entry in _assistantBubbles)
            if (!entry.IsThinking && !entry.IsError && entry.RawText.Length > 0) RenderAssistantText(entry, entry.RawText);
    }

    private void InputTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isStreaming) SendButton.IsEnabled = !string.IsNullOrWhiteSpace(InputTextBox.Text);
    }

    private void InputTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isStreaming) { e.Handled = true; CancelActiveTurn(); return; }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            int start = InputTextBox.SelectionStart;
            string nl = Environment.NewLine;
            InputTextBox.Text = InputTextBox.Text.Remove(start, InputTextBox.SelectionLength).Insert(start, nl);
            InputTextBox.CaretIndex = start + nl.Length;
            return;
        }
        if (!_isStreaming) TrySendInput();
    }

    private void SendButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isStreaming) CancelActiveTurn();
        else TrySendInput();
    }

    private void TrySendInput()
    {
        string text = InputTextBox.Text.Trim();
        if (text.Length == 0 || _isStreaming || _isClosed) return;

        InputTextBox.Clear();
        EmptyStateHint.Visibility = Visibility.Collapsed;
        _turns.Add(new DeepChatTurn(true, text));
        AddUserBubble(text);
        _ = RunTurnAsync(text);
    }

    private async Task RunTurnAsync(string question)
    {
        if (_isClosed || _isStreaming) return;

        AssistantBubbleEntry bubble = AddAssistantBubble();
        ScrollToBottom(force: true);

        CancellationTokenSource cts = new();
        _activeTurnCts = cts;
        _streamingBubble = bubble;

        lock (_streamGate)
        {
            _streamBuffer.Clear();
            _streamDirty = false;
        }

        SetStreamingState(true);
        _streamRenderTimer.Start();

        try
        {
            DeepChatReplyResult result = await _session.SendTurnAsync(question, OnStreamDelta, cts.Token);
            _chatHistoryStore?.Save(_context, _session.History);
            if (_isClosed) return;

            string finalText = !string.IsNullOrWhiteSpace(result.ReplyText)
                ? result.ReplyText.Trim()
                : DrainStreamBuffer().Trim();

            FinishThinking(bubble);
            if (finalText.Length > 0)
            {
                RenderAssistantText(bubble, finalText);
                _turns.Add(new DeepChatTurn(false, finalText));
            }
            else
            {
                ShowBubbleError(bubble, "No response received.", question);
            }

            string badge = FormatProviderBadge(result);
            if (badge.Length > 0)
            {
                bubble.BadgeText.Text = badge;
                bubble.BadgeText.Visibility = Visibility.Visible;
            }

            ScrollToBottom(force: false);
        }
        catch (OperationCanceledException)
        {
            if (_isClosed) return;
            HandleTurnCancelled(bubble);
        }
        catch (Exception ex)
        {
            if (_isClosed) return;
            FinishThinking(bubble);
            string message = string.IsNullOrWhiteSpace(ex.Message)
                ? "Something went wrong while generating a reply."
                : ex.Message.Trim();
            ShowBubbleError(bubble, message, question);
            ScrollToBottom(force: true);
        }
        finally
        {
            _streamRenderTimer.Stop();
            _streamingBubble = null;
            if (ReferenceEquals(_activeTurnCts, cts)) _activeTurnCts = null;
            cts.Dispose();
            if (!_isClosed) SetStreamingState(false);
        }
    }

    private void HandleTurnCancelled(AssistantBubbleEntry bubble)
    {
        string partial = DrainStreamBuffer().Trim();
        FinishThinking(bubble);

        if (partial.Length > 0)
        {
            RenderAssistantText(bubble, partial);
            bubble.BadgeText.Text = "Stopped";
            bubble.BadgeText.Visibility = Visibility.Visible;
            return;
        }

        bubble.BodyText.Inlines.Clear();
        bubble.BodyText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        bubble.BodyText.Text = "Stopped.";
    }

    private void OnStreamDelta(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        lock (_streamGate) { _streamBuffer.Append(delta); _streamDirty = true; }
    }

    private void StreamRenderTimer_Tick(object? sender, EventArgs e)
    {
        if (_isClosed || _streamingBubble is null) return;
        string? snapshot = null;
        lock (_streamGate) { if (_streamDirty) { snapshot = _streamBuffer.ToString(); _streamDirty = false; } }
        if (snapshot is null) return;
        bool stickToBottom = IsNearBottom();
        FinishThinking(_streamingBubble);
        RenderAssistantText(_streamingBubble, snapshot);
        if (stickToBottom) ScrollToBottom(force: true);
    }

    private string DrainStreamBuffer()
    {
        lock (_streamGate) { _streamDirty = false; return _streamBuffer.ToString(); }
    }

    private void SetStreamingState(bool streaming)
    {
        _isStreaming = streaming;
        SendButton.Content = streaming ? "Stop" : "Send";
        SendButton.Style = (Style)FindResource(streaming ? "SubtleButtonStyle" : "PrimaryButtonStyle");
        SendButton.IsEnabled = streaming || !string.IsNullOrWhiteSpace(InputTextBox.Text);
    }

    private void CancelActiveTurn()
    {
        CancellationTokenSource? cts = _activeTurnCts;
        if (cts is null) return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void AddUserBubble(string text)
    {
        TextBlock body = new() { Text = text, Style = (Style)FindResource("BubbleBodyTextStyle") };
        Border card = new() { Style = (Style)FindResource("UserBubbleBorderStyle"), Child = body };
        MessagesPanel.Children.Add(card);
    }

    private AssistantBubbleEntry CreateAssistantBubble()
    {
        TextBlock body = new() { Style = (Style)FindResource("BubbleBodyTextStyle") };
        StackPanel cardContent = new();
        cardContent.Children.Add(body);
        Border card = new() { Style = (Style)FindResource("AssistantBubbleBorderStyle"), Child = cardContent };
        TextBlock badge = new() { Style = (Style)FindResource("AssistantBadgeTextStyle") };
        StackPanel container = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 18, 10) };
        container.Children.Add(card);
        container.Children.Add(badge);
        MessagesPanel.Children.Add(container);
        AssistantBubbleEntry entry = new(container, card, cardContent, body, badge);
        _assistantBubbles.Add(entry);
        return entry;
    }

    private AssistantBubbleEntry AddAssistantBubble()
    {
        AssistantBubbleEntry entry = CreateAssistantBubble();
        entry.IsThinking = true;
        entry.BodyText.Text = "Thinking...";
        entry.BodyText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        PopupCardLayoutHelper.StartPulse(entry.BodyText);
        return entry;
    }

    private static void FinishThinking(AssistantBubbleEntry entry)
    {
        if (!entry.IsThinking) return;
        entry.IsThinking = false;
        entry.BodyText.BeginAnimation(OpacityProperty, null);
        entry.BodyText.Opacity = 1.0;
        entry.BodyText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
    }

    private void RenderAssistantText(AssistantBubbleEntry entry, string text)
    {
        entry.RawText = text;
        entry.IsError = false;
        AppSettings settings = _settingsStore.Current;
        entry.BodyText.FontWeight = ThemeApplicator.ParseFontWeight(settings.Appearance.PopupFontWeight);
        SummaryInlineRenderer.Render(
            entry.BodyText, text, Array.Empty<string>(), NeverKnown, settings.BionicReadingEnabled, NoOpTerm, NoOp, NoOpTerm);
    }

    private void ShowBubbleError(AssistantBubbleEntry entry, string message, string retryQuestion)
    {
        entry.IsError = true;
        entry.RawText = string.Empty;
        entry.Card.SetResourceReference(Border.BorderBrushProperty, "DangerBrush");
        entry.BodyText.Inlines.Clear();
        entry.BodyText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        entry.BodyText.Text = message;

        Button retryButton = new()
        {
            Content = "Retry", Style = (Style)FindResource("CompactButtonStyle"),
            Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
        };
        retryButton.Click += (_, _) =>
        {
            if (_isStreaming || _isClosed) return;
            MessagesPanel.Children.Remove(entry.Container);
            _assistantBubbles.Remove(entry);
            _ = RunTurnAsync(retryQuestion);
        };
        entry.CardContent.Children.Add(retryButton);
    }

    private bool IsNearBottom() =>
        MessagesScrollViewer.ScrollableHeight - MessagesScrollViewer.VerticalOffset <= AutoScrollThresholdPx;

    private void ScrollToBottom(bool force)
    {
        if (force || IsNearBottom()) MessagesScrollViewer.ScrollToEnd();
    }

    private static string FormatProviderBadge(DeepChatReplyResult result)
    {
        List<string> parts = new(3);
        if (!string.IsNullOrWhiteSpace(result.ProviderName)) parts.Add(result.ProviderName.Trim());
        if (!string.IsNullOrWhiteSpace(result.ModelUsed)) parts.Add(result.ModelUsed.Trim());
        if (result.ProviderMs > 0)
        {
            parts.Add(result.ProviderMs >= 1000 ? $"{result.ProviderMs / 1000.0:0.0}s" : $"{result.ProviderMs}ms");
        }

        return string.Join(" · ", parts);
    }

    private static readonly string[] BrowserSuffixes =
    [
        "Google Chrome", "Microsoft Edge", "Mozilla Firefox", "Firefox", "Brave",
        "Opera GX", "Opera", "Vivaldi", "Arc", "Zen Browser", "Floorp",
        "Waterfox", "Chromium", "Safari", "Tor Browser", "LibreWolf"
    ];

    private static readonly string[] TitleSeparators = [" - ", " \u2014 ", " \u2013 ", " | "];

    private static string FormatSourceLine(string? sourceAppTitle)
    {
        string title = NormalizeSingleLine(sourceAppTitle);
        if (title.Length == 0 || string.Equals(title, "Words", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        foreach (string browser in BrowserSuffixes)
        {
            if (string.Equals(title, browser, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            foreach (string sep in TitleSeparators)
            {
                string suffix = sep + browser;
                if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    title = title[..^suffix.Length].TrimEnd();
                    break;
                }
            }
        }

        if (title.Length == 0 || string.Equals(title, "Words", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        return $"From {title}";
    }

    private static string NormalizeSingleLine(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Trim();

    private sealed class AssistantBubbleEntry(StackPanel container, Border card, StackPanel cardContent, TextBlock bodyText, TextBlock badgeText)
    {
        internal StackPanel Container { get; } = container;
        internal Border Card { get; } = card;
        internal StackPanel CardContent { get; } = cardContent;
        internal TextBlock BodyText { get; } = bodyText;
        internal TextBlock BadgeText { get; } = badgeText;
        internal bool IsThinking { get; set; }
        internal bool IsError { get; set; }
        internal string RawText { get; set; } = string.Empty;
    }
}
