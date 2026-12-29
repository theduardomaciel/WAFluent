using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Photos and videos are made smaller before sending, as WhatsApp does: standard quality
/// (the default) or HD. Media no bigger than standard goes as it is, and can't be sent "HD"
/// (there's nothing more to keep), like on the phone. Results are kept under
/// %LOCALAPPDATA%\WAFluent\media\sent so the sent bubble keeps showing them.
/// </summary>
public static class MediaCompression
{
    /// <summary>Longest side of a photo: standard / HD.</summary>
    public const int PhotoSd = 1600, PhotoHd = 4096;
    /// <summary>Shortest side of a video: standard (480p) / HD (720p).</summary>
    public const int VideoSd = 480, VideoHd = 720;

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAFluent", "media", "sent");

    /// <summary>Whether HD would keep more than standard (the photo or video is bigger than SD).</summary>
    public static bool SupportsHd(string kind, int width, int height) => kind switch
    {
        "image" => Math.Max(width, height) > PhotoSd,
        "video" => Math.Min(width, height) > VideoSd,
        _ => false,
    };

    /// <summary>A JPEG no bigger than the quality's limit (quality 80 SD, 92 HD); transparency on white.</summary>
    public static async Task<(string Path, int Width, int Height)> PhotoAsync(string path, bool hd, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var file = await StorageFile.GetFileFromPathAsync(path);
        Helpers.NativeAudit.Hit("mediacompression.stream");
        using var input = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(input);
        cancel.ThrowIfCancellationRequested();
        int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;
        var limit = hd ? PhotoHd : PhotoSd;
        var scale = Math.Min(1.0, (double)limit / Math.Max(width, height));
        var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
        // The transform scales before orienting: give it the stored (unrotated) size.
        var rotated = decoder.OrientedPixelWidth != decoder.PixelWidth;
        transform.ScaledWidth = (uint)Math.Max(1, Math.Round((rotated ? height : width) * scale));
        transform.ScaledHeight = (uint)Math.Max(1, Math.Round((rotated ? width : height) * scale));
        // The bitmap reports its real size after scaling and turning (EXIF orientation).
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                                                                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        cancel.ThrowIfCancellationRequested();
        var outWidth = (uint)bitmap.PixelWidth;
        var outHeight = (uint)bitmap.PixelHeight;
        var pixels = new byte[outWidth * outHeight * 4];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        for (var i = 0; i < pixels.Length; i += 4)   // premultiplied over white
        {
            if ((i & 0x3FFFF) == 0) cancel.ThrowIfCancellationRequested();
            var alpha = pixels[i + 3];
            if (alpha == 255) continue;
            var white = (byte)(255 - alpha);
            pixels[i] += white;
            pixels[i + 1] += white;
            pixels[i + 2] += white;
            pixels[i + 3] = 255;
        }

        Directory.CreateDirectory(Folder);
        var output = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            using (var stream = File.Create(output).AsRandomAccessStream())
            {
                var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(hd ? 0.92f : 0.8f, Windows.Foundation.PropertyType.Single) };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, options);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, outWidth, outHeight, 96, 96, pixels);
                await encoder.FlushAsync().AsTask(cancel);
            }
            cancel.ThrowIfCancellationRequested();
            return (output, (int)outWidth, (int)outHeight);
        }
        catch
        {
            DeleteOutput(output);
            throw;
        }
    }

    /// <summary>
    /// Prepares an outgoing video from its actual container and track metadata. Only a verified
    /// small, single-track, faststart H.264 file passes through; everything else is transcoded or
    /// fails explicitly. The returned metadata describes the output bytes, never the input path's
    /// extension or the dimensions the encoder was asked to use.
    /// </summary>
    public static async Task<MediaPreparationResult> VideoAsync(
        string path, int width, int height, int seconds, bool hd, bool requireMp4, CancellationToken cancel)
    {
        var decision = MediaDecision.Decide(path, width, height, seconds, hd, requireMp4);
        if (decision.Action == MediaPreparationAction.Fail) return PreparationFailed(decision.Reason);
        if (decision.Action == MediaPreparationAction.Passthrough)
            return new(MediaPreparationOutcome.Passthrough, path, decision.Mime,
                decision.Width, decision.Height, decision.Seconds, decision.Reason);

        Exception? hardwareFailure = null;
        try
        {
            Directory.CreateDirectory(Folder);
            var source = await StorageFile.GetFileFromPathAsync(path);
            var folder = await StorageFolder.GetFolderFromPathAsync(Folder);
            foreach (var hardware in new[] { true, false })
            {
                string? output = null;
                try
                {
                    var destination = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".mp4");
                    output = destination.Path;
                    var profile = MediaEncodingProfile.CreateMp4(hd ? VideoEncodingQuality.HD720p : VideoEncodingQuality.Wvga);
                    profile.Video!.Width = (uint)decision.Width;
                    profile.Video.Height = (uint)decision.Height;
                    profile.Video.Bitrate = hd ? 3_500_000u : 1_500_000u;
                    profile.Audio!.Bitrate = 128_000;
                    var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = hardware };
                    var prepared = await transcoder.PrepareFileTranscodeAsync(source, destination, profile);
                    if (!prepared.CanTranscode)
                        throw new InvalidOperationException($"can't transcode the video: {prepared.FailureReason}");
                    await prepared.TranscodeAsync().AsTask(cancel);
                    var inspected = InspectTranscoded(output, decision.Reason);
                    if (inspected.Outcome == MediaPreparationOutcome.Failed)
                        throw new InvalidDataException(inspected.Reason);
                    return inspected;
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    DeleteOutput(output);
                    throw;
                }
                catch (Exception e)
                {
                    DeleteOutput(output);
                    if (hardware)
                    {
                        hardwareFailure = e;
                        AppLog.Write($"video {path}: the hardware encoder refused ({decision.Width}x{decision.Height}), trying Windows' own", e);
                        continue;
                    }
                    var reason = $"transcode failed ({e.Message})";
                    if (hardwareFailure is not null) reason += $"; hardware encoder also failed ({hardwareFailure.Message})";
                    return PreparationFailed(reason);
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            return PreparationFailed($"could not prepare the video: {e.Message}");
        }
        return PreparationFailed("no video encoder was available");
    }

    /// <summary>Checks the bytes a transcoder actually wrote before they can be sent.</summary>
    private static MediaPreparationResult InspectTranscoded(string path, string reason)
    {
        var info = Mp4Parser.Parse(path);
        if (info.Error is not null) return PreparationFailed($"transcoded output is not a readable MP4 ({info.Error})");
        if (info.ContainerMime != "video/mp4") return PreparationFailed($"transcoded output has container '{info.ContainerMime}', not video/mp4");
        if (info.VideoTracks.Count != 1) return PreparationFailed($"transcoded output has {info.VideoTracks.Count} video tracks, expected one");
        var track = info.VideoTracks[0];
        if (track.Encrypted || track.Codec != Mp4Codec.Avc || !track.SingleAvcSampleEntry || track.SampleEntryCount != 1)
            return PreparationFailed($"transcoded output is {track.Codec} ({track.SampleEntry}) with {track.SampleEntryCount} sample entries, not one verified unencrypted H.264 description");
        if (info.Width <= 0 || info.Height <= 0) return PreparationFailed($"transcoded output has unusable dimensions {info.Width}x{info.Height}");
        var seconds = info.Seconds > 0 ? (int)Math.Round(info.Seconds) : 0;
        var duration = info.Seconds > 0 ? "" : "; the output container reports no duration";
        return new(MediaPreparationOutcome.Transcoded, path, "video/mp4", info.Width, info.Height, seconds,
            $"{reason}; verified transcoded H.264 MP4 at {info.Width}x{info.Height}{duration}");
    }

    private static MediaPreparationResult PreparationFailed(string reason) =>
        new(MediaPreparationOutcome.Failed, "", "", 0, 0, 0, reason);

    private static void DeleteOutput(string? path)
    {
        if (path is null) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception e)
        {
            AppLog.Write($"could not delete failed transcode {path}", e);
        }
    }

    /// <summary>Deletes only an app-generated preparation output, never the picked source file.</summary>
    public static void DeletePreparedOutput(string? path, string sourcePath)
    {
        if (path is null || string.Equals(path, sourcePath, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var folder = Path.GetFullPath(Folder) + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) DeleteOutput(fullPath);
        }
        catch (Exception e)
        {
            AppLog.Write($"could not inspect prepared output path {path}", e);
        }
    }

    /// <summary>What a file really is, from its bytes: "gif", "webp", "mp4" (and MOV), or "".</summary>
    public static string Sniff(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[12];
            var read = stream.Read(head, 0, head.Length);
            if (read >= 6 && head[0] == 'G' && head[1] == 'I' && head[2] == 'F') return "gif";
            if (read >= 12 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
                && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P') return "webp";
            if (read >= 8 && head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p') return "mp4";
            // QuickTime can omit ftyp and put moov after a large mdat. The bounded whole-file
            // parser recognizes that container without mistaking payload fourccs for boxes.
            if (Mp4Parser.Parse(path).LooksLikeMp4) return "mp4";
        }
        catch (Exception)
        {
        }
        return "";
    }

    /// <summary>
    /// A GIF as WhatsApp sends one: a short silent H.264 MP4 (the chat loops it). Frames are
    /// put together the way a GIF viewer does (offsets, transparency, clearing), on white.
    /// Returns the inspected MP4 outcome, including its actual size, MIME and length.
    /// </summary>
    /// <returns>Null when it has one frame (a still picture: send it as a photo).</returns>
    public static async Task<MediaPreparationResult?> GifAsync(string path, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var file = await StorageFile.GetFileFromPathAsync(path);
        Helpers.NativeAudit.Hit("mediacompression.stream");
        using var input = await file.OpenReadAsync();
        // Whatever the file really is (GIF, animated WebP...): Windows picks the decoder.
        var decoder = await BitmapDecoder.CreateAsync(input);
        cancel.ThrowIfCancellationRequested();
        if (decoder.FrameCount < 2) return null;
        int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
        try
        {
            var screen = await decoder.BitmapContainerProperties.GetPropertiesAsync((string[])["/logscrdesc/Width", "/logscrdesc/Height"]);
            if (screen.TryGetValue("/logscrdesc/Width", out var w) && screen.TryGetValue("/logscrdesc/Height", out var h))
                (width, height) = (Convert.ToInt32(w.Value), Convert.ToInt32(h.Value));
        }
        catch (Exception) { /* no screen size: the first frame's */ }
        // Tiny GIFs are scaled up (whole pixels, so they stay crisp) to at least 240 px on the
        // short side: encoders refuse very small frames, and they'd be a speck in the chat.
        var factor = Math.Max(1, (int)Math.Ceiling(240.0 / Math.Max(1, Math.Min(width, height))));
        while (factor > 1 && Math.Max(width, height) * factor > 1280) factor--;
        // H.264 wants even sizes; the extra row/column stays white.
        int scaledWidth = width * factor, scaledHeight = height * factor;
        int outWidth = scaledWidth + scaledWidth % 2, outHeight = scaledHeight + scaledHeight % 2;

        var canvas = new byte[width * height * 4];
        var frames = new List<(byte[] Pixels, TimeSpan Duration)>();
        for (uint i = 0; i < decoder.FrameCount; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var frame = await decoder.GetFrameAsync(i);
            int left = 0, top = 0, delay = 10, disposal = 0;
            try
            {
                var props = await frame.BitmapProperties.GetPropertiesAsync((string[])["/imgdesc/Left", "/imgdesc/Top", "/grctlext/Delay", "/grctlext/Disposal"]);
                if (props.TryGetValue("/imgdesc/Left", out var l)) left = Convert.ToInt32(l.Value);
                if (props.TryGetValue("/imgdesc/Top", out var t)) top = Convert.ToInt32(t.Value);
                if (props.TryGetValue("/grctlext/Delay", out var d)) delay = Convert.ToInt32(d.Value);
                if (props.TryGetValue("/grctlext/Disposal", out var x)) disposal = Convert.ToInt32(x.Value);
            }
            catch (Exception) { }
            if (delay < 2) delay = 10;   // browsers show "0" and "1" as 100 ms too

            var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                                                     ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var pixels = data.DetachPixelData();
            int fw = (int)frame.PixelWidth, fh = (int)frame.PixelHeight;
            var before = disposal == 3 ? (byte[])canvas.Clone() : null;
            for (var y = 0; y < fh; y++)
            {
                var cy = top + y;
                if (cy < 0 || cy >= height) continue;
                for (var x = 0; x < fw; x++)
                {
                    var cx = left + x;
                    if (cx < 0 || cx >= width) continue;
                    var src = (y * fw + x) * 4;
                    if (pixels[src + 3] < 128) continue;   // GIF transparency is on/off
                    var dst = (cy * width + cx) * 4;
                    canvas[dst] = pixels[src];
                    canvas[dst + 1] = pixels[src + 1];
                    canvas[dst + 2] = pixels[src + 2];
                    canvas[dst + 3] = 255;
                }
            }

            // The shown frame: the canvas on white, padded to even size, bottom row first
            // (uncompressed RGB frames are read bottom-up by the encoder).
            var shown = new byte[outWidth * outHeight * 4];
            Array.Fill(shown, (byte)255);
            for (var y = 0; y < scaledHeight; y++)
            {
                var row = ((outHeight - 1 - y) * outWidth) * 4;
                var srcRow = (y / factor) * width;
                for (var x = 0; x < scaledWidth; x++)
                {
                    var src = (srcRow + x / factor) * 4;
                    if (canvas[src + 3] == 0) continue;
                    var dst = row + x * 4;
                    shown[dst] = canvas[src];
                    shown[dst + 1] = canvas[src + 1];
                    shown[dst + 2] = canvas[src + 2];
                }
            }
            frames.Add((shown, TimeSpan.FromMilliseconds(delay * 10)));

            if (disposal == 2)   // clear this frame's area
            {
                int x0 = Math.Max(0, left), x1 = Math.Min(width, left + fw);
                if (x1 > x0)
                    for (var y = Math.Max(0, top); y < Math.Min(height, top + fh); y++)
                        Array.Clear(canvas, (y * width + x0) * 4, (x1 - x0) * 4);
            }
            else if (before is not null)
            {
                canvas = before;
            }
        }
        if (frames.Count == 0) throw new InvalidOperationException("no frames");
        // Very short GIFs play at least a second, repeated, so every player shows them.
        var total = frames.Aggregate(TimeSpan.Zero, (a, f) => a + f.Duration);
        var loops = Math.Max(1, (int)Math.Ceiling(1.0 / Math.Max(0.05, total.TotalSeconds)));
        var sequence = Enumerable.Repeat(frames, loops).SelectMany(f => f).ToList();

        Windows.Media.Core.MediaStreamSource NewSource() => new(new Windows.Media.Core.VideoStreamDescriptor(
            VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)outWidth, (uint)outHeight))) { BufferTime = TimeSpan.Zero };
        var source = NewSource();
        var index = 0;
        var at = TimeSpan.Zero;
        void Rewind() => (index, at) = (0, TimeSpan.Zero);
        void Feed(Windows.Media.Core.MediaStreamSource sender, Windows.Media.Core.MediaStreamSourceSampleRequestedEventArgs args)
        {
            if (index >= sequence.Count)
            {
                args.Request.Sample = null;   // end of stream
                return;
            }
            var (pixels, duration) = sequence[index++];
            var sample = Windows.Media.Core.MediaStreamSample.CreateFromBuffer(pixels.AsBuffer(), at);
            sample.Duration = duration;
            sample.KeyFrame = index == 1;
            at += duration;
            args.Request.Sample = sample;
        }
        source.SampleRequested += Feed;
        Windows.Media.Core.MediaStreamSource Recreate()
        {
            var fresh = NewSource();
            fresh.SampleRequested += Feed;
            return fresh;
        }

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Vga);
        profile.Audio = null;
        profile.Video!.Width = (uint)outWidth;
        profile.Video.Height = (uint)outHeight;
        profile.Video.Bitrate = 1_200_000;
        profile.Video.FrameRate.Numerator = 30;
        profile.Video.FrameRate.Denominator = 1;

        Directory.CreateDirectory(Folder);
        Exception? hardwareFailure = null;
        // The graphics card's encoder first; Windows' own if that one refuses. Each attempt gets
        // its own file and is inspected before it can succeed or be replaced by the next attempt.
        foreach (var hardware in new[] { true, false })
        {
            var output = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                cancel.ThrowIfCancellationRequested();
                Rewind();
                var frameSource = hardware ? source : Recreate();
                using (var stream = File.Create(output).AsRandomAccessStream())
                {
                    var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = hardware };
                    var prepared = await transcoder.PrepareMediaStreamSourceTranscodeAsync(frameSource, stream, profile);
                    if (!prepared.CanTranscode) throw new InvalidOperationException($"can't encode the GIF: {prepared.FailureReason}");
                    await prepared.TranscodeAsync().AsTask(cancel);
                }
                cancel.ThrowIfCancellationRequested();
                var inspected = InspectTranscoded(output, $"GIF {path} transcoded to H.264 MP4");
                if (inspected.Outcome == MediaPreparationOutcome.Failed)
                    throw new InvalidDataException(inspected.Reason);
                return inspected;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                DeleteOutput(output);
                throw;
            }
            catch (Exception e)
            {
                DeleteOutput(output);
                if (hardware)
                {
                    hardwareFailure = e;
                    Helpers.AppLog.Write($"GIF {path}: the hardware encoder refused ({outWidth}x{outHeight}), trying Windows' own", e);
                    continue;
                }
                var reason = $"GIF transcode failed ({e.Message})";
                if (hardwareFailure is not null) reason += $"; hardware encoder also failed ({hardwareFailure.Message})";
                return PreparationFailed(reason);
            }
        }
        return PreparationFailed("no GIF encoder was available");
    }
}
