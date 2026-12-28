using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace WhatsAppNative.Helpers;

/// <summary>
/// WhatsApp green, or the Windows accent colour (Settings → Use Windows accent colour), for
/// everything the app paints in its accent: buttons, toggles, the rail's selection bar, text
/// boxes, and the chat's own — pings, unread dots and times, the pins' bars, mentions, the
/// buttons in a conversation. It swaps the app's SystemAccentColor* overrides (App.xaml) and
/// recolours the two chat accents in Styles/Theme.xaml, which is what the XAML around a message
/// reads. Follows Windows when its accent changes.
///
/// A sender's name is not the app's colour but the sender's (Helpers/SenderColors), so it is
/// not here; a status ring stays green whatever the accent, as it is WhatsApp's own.
/// </summary>
public static class AppColors
{
    private static readonly (string Key, UIColorType Type)[] Accents =
    [
        ("SystemAccentColor", UIColorType.Accent),
        ("SystemAccentColorLight1", UIColorType.AccentLight1),
        ("SystemAccentColorLight2", UIColorType.AccentLight2),
        ("SystemAccentColorLight3", UIColorType.AccentLight3),
        ("SystemAccentColorDark1", UIColorType.AccentDark1),
        ("SystemAccentColorDark2", UIColorType.AccentDark2),
        ("SystemAccentColorDark3", UIColorType.AccentDark3),
    ];

    /// <summary>
    /// The chat's two accents, per theme dictionary: the fill (a dot, a badge, a bar) and the
    /// colour text is written in. Each takes the shade of the accent its green stood in for —
    /// the light theme's #008069 is the accent's dark1 and the dark theme's #25D366 its light2 —
    /// so a swapped accent keeps the weight the greens had on that theme. High Contrast has no
    /// entry: those brushes answer in Windows' own colours already.
    /// </summary>
    private static readonly (string Theme, string Key, UIColorType Type)[] Chats =
    [
        ("Light", "ChatAccentBrush", UIColorType.AccentDark1),
        ("Light", "ChatAccentTextBrush", UIColorType.AccentDark2),
        ("Dark", "ChatAccentBrush", UIColorType.AccentLight2),
        ("Dark", "ChatAccentTextBrush", UIColorType.AccentLight3),
    ];

    private static readonly UISettings System = new();
    private static Dictionary<string, Color>? _whatsApp;
    private static Dictionary<(object Dictionary, string Key), Color>? _green;

    public static bool UseSystem { get; private set; }

    /// <summary>Green ring around avatars with an unseen status (WhatsApp's, whatever the accent).</summary>
    public static SolidColorBrush StatusRing { get; } = new(Color.FromArgb(255, 0x1D, 0xAA, 0x61));

    /// <summary>Raised after a switch, once the resources are updated (the window refreshes its theme).</summary>
    public static event Action? Changed;

    public static void Apply(bool useSystem)
    {
        var resources = Application.Current.Resources;
        _whatsApp ??= Accents.ToDictionary(a => a.Key, a => (Color)resources[a.Key]);
        UseSystem = useSystem;
        foreach (var (key, type) in Accents)
            resources[key] = useSystem ? System.GetColorValue(type) : _whatsApp[key];
        RepaintChats(useSystem);
        // A name follows the accent when names aren't each their own colour, so it repaints with it.
        SenderColors.Repaint();
        Changed?.Invoke();
    }

    /// <summary>
    /// Recolours the chat accents in place. The brushes are the theme dictionaries' own, so
    /// everything holding one — a brush a row was built with, a brush x:Bind handed out, the ones
    /// Helpers/Themed keeps — repaints with them, and no row has to be built again.
    /// </summary>
    private static void RepaintChats(bool useSystem)
    {
        _green ??= [];
        foreach (var (theme, key, type) in Chats)
        {
            if (ThemeDictionary(theme) is not { } dictionary) continue;
            if (!dictionary.TryGetValue(key, out var value) || value is not SolidColorBrush brush) continue;
            var slot = ((object)dictionary, key);
            if (!_green.TryGetValue(slot, out var green)) _green[slot] = green = brush.Color;
            brush.Color = useSystem ? System.GetColorValue(type) : green;
        }
    }

    /// <summary>The window style's dictionary for a theme (Styles/Theme.xaml, merged in App.xaml).</summary>
    private static ResourceDictionary? ThemeDictionary(string theme) => Find(Application.Current.Resources, theme);

    private static ResourceDictionary? Find(ResourceDictionary dictionary, string theme)
    {
        if (dictionary.ThemeDictionaries.TryGetValue(theme, out var themed) && themed is ResourceDictionary match) return match;
        foreach (var merged in dictionary.MergedDictionaries)
            if (Find(merged, theme) is { } found)
                return found;
        return null;
    }

    /// <summary>Re-applies when Windows' accent colour changes (while in system mode).</summary>
    public static void FollowWindows(Microsoft.UI.Dispatching.DispatcherQueue ui) =>
        System.ColorValuesChanged += (_, _) => ui.TryEnqueue(() => { if (UseSystem) Apply(true); });
}
