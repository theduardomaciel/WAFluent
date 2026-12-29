using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Graphics.Imaging;
using WhatsAppNative.Helpers;

namespace WhatsAppNative.Services;

/// <summary>
/// GIF search for the sticker panel, through GIPHY (Tenor's public API closed in June 2026).
/// A key comes from wherever it is found first: ui.json (Settings), a giphy.key you put in
/// %LOCALAPPDATA%\WAFluent or next to the app, and — for now — one built in from src\giphy.key.
/// That last one is due to go: one key in every copy is a shared identifier, it travels in the
/// request URL, and every copy's requests count against the same allowance. It stays only until
/// there is a way to give the key to the app without shipping it, and is written down here and in
/// WhatsAppNative.csproj so it is looked at again. A picked GIF is fetched as MP4, the way WhatsApp
/// sends GIFs, with a small JPEG preview for the chat bubble. Results are cached briefly.
/// </summary>
public static class Giphy
{
    /// <summary>A search result: an animated preview for the grid, an MP4 to send.</summary>
    public sealed record Gif(string Id, string Title, string Preview, string Mp4, string Still, int Width, int Height);

    /// <summary>The key was refused (wrong, or revoked).</summary>
    public sealed class KeyRefusedException() : Exception("GIF search isn't available right now.");

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>
    /// The key built into this copy of the app (empty when built without src\giphy.key). Shipping one
    /// is the thing to undo: see the class comment above.
    /// </summary>
    public static readonly string BuiltInKey = ReadBuiltInKey();

    private static readonly Dictionary<string, (DateTime At, IReadOnlyList<Gif> Gifs)> Cache = [];
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(15);

    private static string ReadBuiltInKey()
    {
        using var stream = typeof(Giphy).Assembly.GetManifestResourceStream("giphy.key");
        return stream is null ? "" : new StreamReader(stream).ReadToEnd().Trim();
    }

    /// <summary>
    /// The key to use when you have not set one: a giphy.key file (the data folder first, then next to
    /// the app) holding the key on one line, read each time so dropping the file in works without a
    /// restart; failing that, the built-in one.
    /// </summary>
    public static string Key()
    {
        foreach (var path in new[] { Path.Combine(CoreClient.DataDirectory, "giphy.key"), Path.Combine(AppContext.BaseDirectory, "giphy.key") })
        {
            try
            {
                if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } key) return key;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return BuiltInKey;
    }

    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAFluent", "gifs");

