using Windows.Media.Core;
using Windows.Media.Playback;

namespace WhatsAppNative.Helpers;

/// <summary>
/// A video's player, opened before it is asked for. Opening one takes about half a second even for
/// a small file already on this PC (measured on a 1.2 MB clip: 450–500 ms from any kind of source —
/// a path, a file, or the bytes already in memory — against 30 ms to start it once open), which is
/// longer than the flight out of the cell, so the first frame used to arrive after the picture had
/// landed. Pointing at a cell gives the player that head start; the viewer takes it over from there.
/// </summary>
public static class VideoPreload
{
    /// <summary>The pointer has to rest on a cell this long before its video is opened: sweeping
    /// across an album would otherwise open and drop a player per cell.</summary>
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(120);

    private static MediaPlayer? _player;
    private static string? _path;
    private static volatile bool _opened;
    private static int _asked;

    /// <summary>Opens a player for a file in the background, replacing whatever was warmed before.</summary>
    public static async Task WarmAsync(string path)
    {
        if (path == _path && _player is not null) return;
        var asked = ++_asked;
        await Task.Delay(Rest);
        if (asked != _asked) return;   // the pointer moved on to another cell (or off them all)
        Drop();
        _path = path;
        _opened = false;
        try
        {
            var player = new MediaPlayer { AutoPlay = false, IsMuted = true };
            player.MediaOpened += (_, _) => _opened = true;
            player.MediaFailed += (_, _) => _opened = false;
            player.Source = MediaSource.CreateFromUri(new Uri(path));
            _player = player;
        }
        catch (Exception e)
        {
            AppLog.Write($"no warm-up for {path}", e);
        }
    }

    /// <summary>
    /// The warmed player for a file, if that is what was warmed: it is the caller's from here, and
    /// <paramref name="opened"/> says whether it already has a frame (a player that has opened says
    /// so now; the MediaOpened it already raised will not come again).
    /// </summary>
    public static MediaPlayer? Take(string path, out bool opened)
    {
        opened = false;
        if (_player is null || _path != path) return null;
        var player = _player;
        opened = _opened;
        _player = null;
        _path = null;
        _opened = false;
        return player;
    }

    /// <summary>Lets go of the warmed player (the window is closing, or another file is wanted).</summary>
    public static void Drop()
    {
        _player?.Dispose();
        _player = null;
        _path = null;
        _opened = false;
    }
}
