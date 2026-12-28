using System.Globalization;
using System.Resources;

namespace WhatsAppNative.Helpers;

/// <summary>
/// The app's own words, in the language it runs in (Settings › Language).
///
/// Every string lives in Resources/Strings.resx with a key, and each language is a satellite
/// assembly beside it (Resources/Strings.pt-BR.resx). A key a language doesn't carry falls back to
/// English, and a key nothing carries shows as the key itself, which is how a missing string is
/// noticed rather than silently blank.
///
/// XAML reads them through x:Bind, which is how this app already reaches Helpers:
/// Text="{x:Bind helpers:Loc.T('rail.chats')}"
/// </summary>
public static class Loc
{
    private static readonly ResourceManager Strings =
        new("WhatsAppNative.Resources.Strings", typeof(Loc).Assembly);

    /// <summary>
    /// The language chosen in Settings, as stored in ui.json ("" follows Windows). Set once, before
    /// the window is built: what is on screen was written in the language the app started in.
    /// </summary>
    public static string Language { get; private set; } = "";

    /// <summary>Points the app at a language. Called at startup, before any text is made.</summary>
    public static void Apply(string? language)
    {
        Language = language ?? "";
        var culture = CultureFor(Language);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    /// <summary>The text for a key, in the language the app is running in.</summary>
    public static string T(string key) => Strings.GetString(key, CultureInfo.CurrentUICulture) ?? key;

    /// <summary>
    /// The text for a key, or null when nothing carries it. A sentence whose id comes from the core
    /// (a notice) asks this way, so an id this build doesn't know reads as nothing rather than as the
    /// id itself.
    /// </summary>
    public static string? Try(string key) => Strings.GetString(key, CultureInfo.CurrentUICulture);

    /// <summary>Text for a key with numbers or names in it: "Quick reaction {0}: {1}".</summary>
    public static string T(string key, params object?[] parts) => string.Format(T(key), parts);

    private static CultureInfo CultureFor(string language) =>
        string.IsNullOrEmpty(language) ? CultureInfo.InstalledUICulture : CultureInfo.GetCultureInfo(language);
}