    /// <summary>Trending GIFs (empty query) or the ones matching <paramref name="query"/>.</summary>
    public static async Task<IReadOnlyList<Gif>> SearchAsync(string key, string query, CancellationToken cancel)
    {
        var cacheKey = query.Trim().ToLowerInvariant();
        if (Cache.TryGetValue(cacheKey, out var hit) && DateTime.UtcNow - hit.At < CacheFor) return hit.Gifs;
        var url = string.IsNullOrWhiteSpace(query)
            ? $"https://api.giphy.com/v1/gifs/trending?api_key={Uri.EscapeDataString(key)}&limit=30&rating=pg-13"
            : $"https://api.giphy.com/v1/gifs/search?api_key={Uri.EscapeDataString(key)}&q={Uri.EscapeDataString(query.Trim())}&limit=30&rating=pg-13";
        using var response = await Http.GetAsync(url, cancel);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new KeyRefusedException();
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancel));
        var gifs = new List<Gif>();
        foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
        {
            if (!item.TryGetProperty("images", out var images)) continue;
            var preview = Str(images, "fixed_width_small", "url") ?? Str(images, "fixed_width", "url");
            var mp4Rendition = Str(images, "original", "mp4") is null ? "fixed_width" : "original";
            var mp4 = Str(images, mp4Rendition, "mp4");
            var still = Str(images, "fixed_width_still", "url") ?? Str(images, "original_still", "url");
            if (preview is null || mp4 is null || still is null) continue;
            gifs.Add(new Gif(
                item.GetProperty("id").GetString() ?? "",
                item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                preview, mp4, still,
                Int(images, mp4Rendition, "width"), Int(images, mp4Rendition, "height")));
        }
        Cache[cacheKey] = (DateTime.UtcNow, gifs);
        return gifs;
    }

    private const long MaxMp4Bytes = 64L * 1024 * 1024;
    private const long MaxStillBytes = 16L * 1024 * 1024;

    /// <summary>Streams one response to a unique temporary file, then atomically replaces the destination.</summary>
    private static async Task DownloadFileAsync(string url, string destination, long limit, CancellationToken cancel)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(cancel);
            await using (var output = File.Create(temporary))
            {
                var buffer = new byte[80 * 1024];
                long total = 0;
                while (await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancel) is { } read && read > 0)
                {
                    total += read;
                    if (total > limit) throw new InvalidDataException($"{url} exceeds the {limit}-byte download limit");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                }
            }
            cancel.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            DeleteCached(temporary);
        }
    }

    /// <summary>Downloads and inspects the MP4, then makes its JPEG preview (both kept for resending).</summary>
    public static async Task<(string Mp4, string? Thumb, int Width, int Height, int Seconds)> DownloadAsync(
        Gif gif, CancellationToken cancel = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(Http.Timeout);
        var token = timeout.Token;
        Directory.CreateDirectory(Root);
        var safe = string.Concat(gif.Id.Where(char.IsLetterOrDigit));
        var mp4 = Path.Combine(Root, safe + ".mp4");
        var thumb = Path.Combine(Root, safe + ".jpg");
        // Cache hits are untrusted too: a partial or wrong-rendition file must never be sent with
        // the search result's dimensions. Invalid MP4s are replaced and inspected again; a failed
        // replacement throws rather than falling back to the rejected path.
        var info = Mp4Parser.Parse(mp4);
        if (!ValidMp4(info))
        {
            DeleteCached(mp4);
            DeleteCached(thumb);
            await DownloadFileAsync(gif.Mp4, mp4, MaxMp4Bytes, token);
            info = Mp4Parser.Parse(mp4);
        }
        if (!ValidMp4(info))
        {
            DeleteCached(mp4);
            DeleteCached(thumb);
            throw new InvalidDataException($"GIPHY MP4 failed inspection: {info.Error ?? info.ContainerMime}");
        }
        var seconds = info.Seconds > 0 ? (int)Math.Round(info.Seconds) : 0;
        if (File.Exists(thumb) && !await ValidJpegAsync(thumb, token))
        {
            var removed = DeleteCached(thumb);
            if (!removed && File.Exists(thumb))
                return (mp4, null, info.Width, info.Height, seconds);   // never return a rejected thumbnail
        }
        if (!File.Exists(thumb))
        {
            var still = Path.Combine(Root, safe + "." + Guid.NewGuid().ToString("N") + ".still");
            try
            {
                await DownloadFileAsync(gif.Still, still, MaxStillBytes, token);
                await Jpeg(still, thumb, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return (mp4, null, info.Width, info.Height, seconds);   // the phone can fill in the preview
            }
            finally
            {
                DeleteCached(still);
            }
        }
        var thumbReady = File.Exists(thumb) && await ValidJpegAsync(thumb, token);
        return (mp4, thumbReady ? thumb : null, info.Width, info.Height, seconds);
    }

    private static async Task<bool> ValidJpegAsync(string path, CancellationToken cancel)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            using var input = File.OpenRead(path).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(input);
            cancel.ThrowIfCancellationRequested();
            return decoder.PixelWidth > 0 && decoder.PixelHeight > 0 && decoder.FrameCount > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool ValidMp4(Mp4Info info)
    {
        if (info.Error is not null || info.ContainerMime != "video/mp4" || info.VideoTracks.Count != 1
            || info.Width <= 0 || info.Height <= 0) return false;
        var track = info.VideoTracks[0];
        return !track.Encrypted && track.Codec == Mp4Codec.Avc && track.SingleAvcSampleEntry && track.SampleEntryCount == 1;
    }

    private static bool DeleteCached(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception e)
        {
            AppLog.Write($"could not remove GIPHY cache file {path}", e);
            return false;
        }
    }

    /// <summary>The first frame of a still (GIF) as a JPEG of at most 100 px, like WhatsApp's previews.</summary>
    private static async Task Jpeg(string image, string file, CancellationToken cancel)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            cancel.ThrowIfCancellationRequested();
            using var input = File.OpenRead(image).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(input);
            var scale = Math.Min(1, 100.0 / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale),
                ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale),
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform,
                                                         ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            using (var output = File.Create(temporary).AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform.ScaledWidth, transform.ScaledHeight, 96, 96, pixels.DetachPixelData());
                await encoder.FlushAsync().AsTask(cancel);
            }
            cancel.ThrowIfCancellationRequested();
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            DeleteCached(temporary);
        }
    }

    private static string? Str(JsonElement images, string rendition, string field) =>
        images.TryGetProperty(rendition, out var r) && r.TryGetProperty(field, out var v) && v.GetString() is { Length: > 0 } s ? s : null;

    private static int Int(JsonElement images, string rendition, string field) =>
        images.TryGetProperty(rendition, out var r) && r.TryGetProperty(field, out var v) && int.TryParse(v.GetString(), out var n) ? n : 0;
}
