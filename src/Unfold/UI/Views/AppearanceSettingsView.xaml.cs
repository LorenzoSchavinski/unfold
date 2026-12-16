using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.UI.Views;

public partial class AppearanceSettingsView : UserControl, IDisposable
{
    private const double MinFontSize = 11.0, MaxFontSize = 22.0;
    private const int MinPopupWidth = 280, MaxPopupWidth = 560, PopupWidthStep = 8;

    private static readonly (string Text, bool IsTerm)[] PreviewSegments =
    [
        ("An embedding is a learned ", false), ("vector", true),
        (" representation that maps ", false), ("semantic", true),
        (" meaning into nearby ", false), ("coordinates", true), (".", false),
    ];

    private static readonly (DependencyProperty Prop, string Key)[] ActivePresetRes =
    [
        (BackgroundProperty, "AccentTermHoverBgBrush"),
        (BorderBrushProperty, "AccentTermBrush"),
        (ForegroundProperty, "AccentTermBrush"),
    ];

    private readonly SettingsStore _settingsStore;
    private readonly DragCompletedEventHandler _fontSizeDragHandler;
    private readonly DragCompletedEventHandler _popupWidthDragHandler;
    private readonly ColorField[] _colorFields;
    private readonly IReadOnlyList<string> _installedFonts;
    private bool _isLoading, _isUpdatingSettings, _isDisposed;

    public AppearanceSettingsView(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _fontSizeDragHandler = (_, _) => CommitFontSize();
        _popupWidthDragHandler = (_, _) => CommitPopupWidth();
        _installedFonts = ThemeApplicator.GetInstalledFontNames();

        _isLoading = true;
        try
        {
            InitializeComponent();
            FontFamilyComboBox.ItemsSource = _installedFonts;
            FontWeightComboBox.ItemsSource = ProviderModelCatalog.FontWeights;
            _colorFields =
            [
                new(SurfaceHexBox, SurfaceSwatch, static a => a.SurfaceColorHex, static (a, h) => a with { SurfaceColorHex = h }),
                new(AccentHexBox, AccentSwatch, static a => a.AccentColorHex, static (a, h) => a with { AccentColorHex = h }),
                new(LockAccentHexBox, LockAccentSwatch, static a => a.LockAccentColorHex, static (a, h) => a with { LockAccentColorHex = h }),
                new(TextHexBox, TextSwatch, static a => a.TextColorHex, static (a, h) => a with { TextColorHex = h }),
                new(BorderHexBox, BorderSwatch, static a => a.BorderColorHex, static (a, h) => a with { BorderColorHex = h }),
            ];
            CjkSizeSlider.AddHandler(Thumb.DragCompletedEvent, _fontSizeDragHandler);
            FontSizeSlider.AddHandler(Thumb.DragCompletedEvent, _fontSizeDragHandler);
            PopupWidthSlider.AddHandler(Thumb.DragCompletedEvent, _popupWidthDragHandler);
            _settingsStore.SettingsChanged += OnSettingsChanged;
            ApplySettingsToUi(_settingsStore.Current);
        }
        finally { _isLoading = false; }
    }

