using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Theme brushes for things built in code. <c>Application.Current.Resources[key]</c> answers
/// for the Windows theme; with Settings → Theme set to Light or Dark the window can differ,
/// so this looks the key up in the theme dictionary the window is actually using — High
/// Contrast's when Windows is in it, which is the dictionary XAML has always honoured and
/// brushes built here used to skip.
///
/// A lookup is a dictionary read once the theme is known: the walk through the merged
/// dictionaries it used to be was paid by every row, on every bind, to get the same few
/// brushes back.
/// </summary>
public static class Themed
{
    /// <summary>The window's actual theme (kept up to date by MainWindow).</summary>
    public static ElementTheme Theme
    {
        get => _theme;
        set { _theme = value; _stale = true; }
    }

    private static ElementTheme _theme = ElementTheme.Default;

    /// <summary>Whether the window is drawing on a light background (High Contrast follows the OS).</summary>
    public static bool IsLight
    {
        get { if (_stale) Rebuild(); return _light; }
    }

    private static bool _light = false;

    /// <summary>The brushes found for <see cref="_names"/>.</summary>
    private static readonly Dictionary<string, Brush> Cache = [];

    /// <summary>The theme dictionaries to try, in order: the first that has the key answers.</summary>
    private static string[] _names = ["Dark", "Default"];

    /// <summary>Set when the answer may have changed: the window's theme, or High Contrast.</summary>
    private static volatile bool _stale = true;

    private static Windows.UI.ViewManagement.AccessibilitySettings? _accessibility;

    public static Brush Brush(string key)
    {
        if (_stale) Rebuild();
        if (Cache.TryGetValue(key, out var known)) return known;
        Brush? brush = null;
        foreach (var name in _names)
            if (Find(Application.Current.Resources, name, key) is Brush found) { brush = found; break; }
        brush ??= (Brush)Application.Current.Resources[key];
        Cache[key] = brush;
        return brush;
    }

    /// <summary>Which dictionaries this window is drawing with, and what it already answered from.</summary>
    private static void Rebuild()
    {
        var highContrast = false;
        try
        {
            if (_accessibility is null)
            {
                _accessibility = new Windows.UI.ViewManagement.AccessibilitySettings();
                // Raised off the UI thread: it only says the answers may have changed.
                _accessibility.HighContrastChanged += (_, _) => _stale = true;
            }
            highContrast = _accessibility.HighContrast;
        }
        catch { }   // no accessibility settings here: the window's own theme it is
        var light = _theme == ElementTheme.Light
                    || (_theme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Light);
        _light = light;
        _names = highContrast ? ["HighContrast"] : light ? ["Light"] : ["Dark", "Default"];
        Cache.Clear();
        _stale = false;
    }

    private static object? Find(ResourceDictionary dictionary, string theme, string key)
    {
        if (dictionary.ThemeDictionaries.TryGetValue(theme, out var themed) && themed is ResourceDictionary t && t.TryGetValue(key, out var value))
            return value;
        foreach (var merged in dictionary.MergedDictionaries)
            if (Find(merged, theme, key) is { } found)
                return found;
        return null;
    }
}
