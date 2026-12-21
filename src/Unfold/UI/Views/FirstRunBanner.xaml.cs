using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows.Navigation;
using Unfold.Capture;
using Unfold.Dictionary;
using System.Windows;
using System.Windows.Controls;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI.Views;

public sealed partial class FirstRunBanner : UserControl
{
    private sealed record FeatureCard(string Badge, string Title, string Description);

    private readonly DictionaryPackManager _packs;
    private readonly SettingsStore _settingsStore;
    private readonly UnfoldLookupService _lookupService;

    public event Action? DismissRequested;

    public FirstRunBanner(SettingsStore settingsStore, UnfoldLookupService lookupService, DictionaryPackManager packs)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        _packs = packs ?? throw new ArgumentNullException(nameof(packs));
        InitializeComponent();
        RefreshState();
    }

    public bool HasLookupSource { get; private set; }

    public void RefreshState(bool reopenedFromHelp = false)
    {
        AppSettings settings = _settingsStore.Current;
        bool canExplain = _lookupService.GetProviderAvailabilities().Any(static p => p.IsAvailable);
        bool canLookUp = _packs.HasEnabledPacks();
        HasLookupSource = canExplain || canLookUp;
        SetupNoticeBorder.Visibility = HasLookupSource ? Visibility.Collapsed : Visibility.Visible;
        TryItSection.Visibility = (settings.ActiveMode == UnfoldMode.Dictionary ? canLookUp : canExplain)
            ? Visibility.Visible : Visibility.Collapsed;

        string region = HotkeyParser.RegionCapture(settings).CanonicalDisplay;
        string mode = HotkeyParser.ModeSwitcher(settings).CanonicalDisplay;
        FeatureCards.ItemsSource = new FeatureCard[]
        {
            new(mode, "Switch modes",
                "Press the shortcut and click Explain or Dictionary. You can also click the icon beside General."),
            new($"Hold {settings.HoverModifier}", "Look up a word",
                "Point at a word on screen. Hold the same key over a word inside a card to explore it."),
            new(region, "Select a region",
                "Drag a box around text, even in a picture. Press Esc to cancel."),
            new("Pin", "Keep a card open",
                "Click Pin or rest the pointer on a card with Auto pin enabled. Drag the header to move it."),
            new("Save", "Keep an answer",
                "Save closes the card. Reopen entries in Words \u2192 Saved, or export saved dictionary words to Anki."),
            new("Explain", "Translate an answer",
                "Click the language button to translate. Click again to return to the original."),
        };
        TryPromptText.Text = $"Hold {settings.HoverModifier} over a word below or press {region} and drag a box around it.";
        GeneralTabDescText.Text = "Manage dictionaries, AI engines, languages, shortcuts and pinning.";
        DismissButton.Content = reopenedFromHelp ? "Back to Settings" : "Start using Unfold";
    }

    private void SourceLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (e.Uri.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(Window.GetWindow(this), $"Could not open {e.Uri}.", "Unfold");
        }
    }

    private void DismissButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_settingsStore.Current.HasCompletedFirstRun)
        {
            _settingsStore.Update(static s => s with { HasCompletedFirstRun = true });
        }

        DismissRequested?.Invoke();
    }
}