    public void OnActivated() { if (!_isDisposed) ApplySettingsToUi(_settingsStore.Current); }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        CjkSizeSlider.RemoveHandler(Thumb.DragCompletedEvent, _fontSizeDragHandler);
        FontSizeSlider.RemoveHandler(Thumb.DragCompletedEvent, _fontSizeDragHandler);
        PopupWidthSlider.RemoveHandler(Thumb.DragCompletedEvent, _popupWidthDragHandler);
    }

    private void OnSettingsChanged(AppSettings _)
    {
        if (_isDisposed) return;
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => { if (!_isDisposed) ApplySettingsToUi(_settingsStore.Current); });
            return;
        }
        if (!_isUpdatingSettings) ApplySettingsToUi(_settingsStore.Current);
    }

    private void ApplySettingsToUi(AppSettings settings)
    {
        _isLoading = true;
        try
        {
            AppearanceSettings a = settings.Appearance.Sanitize();
            UpdatePresetButtons(a.ThemePreset);
            SelectFontFamily(a.FontFamily);

            double size = ClampFontSize(a.PopupFontSize);
            FontSizeSlider.Value = size;
            FontSizeValueText.Text = FormatFontSize(size);
            CjkSizeSlider.Value = a.CjkTitleSize;
            CjkSizeValueText.Text = FormatFontSize(a.CjkTitleSize);
            SelectFontWeight(a.PopupFontWeight);

            int width = ClampPopupWidth(a.PopupWidth);
            PopupWidthSlider.Value = width;
            PopupWidthValueText.Text = $"{width} px";
            BionicReadingCheckBox.IsChecked = settings.BionicReadingEnabled;

            foreach (ColorField f in _colorFields)
            {
                string hex = f.Get(a);
                if (!string.Equals(f.Box.Text, hex, StringComparison.Ordinal)) f.Box.Text = hex;
                UpdateColorVisual(f.Box, f.Swatch, hex);
            }
            UpdateLivePreview(a, settings.BionicReadingEnabled);
        }
        finally { _isLoading = false; }
    }

    private void SelectFontFamily(string fontFamily)
    {
        string? match = _installedFonts.FirstOrDefault(f => string.Equals(f, fontFamily, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            if (!ReferenceEquals(FontFamilyComboBox.ItemsSource, _installedFonts)) FontFamilyComboBox.ItemsSource = _installedFonts;
            FontFamilyComboBox.SelectedItem = match;
            return;
        }

        List<string> withSaved = [.. _installedFonts, fontFamily];
        withSaved.Sort(StringComparer.CurrentCultureIgnoreCase);
        FontFamilyComboBox.ItemsSource = withSaved;
        FontFamilyComboBox.SelectedItem = fontFamily;
    }

    private void SelectFontWeight(string weight)
    {
        int i = 0;
        while (i < ProviderModelCatalog.FontWeights.Count &&
               !string.Equals(ProviderModelCatalog.FontWeights[i], weight, StringComparison.OrdinalIgnoreCase)) i++;
        FontWeightComboBox.SelectedIndex = i < ProviderModelCatalog.FontWeights.Count ? i : 1;
    }

    private void UpdatePresetButtons(string activePreset)
    {
        ActivePresetText.Text = string.Equals(activePreset, "Custom", StringComparison.OrdinalIgnoreCase)
            ? "Active: Custom palette" : $"Active: {activePreset}";

        foreach (UIElement child in PresetButtonsPanel.Children)
        {
            if (child is not Button { Tag: string name } btn) continue;
            bool on = string.Equals(name, activePreset, StringComparison.OrdinalIgnoreCase);
            foreach ((DependencyProperty prop, string key) in ActivePresetRes)
                if (on) btn.SetResourceReference(prop, key); else btn.ClearValue(prop);
            if (on) btn.FontWeight = FontWeights.SemiBold; else btn.ClearValue(FontWeightProperty);
        }
    }

    private void UpdateSettings(Func<AppSettings, AppSettings> updater)
    {
        if (_isLoading || _isDisposed) return;
        _isUpdatingSettings = true;
        try { _settingsStore.Update(s => updater(s).Sanitize()); }
        finally { _isUpdatingSettings = false; }
    }

    private void UpdateAppearance(Func<AppearanceSettings, AppearanceSettings> updater) =>
        UpdateSettings(s => s with { Appearance = updater(s.Appearance) });

    private AppearanceSettings BuildDraftAppearance()
    {
        AppearanceSettings cur = _settingsStore.Current.Appearance.Sanitize();
        string font = FontFamilyComboBox.SelectedItem as string ?? cur.FontFamily;
        AppearanceSettings draft = cur with
        {
            FontFamily = font,
            PopupFontSize = ClampFontSize(FontSizeSlider.Value),
            CjkTitleSize = CjkSizeSlider.Value,
            PopupFontWeight = FontWeightComboBox.SelectedItem as string ?? cur.PopupFontWeight,
            PopupWidth = ClampPopupWidth(PopupWidthSlider.Value),
        };
        foreach (ColorField f in _colorFields)
            if (TryParseHex(f.Box.Text, out _)) draft = f.With(draft, f.Box.Text.Trim());
        return draft.Sanitize();
    }

    private void RefreshDraftPreview() => UpdateLivePreview(BuildDraftAppearance(), BionicReadingCheckBox.IsChecked == true);

    private void UpdateLivePreview(AppearanceSettings a, bool bionic)
    {
        if (PreviewCard is null) return;
        Color lockColor = ResolveColor(a.LockAccentColorHex, 0xFF6EE7B7);
        var textBrush = BrushOf(a.TextColorHex, 0xFFF3F4F6);
        var accentBrush = BrushOf(a.AccentColorHex, 0xFF7CC4FA);
        var lockBrush = new SolidColorBrush(lockColor);
        FontFamily font = ThemeApplicator.CreateFontFamily(a.FontFamily);
        FontWeight weight = ThemeApplicator.ParseFontWeight(a.PopupFontWeight);
        double size = ClampFontSize(a.PopupFontSize);

        PreviewCard.Background = BrushOf(a.SurfaceColorHex, 0xF51C1D22);
        PreviewCard.BorderBrush = BrushOf(a.BorderColorHex, 0xFF313440);
        PreviewCard.Width = PreviewCard.MaxWidth = Math.Min(a.PopupWidth, 456);
        PreviewTitleText.FontFamily = font;
        PreviewTitleText.FontSize = CardTypography.TitleFontSize(size);
        PreviewCjkTitle.FontFamily = font;
        PreviewCjkTitle.FontSize = a.CjkTitleSize;
        PreviewCjkTitle.Foreground = textBrush;
        PreviewTitleText.Foreground = textBrush;
        PreviewLockPill.BorderBrush = lockBrush;
        PreviewLockPill.Background = new SolidColorBrush(Color.FromArgb(0x24, lockColor.R, lockColor.G, lockColor.B));
        PreviewLockLabel.Foreground = lockBrush;
        PreviewSummaryText.FontFamily = font;
        PreviewSummaryText.FontSize = size;
        PreviewSummaryText.FontWeight = weight;
        PreviewSummaryText.LineHeight = Math.Round(size * 1.48);
        PreviewSummaryText.Foreground = textBrush;
        PreviewMetaText.Text = $"{(int)a.PopupWidth} px \u00B7 {FormatFontSize(size)} \u00B7 {a.PopupFontWeight}";

        PreviewSummaryText.Inlines.Clear();
        foreach ((string seg, bool isTerm) in PreviewSegments)
            AppendStyledWords(seg, bionic, weight, isTerm ? accentBrush : textBrush, isTerm);
    }

    private void AppendStyledWords(string text, bool bionic, FontWeight baseWeight, Brush fg, bool underline)
    {
        void Add(string value, FontWeight w) => PreviewSummaryText.Inlines.Add(new Run(value)
        {
            Foreground = fg, FontWeight = w, TextDecorations = underline ? TextDecorations.Underline : null,
        });
        if (!bionic) { Add(text, baseWeight); return; }
        for (int i = 0; i < text.Length;)
        {
            int start = i;
            bool isWord = char.IsLetterOrDigit(text[i]);
            while (i < text.Length && char.IsLetterOrDigit(text[i]) == isWord) i++;
            string tok = text[start..i];
            if (!isWord) { Add(tok, baseWeight); continue; }
            int bold = tok.Length switch { <= 3 => 1, 4 => 2, _ => (int)Math.Ceiling(tok.Length * 0.45) };
            Add(tok[..bold], FontWeights.Bold);
            if (bold < tok.Length) Add(tok[bold..], baseWeight);
        }
    }

    private void PresetButton_Click(object s, RoutedEventArgs e)
    {
        if (_isLoading || s is not Button { Tag: string name } ||
            !ProviderModelCatalog.ThemePresets.TryGetValue(name, out AppearanceSettings? preset)) return;
        UpdateAppearance(cur => preset with
        {
            FontFamily = cur.FontFamily, PopupFontSize = cur.PopupFontSize, CjkTitleSize = cur.CjkTitleSize,
            PopupFontWeight = cur.PopupFontWeight, PopupWidth = cur.PopupWidth,
        });
        ApplySettingsToUi(_settingsStore.Current);
    }

    private void ResetAppearanceButton_Click(object s, RoutedEventArgs e)
    {
        UpdateSettings(cur => cur with { Appearance = new AppearanceSettings() });
        ApplySettingsToUi(_settingsStore.Current);
    }

    private void FontFamilyComboBox_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (!_isLoading && FontFamilyComboBox.SelectedItem is string font) CommitFontFamily(font);
    }

    private void CommitFontFamily(string? raw)
    {
        if (_isLoading || _isDisposed) return;
        string font = (raw ?? string.Empty).Trim();
        if (font.Length == 0 || string.Equals(font, _settingsStore.Current.Appearance.FontFamily, StringComparison.Ordinal)) return;
        UpdateAppearance(cur => cur with { FontFamily = font });
        UpdateLivePreview(_settingsStore.Current.Appearance, _settingsStore.Current.BionicReadingEnabled);
    }

    private void FontSizeSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) =>
        OnSliderChanged(FontSizeValueText, FormatFontSize(ClampFontSize(e.NewValue)));
    private void CjkSizeSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) =>
        OnSliderChanged(CjkSizeValueText, FormatFontSize(e.NewValue));
    private void FontSizeSlider_Commit(object s, RoutedEventArgs e) => CommitFontSize();

    private void CommitFontSize()
    {
        if (_isLoading || _isDisposed) return;
        double size = ClampFontSize(FontSizeSlider.Value);
        double cjk = CjkSizeSlider.Value;
        var current = _settingsStore.Current.Appearance;
        if (size != current.PopupFontSize || cjk != current.CjkTitleSize)
            UpdateAppearance(cur => cur with { PopupFontSize = size, CjkTitleSize = cjk });
    }

    private void FontWeightComboBox_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_isLoading || FontWeightComboBox.SelectedItem is not string weight) return;
        UpdateAppearance(cur => cur with { PopupFontWeight = weight });
        UpdateLivePreview(_settingsStore.Current.Appearance, _settingsStore.Current.BionicReadingEnabled);
    }

    private void PopupWidthSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) =>
        OnSliderChanged(PopupWidthValueText, $"{ClampPopupWidth(e.NewValue)} px");
    private void PopupWidthSlider_Commit(object s, RoutedEventArgs e) => CommitPopupWidth();

    private void CommitPopupWidth()
    {
        if (_isLoading || _isDisposed) return;
        int width = ClampPopupWidth(PopupWidthSlider.Value);
        if (Math.Abs(width - _settingsStore.Current.Appearance.PopupWidth) >= 0.5)
            UpdateAppearance(cur => cur with { PopupWidth = width });
    }

    private void OnSliderChanged(TextBlock? label, string text)
    {
        if (label is not null) label.Text = text;
        if (!_isLoading && !_isDisposed) RefreshDraftPreview();
    }

    private void BionicReadingCheckBox_Changed(object s, RoutedEventArgs e)
    {
        if (_isLoading || _isDisposed) return;
        bool enabled = BionicReadingCheckBox.IsChecked == true;
        UpdateSettings(cur => cur with { BionicReadingEnabled = enabled });
        RefreshDraftPreview();
    }

    private void ColorHexBox_TextChanged(object s, TextChangedEventArgs e)
    {
        if (_isLoading || _isDisposed || s is not TextBox box) return;
        foreach (ColorField f in _colorFields)
        {
            if (!ReferenceEquals(f.Box, box)) continue;
            string text = box.Text.Trim();
            if (!UpdateColorVisual(box, f.Swatch, text)) return;
            if (!string.Equals(text, f.Get(_settingsStore.Current.Appearance), StringComparison.OrdinalIgnoreCase))
            {
                UpdateAppearance(cur => f.With(cur, text) with { ThemePreset = "Custom" });
                UpdatePresetButtons("Custom");
            }
            RefreshDraftPreview();
            return;
        }
    }

    private static bool UpdateColorVisual(TextBox box, Border swatch, string hex)
    {
        if (TryParseHex(hex, out Color color))
        {
            swatch.Background = new SolidColorBrush(color);
            box.ClearValue(BorderBrushProperty);
            return true;
        }
        box.SetResourceReference(BorderBrushProperty, "DangerBrush");
        return false;
    }

    private static SolidColorBrush BrushOf(string hex, uint fallbackArgb) => new(ResolveColor(hex, fallbackArgb));
    private static Color ResolveColor(string hex, uint fallbackArgb) => TryParseHex(hex, out Color c) ? c : Argb(fallbackArgb);
    private static Color Argb(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static bool TryParseHex(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string s = value.Trim();
        if (s[0] != '#' || (s.Length != 7 && s.Length != 9)) return false;
        for (int i = 1; i < s.Length; i++) if (!char.IsAsciiHexDigit(s[i])) return false;
        uint argb = uint.Parse(s.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        color = Argb(s.Length == 7 ? argb | 0xFF000000u : argb);
        return true;
    }

    private static double ClampFontSize(double v) => Math.Clamp(Math.Round(v * 2.0, MidpointRounding.AwayFromZero) / 2.0, MinFontSize, MaxFontSize);
    private static int ClampPopupWidth(double v) => Math.Clamp((int)(Math.Round(v / PopupWidthStep, MidpointRounding.AwayFromZero) * PopupWidthStep), MinPopupWidth, MaxPopupWidth);
    private static string FormatFontSize(double size) => size.ToString("0.#", CultureInfo.InvariantCulture) + " pt";

    private sealed record ColorField(TextBox Box, Border Swatch, Func<AppearanceSettings, string> Get, Func<AppearanceSettings, string, AppearanceSettings> With);
}
