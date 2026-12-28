using Microsoft.UI.Xaml.Media;
using WhatsAppNative.Controls;

namespace WhatsAppNative.Helpers;

/// <summary>
/// The colour a person's name is written in over their message, the way WhatsApp's phone app
/// does it: one colour out of a fixed palette, picked from who wrote it — the same pick that
/// colours the initials circle beside it (Controls/Avatar), so the name and the circle over it
/// say the same person. An unsaved contact is hashed by their number, which is what the bubble
/// shows for them anyway.
///
/// A brush is kept once it is made and handed out again: a conversation asks for one per row,
/// and a row scrolled away and back gets the brush it had. They are not per theme — the palette
/// reads on a white bubble and on a dark one, as the circles it comes from do.
/// </summary>
public static class SenderColors
{
    private static readonly Dictionary<string, SolidColorBrush> Made = [];

    public static Brush Of(string? who)
    {
        who ??= "";
        if (Made.TryGetValue(who, out var known)) return known;
        var brush = new SolidColorBrush(Avatar.InitialsColor(who));
        Made[who] = brush;
        return brush;
    }
}
