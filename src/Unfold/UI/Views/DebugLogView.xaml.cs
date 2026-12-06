using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI.Views;

public partial class DebugLogView : UserControl, IDisposable
{
    private enum InspectorTab
    {
        UserPrompt,
        SystemPrompt,
        RawResponse,
    }

    private static readonly (Brush Bg, Brush Border, Brush Fg) DarkErrorBadge =
        (CreateTintBrush(0xEF, 0x6B, 0x73, 0x26), CreateSolidBrush(0xEF, 0x6B, 0x73), CreateSolidBrush(0xEF, 0x6B, 0x73));
    private static readonly (Brush Bg, Brush Border, Brush Fg) DarkCacheBadge =
        (CreateTintBrush(0x6E, 0xE7, 0xB7, 0x22), CreateSolidBrush(0x6E, 0xE7, 0xB7), CreateSolidBrush(0x6E, 0xE7, 0xB7));
    private static readonly (Brush Bg, Brush Border, Brush Fg) DarkTranslateBadge =
        (CreateTintBrush(0xF5, 0x9E, 0x0B, 0x24), CreateSolidBrush(0xF5, 0x9E, 0x0B), CreateSolidBrush(0xFB, 0xBF, 0x24));
    private static readonly (Brush Bg, Brush Border, Brush Fg) DarkAiBadge =
        (CreateTintBrush(0x7C, 0xC4, 0xFA, 0x24), CreateSolidBrush(0x7C, 0xC4, 0xFA), CreateSolidBrush(0x7C, 0xC4, 0xFA));

    private static readonly (Brush Bg, Brush Border, Brush Fg) LightErrorBadge =
        (CreateTintBrush(0xDC, 0x26, 0x26, 0x1A), CreateSolidBrush(0xDC, 0x26, 0x26), CreateSolidBrush(0xB9, 0x1C, 0x1C));
    private static readonly (Brush Bg, Brush Border, Brush Fg) LightCacheBadge =
        (CreateTintBrush(0x05, 0x96, 0x69, 0x1A), CreateSolidBrush(0x05, 0x96, 0x69), CreateSolidBrush(0x04, 0x78, 0x57));
    private static readonly (Brush Bg, Brush Border, Brush Fg) LightTranslateBadge =
        (CreateTintBrush(0xD9, 0x77, 0x06, 0x1A), CreateSolidBrush(0xD9, 0x77, 0x06), CreateSolidBrush(0xB4, 0x53, 0x09));
    private static readonly (Brush Bg, Brush Border, Brush Fg) LightAiBadge =
        (CreateTintBrush(0x25, 0x63, 0xEB, 0x1A), CreateSolidBrush(0x25, 0x63, 0xEB), CreateSolidBrush(0x1D, 0x4E, 0xD8));

    private static readonly Brush DarkErrorBannerBg = CreateTintBrush(0xEF, 0x6B, 0x73, 0x24);
    private static readonly Brush LightErrorBannerBg = CreateTintBrush(0xDC, 0x26, 0x26, 0x18);

    private readonly SettingsStore _settingsStore;
    private readonly DebugLogStore _debugLogStore;

    private AppearanceSettings? _lastAppearance;
    private InspectorTab _activeTab = InspectorTab.UserPrompt;
    private bool _isLoading;
    private bool _isUpdatingSettings;
    private bool _isDisposed;

    public DebugLogView(SettingsStore settingsStore, DebugLogStore debugLogStore)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _debugLogStore = debugLogStore ?? throw new ArgumentNullException(nameof(debugLogStore));

        InitializeComponent();

        _debugLogStore.Changed += OnDebugLogChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;

