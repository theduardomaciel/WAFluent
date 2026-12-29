using System.Text.Json;
using System.Text.Json.Serialization;

namespace WhatsAppNative.Services;

/// <summary>
/// Window/layout preferences, kept in %LOCALAPPDATA%\WAFluent\ui.json (the app is
/// unpackaged, so there is no ApplicationData). Unreadable or missing file = defaults.
/// </summary>
public sealed class UiSettings
{
    private static readonly string FilePath = Path.Combine(CoreClient.DataDirectory, "ui.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Width of the chat list pane, in effective pixels.</summary>
    public double ChatListWidth { get; set; } = 340;

    /// <summary>The chat list was dragged shut (or double-clicked closed).</summary>
    public bool ChatListCollapsed { get; set; }

    /// <summary>The window's last size and place (physical pixels, restored bounds) and whether it was maximized.</summary>
    public int WindowX { get; set; }
    public int WindowY { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    /// <summary>This PC is linked to a phone: the app starts on the chats, not the link screen.</summary>
    public bool Linked { get; set; }

    /// <summary>System (follows Windows), Light or Dark.</summary>
    public string Theme { get; set; } = "System";

    /// <summary>The language the app's own words are in: "" follows Windows, or "en-US", "pt-BR" (Helpers/Loc).</summary>
    public string Language { get; set; } = "";

    /// <summary>Minimizing hides the window to a tray icon.</summary>
    public bool MinimizeToTray { get; set; }

    /// <summary>The Windows accent colour instead of WhatsApp green (Helpers/AppColors).</summary>
    public bool UseSystemAccent { get; set; }

    /// <summary>
    /// Each sender's name in a colour of their own, the one their initials circle has
    /// (Helpers/SenderColors). Off: every name takes the app's accent, as they all once did.
    /// </summary>
    public bool ColouredNames { get; set; } = true;

    /// <summary>The microphone voice notes record from (its device id; empty: Windows' default).</summary>
    public string MicrophoneId { get; set; } = "";

    /// <summary>When the Calls page was last looked at (Unix seconds): missed calls after it are counted on the rail.</summary>
    public long CallsSeenAt { get; set; }

    /// <summary>
    /// When the app last asked the fork for a new version by itself (Unix seconds, MainWindow.Updates.cs):
    /// a check the user asks for always asks again.
    /// </summary>
    public long UpdatesCheckedAt { get; set; }

    /// <summary>The camera video calls use ("" = Windows' default).</summary>
    public string CameraId { get; set; } = "";

    /// <summary>The pointer is a hand over anything clickable (Helpers/HandCursor).</summary>
    public bool HandCursor { get; set; } = true;

    /// <summary>The wheel glides instead of stepping (Helpers/SmoothScroll).</summary>
    public bool SmoothScroll { get; set; } = true;

    /// <summary>
    /// A zoom travels to where it was asked for instead of landing there at once (MainWindow.Lightbox).
    /// Windows' own animation setting wins over it: with motion off there, it is instant either way.
    /// </summary>
    public bool SmoothZoom { get; set; } = true;

    /// <summary>Chats: only the sticker under the pointer moves (its first frame otherwise).</summary>
    public bool StickersOnHover { get; set; }

    /// <summary>Times as "18:27" (off: "6:27 pm").</summary>
    public bool Use24Hour { get; set; } = true;

    /// <summary>Photos and videos go in HD by default (when they're bigger than standard).</summary>
    public bool HdMedia { get; set; }

    /// <summary>
    /// When an attachment of that kind is saved to this PC: "always" (as it arrives), "open" (when
    /// you open the chat) or "never" (only when you ask). Photos and voice messages come as
    /// WhatsApp's own app does it; history from the phone is always fetched when you open a chat.
    /// </summary>
    public string DownloadPhotos { get; set; } = "always";
    public string DownloadVideos { get; set; } = "open";
    public string DownloadAudio { get; set; } = "always";
    public string DownloadDocuments { get; set; } = "open";

    /// <summary>Hold automatic downloads on a connection Windows charges for (a phone hotspot).</summary>
    public bool PauseDownloadsOnMetered { get; set; } = true;

    /// <summary>Windows notifications for new messages (not for muted chats).</summary>
    public bool Notifications { get; set; } = true;

    /// <summary>
    /// Your GIPHY API key, sealed with Windows' DPAPI for this account (Helpers/Secret), so ui.json
    /// never holds it in the clear. Nothing is built into the app: a key three shipped with would be
    /// shared by everybody and could be traced back to them.
    /// </summary>
    [JsonIgnore]
    public string GiphyKey
    {
        get => Helpers.Secret.Open(GiphyKeySealed);
        set => GiphyKeySealed = Helpers.Secret.Seal(value);
    }

    /// <summary>The sealed key as ui.json keeps it.</summary>
    public string GiphyKeySealed { get; set; } = "";

    /// <summary>A key an older ui.json kept in the open: moved into the sealed field as it is read.</summary>
    [JsonPropertyName("GiphyKey")]   // the name it had in that file
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GiphyKeyInTheOpen { get; set; }

    /// <summary>Blur profile photos, names and numbers (Controls/Redact).</summary>
    public bool DeveloperMode { get; set; }

    /// <summary>The five reactions in the message menu; the first is also the double-click reaction.</summary>
    public string[] QuickReactions
    {
        get => _quick;
        set => _quick = value is { Length: 5 } && value.All(e => !string.IsNullOrWhiteSpace(e)) ? value : _quick;
    }

    private string[] _quick = ["❤️", "👍", "😂", "😮", "😢"];

    /// <summary>Favourite chats (ids), kept on this PC.</summary>
    public HashSet<string> Favourites { get; set; } = [];

    /// <summary>The favourites kept here have been joined with the phone's (from then on the phone's list is the list).</summary>
    public bool FavouritesMerged { get; set; }

    /// <summary>Emoji keyboard: most recent first, exactly as used (skin tone included).</summary>
    public List<string> RecentEmoji { get; set; } = [];

    /// <summary>Emoji keyboard: the skin tone you last picked for each emoji (base emoji -> variant).</summary>
    public Dictionary<string, string> SkinTones { get; set; } = [];

    public static UiSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new();
            var settings = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath)) ?? new();
            // A key written before it was sealed: sealed now, and the file rewritten without it.
            if (settings.GiphyKeyInTheOpen is { Length: > 0 } open)
            {
                settings.GiphyKey = open;
                settings.GiphyKeyInTheOpen = null;
                settings.Save();
            }
            return settings;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(CoreClient.DataDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
