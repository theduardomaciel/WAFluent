using Microsoft.UI.Xaml.Media;
using WhatsAppNative.Controls;

namespace WhatsAppNative.Helpers;

/// <summary>
/// The colour a person's name is written in over their message, the way WhatsApp's phone app does
/// it: one colour out of a fixed palette, picked from who wrote it — the same pick that colours the
/// initials circle beside it (Controls/Avatar), so the name and the circle over it say the same
/// person. An unsaved contact is hashed by their number, which is what the bubble shows for them
/// anyway.
///
/// The shade follows the window: the palette's own colour on a light one, the same hue lifted on a
/// dark one (Avatar.NameColor), which is why the brushes are repainted in place rather than handed
/// out and forgotten — a row holds the brush, so a theme flip or an accent change repaints it
/// without a row being built again.
///
/// Settings › Coloured names turns it off, and every name goes back to the app's accent, which is
/// what every sender label read before.
/// </summary>
public static class SenderColors
{
    private static readonly Dictionary<string, SolidColorBrush> Made = [];

    /// <summary>Each person keeps a colour of their own (Settings › Coloured names).</summary>
    public static bool PerPerson { get; private set; } = true;

    public static Brush Of(string? who)
    {
        who ??= "";
        if (Made.TryGetValue(who, out var known)) return known;
        var brush = new SolidColorBrush(Shade(who));
        Made[who] = brush;
        return brush;
    }

    /// <summary>The person's own colour, or the app's accent when they have none of their own.</summary>
    private static Windows.UI.Color Shade(string who)
    {
        if (PerPerson) return Avatar.NameColor(who, Themed.IsLight);
        // Every sender label read the app's accent before it had a colour of its own; a theme with no
        // solid brush to ask (High Contrast) keeps each person's shade rather than losing the name.
        return Themed.Brush("ChatAccentTextBrush") is SolidColorBrush accent
            ? accent.Color
            : Avatar.NameColor(who, Themed.IsLight);
    }

    /// <summary>
    /// Repaints every brush made so far: the window's theme flipped, the accent changed, or each
    /// person's colour was switched on or off. The brushes are the rows' own, so nothing rebinds.
    /// </summary>
    public static void Repaint()
    {
        foreach (var (who, brush) in Made) brush.Color = Shade(who);
    }

    /// <summary>Settings › Coloured names: each person's own colour, or the app's.</summary>
    public static void UsePerPerson(bool on)
    {
        PerPerson = on;
        Repaint();
    }
}