        ApplySettings(_settingsStore.Current);
        RefreshLogList();
        UpdateInspectorTabStyles();
    }

    public void OnActivated()
    {
        if (_isDisposed) return;
        ApplySettings(_settingsStore.Current);
        RefreshLogList();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _debugLogStore.Changed -= OnDebugLogChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
    }

    private void OnDebugLogChanged() => DispatchIfAlive(RefreshLogList);

    private void OnSettingsChanged(AppSettings _)
    {
        DispatchIfAlive(() =>
        {
            AppSettings current = _settingsStore.Current;
            bool appearanceChanged = !Equals(current.Appearance, _lastAppearance);

            if (!_isUpdatingSettings) ApplySettings(current);
            else if (appearanceChanged)
            {
                _lastAppearance = current.Appearance;
                ApplyErrorBannerTheme();
            }

            if (appearanceChanged) RefreshLogList();
            else
            {
                RefreshSessionSummary(_debugLogStore.GetSessionTotals());
                RefreshEmptyState();
            }
        });
    }

    private void DispatchIfAlive(Action action)
    {
        if (_isDisposed) return;

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(new Action(() => { if (!_isDisposed) action(); }));
            return;
        }

        action();
    }

    private void ApplySettings(AppSettings settings)
    {
        _isLoading = true;
        try
        {
            _lastAppearance = settings.Appearance;
            DebugModeCheckBox.IsChecked = settings.DebugModeEnabled;
            ApplyErrorBannerTheme();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void RefreshLogList()
    {
        Guid? selectedId = (RequestsListBox.SelectedItem as LogEntryRow)?.Record.Id;
        IReadOnlyList<DebugRequestRecord> entries = _debugLogStore.GetAll();
        SessionUsageTotals totals = _debugLogStore.GetSessionTotals();

        RefreshSessionSummary(totals);

        bool hasSessionActivity = totals.AiRequests > 0 || totals.CacheHits > 0 || totals.Errors > 0 || totals.Translations > 0;
        RequestCountText.Text = entries.Count == 1 ? "1 request" : $"{entries.Count} requests";
        ClearLogsButton.IsEnabled = entries.Count > 0 || hasSessionActivity;

        bool isLight = IsLightSurface();
        var rows = new List<LogEntryRow>(entries.Count);
        int selectedIndex = -1;

        for (int i = 0; i < entries.Count; i++)
        {
            DebugRequestRecord entry = entries[i];
            rows.Add(CreateRow(entry, isLight));
            if (selectedId.HasValue && entry.Id == selectedId.Value) selectedIndex = i;
        }

        RequestsListBox.ItemsSource = rows;

        if (rows.Count > 0)
        {
            RequestsListBox.SelectedIndex = selectedIndex >= 0 ? selectedIndex : 0;
            ContentSplitGrid.Visibility = Visibility.Visible;
            EmptyStateCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            ContentSplitGrid.Visibility = Visibility.Collapsed;
            EmptyStateCard.Visibility = Visibility.Visible;
            RefreshEmptyState();
        }

        UpdateInspector();
    }

    private void RefreshSessionSummary(SessionUsageTotals totals)
    {
        SessionLookupsValue.Text = DebugUsageFormatter.FormatLookupsMain(totals);
        SessionLookupsSub.Text = DebugUsageFormatter.FormatLookupsSub(totals);
        SessionInputValue.Text = DebugUsageFormatter.FormatInputMain(totals);
        SessionInputSub.Text = DebugUsageFormatter.FormatInputSub(totals);
        SessionOutputValue.Text = DebugUsageFormatter.FormatOutputMain(totals);
        SessionOutputSub.Text = DebugUsageFormatter.FormatOutputSub(totals);
        SessionCostValue.Text = DebugUsageFormatter.FormatCostMain(totals);
        SessionCostSub.Text = DebugUsageFormatter.FormatCostSub(totals);
    }

    private void RefreshEmptyState()
    {
        if (EmptyStateCard.Visibility != Visibility.Visible) return;

        if (!_settingsStore.Current.DebugModeEnabled)
        {
            EmptyTitleText.Text = "Debug Mode is off";
            EmptySubtitleText.Text =
                "Turn on Debug Mode above to capture prompts, model parameters, per-stage timings, token estimates, and raw responses for every lookup.";
        }
        else
        {
            EmptyTitleText.Text = "No requests recorded yet";
            EmptySubtitleText.Text =
                "Trigger a hover lookup, selection shortcut, or translation to inspect its full prompt and response here.";
        }
    }

    private static LogEntryRow CreateRow(DebugRequestRecord entry, bool isLight)
    {
        string badge = GetKindBadge(entry);
        (Brush bg, Brush border, Brush fg) = GetBadgeColors(badge, isLight);

        string localTime = entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string term = string.IsNullOrWhiteSpace(entry.Term) ? "(empty)" : entry.Term.Trim();
        string modelSummary = FormatModelSummary(entry);
        string timingSummary =
            $"Cap {entry.CaptureMs}ms \u00B7 Wait {entry.QueueWaitMs}ms \u00B7 AI {entry.ProviderMs}ms \u00B7 Total {entry.TotalMs}ms";
        string tokenSummary = DebugUsageFormatter.FormatRowTokenSummary(entry);

        return new LogEntryRow(entry, localTime, badge, bg, border, fg, term, modelSummary, timingSummary, tokenSummary);
    }

    private static string GetKindBadge(DebugRequestRecord entry)
    {
        if (!entry.Succeeded) return "Error";
        if (entry.FromCache) return "Cache";
        if (!string.IsNullOrWhiteSpace(entry.Kind) &&
            entry.Kind.Contains("Translat", StringComparison.OrdinalIgnoreCase)) return "Translate";
        return "AI";
    }

    private static (Brush Background, Brush Border, Brush Foreground) GetBadgeColors(string badge, bool isLight) =>
        badge switch
        {
            "Error" => isLight ? LightErrorBadge : DarkErrorBadge,
            "Cache" => isLight ? LightCacheBadge : DarkCacheBadge,
            "Translate" => isLight ? LightTranslateBadge : DarkTranslateBadge,
            _ => isLight ? LightAiBadge : DarkAiBadge,
        };

    private bool IsLightSurface()
    {
        string? hex = _settingsStore.Current.Appearance.SurfaceColorHex;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        try
        {
            if (ColorConverter.ConvertFromString(hex.Trim()) is Color c)
                return ((0.2126 * c.R) + (0.7152 * c.G) + (0.0722 * c.B)) / 255.0 >= 0.55;
        }
        catch (FormatException) { }
        return false;
    }

    private void ApplyErrorBannerTheme()
    {
        bool isLight = IsLightSurface();
        (_, Brush border, Brush fg) = isLight ? LightErrorBadge : DarkErrorBadge;
        ErrorBanner.Background = isLight ? LightErrorBannerBg : DarkErrorBannerBg;
        ErrorBanner.BorderBrush = border;
        ErrorBannerText.Foreground = fg;
    }

    private static SolidColorBrush CreateSolidBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateTintBrush(byte r, byte g, byte b, byte alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static string FormatModelSummary(DebugRequestRecord entry)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(entry.Provider)) parts.Add(entry.Provider.Trim());
        if (!string.IsNullOrWhiteSpace(entry.Model)) parts.Add(entry.Model.Trim());
        if (!string.IsNullOrWhiteSpace(entry.Effort)) parts.Add($"effort {entry.Effort.Trim()}");
        if (!string.IsNullOrWhiteSpace(entry.SpeedTier)) parts.Add(entry.SpeedTier.Trim());
        return parts.Count > 0 ? string.Join(" \u00B7 ", parts) : "Local";
    }

    private void UpdateInspector()
    {
        LogEntryRow? row = RequestsListBox.SelectedItem as LogEntryRow;
        CopySelectedButton.IsEnabled = row is not null;

        if (row is null)
        {
            InspectorMetaText.Text = string.Empty;
            ErrorBanner.Visibility = Visibility.Collapsed;
            ErrorBannerText.Text = string.Empty;
            InspectorTextBox.Text = string.Empty;
            return;
        }

        DebugRequestRecord record = row.Record;
        string capture = string.IsNullOrWhiteSpace(record.CaptureSource) ? "Unknown" : record.CaptureSource.Trim();
        string app = string.IsNullOrWhiteSpace(record.SourceApp) ? "Unknown app" : record.SourceApp.Trim();
        InspectorMetaText.Text = $"{app} \u00B7 {capture} \u00B7 {DebugUsageFormatter.FormatInspectorTokenSummary(record)}";

        if (!record.Succeeded && !string.IsNullOrWhiteSpace(record.ErrorMessage))
        {
            ErrorBannerText.Text = record.ErrorMessage.Trim();
            ErrorBanner.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorBannerText.Text = string.Empty;
            ErrorBanner.Visibility = Visibility.Collapsed;
        }

        InspectorTextBox.Text = _activeTab switch
        {
            InspectorTab.SystemPrompt => record.SystemPrompt ?? string.Empty,
            InspectorTab.RawResponse => record.RawResponse ?? string.Empty,
            _ => record.UserPrompt ?? string.Empty,
        };
    }

    private void UpdateInspectorTabStyles()
    {
        ApplyTabButtonState(UserPromptTabButton, _activeTab == InspectorTab.UserPrompt);
        ApplyTabButtonState(SystemPromptTabButton, _activeTab == InspectorTab.SystemPrompt);
        ApplyTabButtonState(RawResponseTabButton, _activeTab == InspectorTab.RawResponse);
    }

    private static void ApplyTabButtonState(Button button, bool isActive)
    {
        if (isActive)
        {
            button.SetResourceReference(BackgroundProperty, "SurfaceBrush");
            button.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
            button.FontWeight = FontWeights.Normal;
        }
    }

    private void DebugModeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isDisposed) return;

        bool enabled = DebugModeCheckBox.IsChecked == true;
        _isUpdatingSettings = true;
        try { _settingsStore.Update(current => (current with { DebugModeEnabled = enabled }).Sanitize()); }
        finally { _isUpdatingSettings = false; }

        RefreshSessionSummary(_debugLogStore.GetSessionTotals());
        RefreshEmptyState();
    }

    private void RequestsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateInspector();

    private void InspectorTabButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab }) return;

        _activeTab = tab switch
        {
            "System" => InspectorTab.SystemPrompt,
            "Raw" => InspectorTab.RawResponse,
            _ => InspectorTab.UserPrompt,
        };

        UpdateInspectorTabStyles();
        UpdateInspector();
    }

    private void CopySelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (RequestsListBox.SelectedItem is not LogEntryRow row) return;

        DebugRequestRecord record = row.Record;
        var sb = new StringBuilder();
        sb.AppendLine($"Time: {record.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"Kind: {row.KindBadge} ({record.Kind})");
        sb.AppendLine($"Term: {record.Term}");
        sb.AppendLine($"App: {record.SourceApp} | Capture: {record.CaptureSource}");
        sb.AppendLine($"Model: {row.ModelSummary}");
        sb.AppendLine($"Timings: {row.TimingSummary}");
        sb.AppendLine($"Tokens: {DebugUsageFormatter.FormatInspectorTokenSummary(record)}");
        if (!record.Succeeded && !string.IsNullOrWhiteSpace(record.ErrorMessage))
            sb.AppendLine($"Error: {record.ErrorMessage}");

        sb.AppendLine();
        sb.AppendLine("=== SYSTEM PROMPT ===");
        sb.AppendLine(record.SystemPrompt);
        sb.AppendLine();
        sb.AppendLine("=== USER PROMPT ===");
        sb.AppendLine(record.UserPrompt);
        sb.AppendLine();
        sb.AppendLine("=== RAW RESPONSE ===");
        sb.AppendLine(record.RawResponse);

        try { Clipboard.SetText(sb.ToString()); }
        catch (ExternalException) { }
    }

    private void ClearLogsButton_Click(object sender, RoutedEventArgs e) => _debugLogStore.Clear();

    private sealed record LogEntryRow(
        DebugRequestRecord Record,
        string LocalTime,
        string KindBadge,
        Brush BadgeBackground,
        Brush BadgeBorder,
        Brush BadgeForeground,
        string Term,
        string ModelSummary,
        string TimingSummary,
        string TokenSummary
    );
}
