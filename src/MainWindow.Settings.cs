using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using WhatsAppNative.Helpers;
using WhatsAppNative.Models;

namespace WhatsAppNative;

/// <summary>
/// Settings (quick reactions, developer mode) and the chat list's right-click menu.
/// </summary>
public sealed partial class MainWindow
{
    // ───────────── Settings: language ─────────────

    /// <summary>
    /// The choices in Settings › Language: what ui.json keeps, and the name it reads as. The two
    /// languages are named in themselves, so they read the same whichever one is on; only "follow
    /// Windows" has to be translated.
    /// </summary>
    private static readonly (string Value, string Label)[] Languages =
    [
        ("", Helpers.Loc.T("settings.language.system")),
        ("en-US", "English"),
        ("pt-BR", "Português (Brasil)"),
    ];

    /// <summary>
    /// Language is picked here and read at the next start (Helpers/Loc.Apply in App.OnLaunched):
    /// every label on screen was made once, in the language the app started in, so a live swap
    /// would have to rebuild the window.
    /// </summary>
    private void SetupLanguage()
    {
        LanguageBox.ItemsSource = Languages.Select(language => language.Label).ToArray();
        LanguageBox.SelectedIndex = Math.Max(0, Array.FindIndex(Languages, language => language.Value == _ui.Language));
        LanguageBox.SelectionChanged += (_, _) =>
        {
            var language = Languages[Math.Max(0, LanguageBox.SelectedIndex)].Value;
            if (language == _ui.Language) return;
            _ui.Language = language;
            _ui.Save();
            LanguageRestartHint.Visibility = Visibility.Visible;
        };
        LanguageRestartHint.Visibility = Visibility.Collapsed;
    }

    // ───────────── Settings: quick reactions ─────────────

    private static readonly string[] DefaultQuickReactions = ["❤️", "👍", "😂", "😮", "😢"];

