using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace WhatsAppNative.Helpers;

/// <summary>
/// What a downloaded video shows while it is still a picture in the chat, when its sender gave no
/// preview: the frame it starts on, taken from the file itself. Most videos arrive with nothing to
/// show — the cell is an empty card with a play button on it — so a video opened from an album came
/// out of nowhere, with no picture in its cell to have come from. This is also the picture that
/// flies between its cell and the viewer (MainWindow.Video.cs), which is why it carries the shape of
/// the video with it: the box the video opens into is built from that, before the player has opened.
/// </summary>
public static class VideoPoster
{
    /// <summary>A video's standing picture, and the shape of the video it was taken from.</summary>
    public readonly record struct Still(ImageSource Picture, int Width, int Height, double Aspect);

    /// <summary>480 px on the long side: plenty for a cell, and for the flight at its start.</summary>
    private const int Width = 480;

    /// <summary>Stills by file path; a null is a file Windows had no frame for (asked for once).</summary>
    private static readonly Dictionary<string, Still?> Made = [];

    /// <summary>Stills being made: the same file asked for twice waits on the one that's coming.</summary>
    private static readonly Dictionary<string, Task<Still?>> Pending = [];

    /// <summary>The still of a file, when it has been made already — a cell can ask without waiting.</summary>
    public static Still? Cached(string path) => Made.GetValueOrDefault(path);

    /// <summary>The file's still, made once. Null when Windows can't read the video.</summary>
    public static Task<Still?> GetAsync(string path)
    {
        Helpers.NativeAudit.Hit("videoposter.getasync");
        if (Made.TryGetValue(path, out var kept)) return Task.FromResult(kept);
        if (Pending.TryGetValue(path, out var going)) return going;
        var still = MakeAsync(path);
        Pending[path] = still;
        return still;
    }

    private static async Task<Still?> MakeAsync(string path)
    {
        Still? made = null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var (width, height) = await ShapeAsync(file);
            if (width > 0 && height > 0 && await PictureAsync(file, width, height) is { } picture)
                made = new Still(picture.Image, width, height, picture.Aspect);
        }
        catch (Exception e)
        {
            // A file Windows can't read (no decoder for its codec, cut short): the cell keeps its
            // play button, which is all it had before any of this.
            AppLog.Write($"no still from {path}", e);
        }
        Pending.Remove(path);
        Made[path] = made;
        return made;
    }

    /// <summary>The video's own shape, as recorded (a turned video is stored the other way round).</summary>
    private static async Task<(int Width, int Height)> ShapeAsync(StorageFile file)
    {
        var properties = await file.Properties.GetVideoPropertiesAsync();
        var (width, height) = ((int)properties.Width, (int)properties.Height);
        return properties.Orientation is VideoOrientation.Rotate90 or VideoOrientation.Rotate270
            ? (height, width)
            : (width, height);
    }

    /// <summary>
    /// The picture, and the proportions it came out in — the flight crops with them, and Windows'
    /// own thumbnail (the fallback) boxes a frame to a shape of its choosing, not the video's.
    /// </summary>
    private static async Task<(ImageSource Image, double Aspect)?> PictureAsync(StorageFile file, int width, int height)
    {
        var stream = await FirstFrameAsync(file, width, height) ?? await ShellThumbAsync(file);
        if (stream is null) return null;
        using (stream)
        {
            if (stream.Size == 0) return null;
            var decoded = await BitmapDecoder.CreateAsync(stream);   // the header: no pixels decoded
            var aspect = decoded.PixelHeight > 0 ? (double)decoded.PixelWidth / decoded.PixelHeight : 0;
            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            return (image, aspect);
        }
    }

    /// <summary>
    /// The frame the video starts on, in the video's own proportions: the picture in the cell and
    /// the video in the viewer are then the same picture, at the same shape, at the moment one
    /// becomes the other — nothing to snap at either end of the flight.
    /// </summary>
    private static async Task<IRandomAccessStreamWithContentType?> FirstFrameAsync(StorageFile file, int width, int height)
    {
        try
        {
            var composition = new MediaComposition();
            composition.Clips.Add(await MediaClip.CreateFromFileAsync(file));
            var scale = (double)Width / Math.Max(width, height);
            var (w, h) = (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
            return await composition.GetThumbnailAsync(TimeSpan.Zero, w, h, VideoFramePrecision.NearestFrame);
        }
        catch (Exception e)
        {
            AppLog.Write($"no first frame from {file.Path}", e);
            return null;
        }
    }

    /// <summary>Windows' thumbnail for the file: a frame of its own, for a video it won't decode otherwise.</summary>
    private static async Task<IRandomAccessStreamWithContentType?> ShellThumbAsync(StorageFile file)
    {
        try
        {
            return await file.GetThumbnailAsync(ThumbnailMode.VideosView, Width);
        }
        catch (Exception e)
        {
            AppLog.Write($"no thumbnail from {file.Path}", e);
            return null;
        }
    }
}
