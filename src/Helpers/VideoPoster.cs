using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace WhatsAppNative.Helpers;

/// <summary>
/// What a downloaded video shows while it is still a picture in the chat, when its sender gave
/// no preview: a frame of the file itself, as Windows' thumbnail for it. Most videos arrive with
/// nothing to show — the tile is an empty card with a play button on it — so a video opened from
/// an album looked like it came out of nowhere, with no picture in its cell to compare it to.
/// </summary>
public static class VideoPoster
{
    /// <summary>Wide enough for a tile at its size on a high-density screen: it is only a preview.</summary>
    private const int Width = 480;

    /// <summary>Posters by file path; a null is a file Windows had no frame for (asked for once).</summary>
    private static readonly Dictionary<string, ImageSource?> Made = [];

    /// <summary>Posters being made: the same file asked for twice waits on the one that's coming.</summary>
    private static readonly Dictionary<string, Task<ImageSource?>> Pending = [];

    /// <summary>The poster of a file, when it has been made already — a tile can ask without waiting.</summary>
    public static ImageSource? Cached(string path) => Made.GetValueOrDefault(path);

    /// <summary>The file's poster, made once. Null when Windows has no thumbnail for it.</summary>
    public static Task<ImageSource?> GetAsync(string path)
    {
        if (Made.TryGetValue(path, out var kept)) return Task.FromResult(kept);
        if (Pending.TryGetValue(path, out var going)) return going;
        var poster = MakeAsync(path);
        Pending[path] = poster;
        return poster;
    }

    private static async Task<ImageSource?> MakeAsync(string path)
    {
        ImageSource? made = null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.GetThumbnailAsync(ThumbnailMode.VideosView, Width);
            if (stream is { Size: > 0 })
            {
                stream.Seek(0);
                var image = new BitmapImage();
                await image.SetSourceAsync(stream);
                made = image;
            }
        }
        catch (Exception e)
        {
            // A file Windows can't read (no decoder for its codec, cut short): the tile keeps its
            // play button, which is all it had before any of this.
            AppLog.Write($"no poster from {path}", e);
        }
        Pending.Remove(path);
        Made[path] = made;
        return made;
    }
}