    /// <summary>The five slots in Settings; click one to swap its emoji.</summary>
    private void BuildQuickReactionSlots()
    {
        QuickReactionSlots.Children.Clear();
        for (var i = 0; i < _ui.QuickReactions.Length; i++)
        {
            var index = i;
            var slot = new Button
            {
                Width = 48,
                Height = 48,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Content = new TextBlock { Text = _ui.QuickReactions[i], FontSize = 26, FontFamily = Controls.EmojiPicker.EmojiFont },
            };
            ToolTipService.SetToolTip(slot, Helpers.Loc.T(index == 0 ? "settings.quickReactions.first" : "settings.quickReactions.change"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slot,
                Helpers.Loc.T("settings.quickReactions.slot", index + 1, _ui.QuickReactions[i]));
            slot.Click += (_, _) => OpenEmojiPicker(slot, emoji =>
            {
                var list = _ui.QuickReactions.ToList();
                var existing = list.IndexOf(emoji);
                if (existing >= 0) list[existing] = list[index];   // already there: swap places
                list[index] = emoji;
                _ui.QuickReactions = [.. list];
                _ui.Save();
                BuildQuickReactionSlots();
            }, closeOnPick: true);
            QuickReactionSlots.Children.Add(slot);
        }
    }

    // ───────────── Settings: automatic downloads ─────────────

    /// <summary>The three choices, in the order the boxes show them: the stored value and its label.</summary>
    private static readonly (string Value, string Label)[] DownloadChoices =
    [
        ("always", Helpers.Loc.T("settings.downloads.always")),
        ("open", Helpers.Loc.T("settings.downloads.open")),
        ("never", Helpers.Loc.T("settings.downloads.never")),
    ];

    /// <summary>Fills the four boxes from the settings, each showing the choice it holds.</summary>
    private void SetupDownloads()
    {
        FillDownloadBox(DownloadPhotosBox, _ui.DownloadPhotos);
        FillDownloadBox(DownloadVideosBox, _ui.DownloadVideos);
        FillDownloadBox(DownloadAudioBox, _ui.DownloadAudio);
        FillDownloadBox(DownloadDocumentsBox, _ui.DownloadDocuments);
        PauseDownloadsSwitch.IsOn = _ui.PauseDownloadsOnMetered;
        WatchMetered();
    }

    /// <summary>What the core was last told the connection costs (null: nothing yet).</summary>
    private bool? _meteredSent;
    private DispatcherTimer? _meteredTimer;

    /// <summary>
    /// Tells the core how to save attachments as they arrive: at start, and after every change.
    /// Only messages that arrive while the app runs are affected; history waits for its chat.
    /// </summary>
    private void SendDownloads()
    {
        var metered = Helpers.Network.IsMetered();
        _meteredSent = metered;
        _core?.SetDownloads(_ui.DownloadPhotos, _ui.DownloadVideos, _ui.DownloadAudio, _ui.DownloadDocuments,
                            _ui.PauseDownloadsOnMetered && metered);
    }

    /// <summary>
    /// A laptop that moves onto a hotspot in the middle of a session: what the connection costs is
    /// looked at once a minute, and the core is told again when it changes, so the automatic
    /// downloads pause there and pick up again on Wi-Fi.
    /// </summary>
    private void WatchMetered()
    {
        if (_meteredTimer is not null) return;
        _meteredTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _meteredTimer.Tick += (_, _) =>
        {
            if (Helpers.Network.IsMetered() != _meteredSent) SendDownloads();
        };
        _meteredTimer.Start();
    }

    private static void FillDownloadBox(ComboBox box, string value)
    {
        box.Items.Clear();
        foreach (var (choice, label) in DownloadChoices)
            box.Items.Add(new ComboBoxItem { Content = label, Tag = choice });
        box.SelectedIndex = Math.Max(0, Array.FindIndex(DownloadChoices, c => c.Value == value));
    }

    private void Downloads_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox box || (box.SelectedItem as ComboBoxItem)?.Tag is not string choice) return;
        // Filling the boxes comes back here; the choice is the stored one, so nothing is saved.
        if (box == DownloadPhotosBox) { if (_ui.DownloadPhotos == choice) return; _ui.DownloadPhotos = choice; }
        else if (box == DownloadVideosBox) { if (_ui.DownloadVideos == choice) return; _ui.DownloadVideos = choice; }
        else if (box == DownloadAudioBox) { if (_ui.DownloadAudio == choice) return; _ui.DownloadAudio = choice; }
        else if (box == DownloadDocumentsBox) { if (_ui.DownloadDocuments == choice) return; _ui.DownloadDocuments = choice; }
        else return;
        _ui.Save();
        SendDownloads();
    }

    private void PauseDownloads_Toggled(object sender, RoutedEventArgs e)
    {
        if (_ui.PauseDownloadsOnMetered == PauseDownloadsSwitch.IsOn) return;
        _ui.PauseDownloadsOnMetered = PauseDownloadsSwitch.IsOn;
        _ui.Save();
        SendDownloads();
    }

    /// <summary>
    /// Settings › Voice messages: the paragraph about Web Media Extensions is for a PC that hasn't
    /// got them, so it is shown where it is worth its room and never where it isn't. The answer is
    /// asked early (MediaExtensions.Warm at start), so it is usually ready by now and the section is
    /// decided in the same tick; the panel starts hidden, so a slow answer delays it rather than
    /// showing something that then has to go. Kept for the run: installing the extensions while the
    /// app is open shows from the next start.
    /// </summary>
    private async void ShowPlaybackHelp() =>
        PlaybackHelp.Visibility = await Helpers.MediaExtensions.Asked ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Settings › Voice messages: Web Media Extensions in the Microsoft Store, which is what lets
    /// Windows open an Ogg at all. The Store app opens its own page for the package; a machine
    /// without it (or with it failing) gets the web page instead.
    /// </summary>
    private async void InstallMediaExtensions_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-windows-store://pdp/?ProductId=9N5TDP8VCMHS"))) return;
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.microsoft.com/store/productId/9N5TDP8VCMHS"));
        }
        catch (Exception ex)
        {
            Helpers.AppLog.Write("opening the Microsoft Store page failed", ex);
            ShowToast(false, Helpers.Loc.T("text.couldntOpenTheStore"));
        }
    }

    private void SystemAccent_Toggled(object sender, RoutedEventArgs e)
    {
        if (_ui.UseSystemAccent == SystemAccentSwitch.IsOn) return;
        _ui.UseSystemAccent = SystemAccentSwitch.IsOn;
        _ui.Save();
        Helpers.AppColors.Apply(_ui.UseSystemAccent);
    }

    /// <summary>
    /// Settings › Customization › Theme: Windows' own color settings, where the default app mode
    /// the "use system setting" choice follows is changed (ms-settings:colors).
    /// </summary>
    private async void WindowsColorSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:colors"));
        }
        catch (Exception ex)
        {
            Helpers.AppLog.Write("opening Windows color settings failed", ex);
            ShowToast(false, Helpers.Loc.T("text.couldntOpenLink", ex.Message));
        }
    }

    /// <summary>Settings › Customization › Coloured names: a sender's name in their own colour, or the app's.</summary>
    private void ColouredNames_Toggled(object sender, RoutedEventArgs e)
    {
        if (_ui.ColouredNames == ColouredNamesSwitch.IsOn) return;
        _ui.ColouredNames = ColouredNamesSwitch.IsOn;
        _ui.Save();
        Helpers.SenderColors.UsePerPerson(_ui.ColouredNames);
    }

    /// <summary>Settings › Customization › Smooth scrolling: the wheel glides instead of stepping.</summary>
    private void SmoothScroll_Toggled(object sender, RoutedEventArgs e)
    {
        if (_ui.SmoothScroll == SmoothScrollSwitch.IsOn) return;
        _ui.SmoothScroll = SmoothScrollSwitch.IsOn;
        _ui.Save();
        SmoothScroll.Enabled = _ui.SmoothScroll;
    }

    /// <summary>
    /// Settings › Customization › Smooth zoom: a zoom travels to where it was asked for, or lands
    /// there at once. With Windows' own animation setting off, the picture never travels, so the
    /// switch is there only to say what this app would do otherwise.
    /// </summary>
    private void SmoothZoom_Toggled(object sender, RoutedEventArgs e)
    {
        if (!SmoothZoomSwitch.IsEnabled) return;   // Windows has motion off: this isn't the user's to set
        if (_ui.SmoothZoom == SmoothZoomSwitch.IsOn) return;
        _ui.SmoothZoom = SmoothZoomSwitch.IsOn;
        _ui.Save();
        ApplyZoomMotion();
    }

    /// <summary>Settings › Customization › Stickers: only the one under the pointer moves.</summary>
    private void StickerHover_Toggled(object sender, RoutedEventArgs e)
    {
        if (_ui.StickersOnHover == StickerHoverSwitch.IsOn) return;
        _ui.StickersOnHover = StickerHoverSwitch.IsOn;
        _ui.Save();
        Controls.StickerView.AnimateOnHover = _ui.StickersOnHover;
    }

    /// <summary>Brushes that took the accent when they were created pick up the new one on a theme refresh.</summary>
    private void RefreshTheme()
    {
        var requested = Root.RequestedTheme;
        Root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        Root.RequestedTheme = requested;
    }

    /// <summary>Developer mode (names, numbers and photos blurred) is switched from the tray icon's menu.</summary>
    private void SetDeveloperMode(bool on)
    {
        if (_ui.DeveloperMode == on) return;
        _ui.DeveloperMode = on;
        _ui.Save();
        ApplyDeveloperMode();
    }

    private void ApplyDeveloperMode()
    {
        Controls.Redact.SetEnabled(_ui.DeveloperMode);
        ViewModel.HideProfilePhoto = _ui.DeveloperMode;   // your own photo on the rail
    }

    private void ResetQuickReactions_Click(object sender, RoutedEventArgs e)
    {
        _ui.QuickReactions = [.. DefaultQuickReactions];
        _ui.Save();
        BuildQuickReactionSlots();
    }

    // ───────────── Settings: expander chevrons ─────────────

    /// <summary>
    /// The chevron's chip, as the stock WinUI Expander draws it: transparent at rest, a subtle
    /// rounded fill around the glyph while the header is hovered (the theme's
    /// ExpanderChevronPointerOverBackground), a fainter one while pressed
    /// (ExpanderChevronPressedBackground). The toolkit hosts its chevron in a ContentControl, and
    /// a ContentControl's template draws no background, so the theme's chevron brushes never
    /// painted and no state could light the chip. This template draws the container from the same
    /// brushes (bound through, so the theme keeps recolouring it), plus an overlay that
    /// SetupExpanderChevrons lights from the header's own states: the row keeps its rest fill and
    /// border (MainWindow.xaml points the header's hover and pressed brushes at them), so hover
    /// and press answer only here, at the chevron — the stock Expander's behavior.
    /// </summary>
    private static readonly Lazy<ControlTemplate> ChevronChipTemplate = new(() => (ControlTemplate)XamlReader.Load(
        """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="ContentControl">
            <Grid>
                <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                        BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="{TemplateBinding CornerRadius}" />
                <Border x:Name="ChevronChipOverlay" Opacity="0" CornerRadius="{TemplateBinding CornerRadius}" />
                <ContentPresenter Content="{TemplateBinding Content}" ContentTemplate="{TemplateBinding ContentTemplate}"
                                  HorizontalContentAlignment="{TemplateBinding HorizontalContentAlignment}"
                                  VerticalContentAlignment="{TemplateBinding VerticalContentAlignment}" />
            </Grid>
        </ControlTemplate>
        """));

    private int _chevronPatchAttempts;

    /// <summary>
    /// The panel starts collapsed, so the expanders' templates — header ToggleButton and chevron
    /// included — are built only once it is first shown and laid out. Patch on the first layouts of
    /// a shown panel until every expander has its chevron, or give up: a toolkit that renames its
    /// parts simply keeps the bare glyph.
    /// </summary>
    private void SetupExpanderChevrons() => SettingsPanel.LayoutUpdated += PatchExpanderChevrons;

    private void PatchExpanderChevrons(object? sender, object e)
    {
        // Layout passes run while the panel is still collapsed, and none of the expanders'
        // templates exists yet then; only a shown panel has headers and chevrons to patch.
        if (SettingsPanel.Visibility != Visibility.Visible) return;
        try
        {
            PatchExpanderChevronsCore();
        }
        catch (Exception ex)
        {
            // A patch against the toolkit's template parts must degrade, never crash the panel.
            Helpers.AppLog.Write("settings: patching the expander chevrons failed", ex);
            SettingsPanel.LayoutUpdated -= PatchExpanderChevrons;
        }
    }

    private void PatchExpanderChevronsCore()
    {
        var expanders = VisualDescendants<SettingsExpander>(SettingsPanel).ToList();
        var patched = 0;
        foreach (var expander in expanders)
        {
            var header = VisualDescendants<ToggleButton>(expander).FirstOrDefault(t => t.Name == "ExpanderHeader");
            var chevron = VisualDescendants<ContentControl>(expander).FirstOrDefault(c => c.Name == "ExpandCollapseChevronBorder");
            if (header is null || chevron is null) continue;
            if (ReferenceEquals(chevron.Template, ChevronChipTemplate.Value)) { patched++; continue; }
            chevron.Template = ChevronChipTemplate.Value;
            // The header's own states drive the chip, so mouse, keyboard and press-drag edges all
            // answer the way the stock Expander's states do. No states group: no chip, quietly.
            var grid = VisualDescendants<Grid>(header).FirstOrDefault(g => g.Name == "ToggleButtonGrid");
            var states = grid is null ? null : VisualStateManager.GetVisualStateGroups(grid)
                .FirstOrDefault(g => g.Name == "CommonStates");
            if (states is not null)
                states.CurrentStateChanged += (_, _) => LightChevron(chevron, states.CurrentState?.Name);
            patched++;
        }
        if ((expanders.Count > 0 && patched == expanders.Count) || ++_chevronPatchAttempts >= 10)
            SettingsPanel.LayoutUpdated -= PatchExpanderChevrons;
    }

    /// <summary>
    /// Lights the chip for the header's current state — the stock Expander's own answers: a
    /// subtle fill around the chevron on hover, a fainter one while pressed, nothing otherwise.
    /// The brushes follow the window's theme.
    /// </summary>
    private static void LightChevron(ContentControl chevron, string? state)
    {
        // The template is realised on the layout after it is set, so the chip can be missing on
        // the very first state change; the next one answers.
        var chip = VisualDescendants<Border>(chevron).FirstOrDefault(b => b.Name == "ChevronChipOverlay");
        if (chip is null) return;
        var brush = state switch
        {
            "PointerOver" or "CheckedPointerOver" => "SubtleFillColorSecondaryBrush",
            "Pressed" or "CheckedPressed" => "SubtleFillColorTertiaryBrush",
            _ => null,
        };
        if (brush is null) { chip.Opacity = 0; return; }
        chip.Background = Themed.Brush(brush);
        chip.Opacity = 1;
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in VisualDescendants<T>(child)) yield return nested;
        }
    }
}
