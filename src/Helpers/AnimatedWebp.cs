using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Animated stickers are animated WebP. Windows decodes their frames but hands each one back on
/// its own — a sub-rectangle of the canvas, not blended onto the last — so the picture is put
/// together here: every frame is drawn onto one canvas following what the file asks for
/// (blend or replace, and clear what the frame disposed of), and the canvas is what the Image
/// shows. A few stickers animate at once (<see cref="Max"/>); the rest keep their first frame,
/// so a chat full of them doesn't spend the window's time on stickers scrolled past.
/// Losing the place is not losing the want: a sticker that makes room for a newer ask is paused
/// (back to its still) and takes a free place again on its own, so none stays frozen on a
/// random frame because somebody else wanted to play.
/// </summary>
public static class AnimatedWebp
{
    /// <summary>How many stickers may animate at the same time; the others show their first frame.</summary>
    public const int Max = 6;

    /// <summary>Failures (setting up or decoding a frame) before a sticker is left as a still.</summary>
    private const int MaxErrors = 3;

    /// <summary>A frame decode taking this long counts as hung: its place is taken back.</summary>
    private static readonly TimeSpan WatchdogAfter = TimeSpan.FromSeconds(5);

    /// <summary>A paused sticker whose Image left the tree without a word is dropped after this.</summary>
    private static readonly TimeSpan GhostGrace = TimeSpan.FromSeconds(3);

    /// <summary>Wait before retrying a failure: half a second, then a second, then give up.</summary>
    private static int Backoff(int errors) => 500 * (1 << (errors - 1));

    /// <summary>A frame's place on the canvas, its time, and how it goes on top of the last one.</summary>
    private sealed record Frame(int X, int Y, int Width, int Height, int Delay, bool Blend, bool Clear);

    private sealed class Animation
    {
        public int Width, Height;
        public Frame[] Frames = [];
    }

    private sealed class Player
    {
        public required Image Target;
        public required string Path;
        public required Animation Animation;
        public required BitmapDecoder Decoder;
        public required IRandomAccessStream Stream;
        public required byte[] Canvas;   // premultiplied BGRA, the size of the canvas
        public required WriteableBitmap Picture;   // what the Image shows, written into each frame
        public required byte[] Output;             // the canvas sampled down to it
        public ImageSource? Still;                 // what the Image showed before the frames took over
        public required Slot Slot;
        public int Generation;                     // the load this player belongs to
        public int Scale = 1;                      // canvas pixels per pixel shown
        public int OutWidth, OutHeight;
        public int Index = -1;           // the frame on the canvas
        public DateTime Created = DateTime.UtcNow;
        public DateTime Due;
        public DateTime LastUsed;        // when a view last asked for it: the eviction order
        public int Errors;               // consecutive failures; a good frame resets them
        public bool Busy;
        public DateTime BusySince;
        public int StepToken;            // bumped by the watchdog and by Stop: in-flight frames go stale
        public bool Stopped;
    }

    /// <summary>
    /// Which sticker an Image is showing now. Loading one takes a few awaits, and a row can be
    /// reused meanwhile: each load remembers the number it started with, and only the newest one
    /// for an Image is allowed to put its frames there. Without that, the sticker a row had
    /// before is the one that lands last, and the bubble shows somebody else's.
    /// </summary>
    private sealed class Slot
    {
        public int Generation;
    }

    /// <summary>
    /// A sticker that wants to play but holds no place right now: it made room for a newer ask,
    /// or it is waiting to retry after a failure. The ticker promotes them when a place frees,
    /// which is what keeps an evicted sticker from staying frozen.
    /// </summary>
    private sealed class PausedWant
    {
        public required WeakReference<Image> Image;
        public required string Path;
        public int Errors;
        public DateTime Since;        // paused at; also the grace clock for images that left the tree
        public DateTime RetryAfter;
    }

    private static readonly List<Player> Playing = [];
    private static readonly List<PausedWant> Paused = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Image, Slot> Slots = new();
    private static DispatcherTimer? _ticker;

    /// <summary>Whether <paramref name="path"/> holds an animation at all (a cheap look at its header).</summary>
    public static bool LooksAnimated(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[Math.Min(8192, (int)Math.Min(stream.Length, 8192))];
            var read = stream.Read(head, 0, head.Length);
            return read > 20 && Magic(head, 0) == "RIFF" && Magic(head, 8) == "WEBP" && Contains(head, read, "ANIM");
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool Contains(byte[] buffer, int length, string tag)
    {
        for (var at = 0; at + 4 <= length; at++)
            if (Magic(buffer, at) == tag) return true;
        return false;
    }

    /// <summary>Starts animating <paramref name="path"/> in <paramref name="image"/>.</summary>
    /// <returns>False when it's a still (or not a WebP, or setting up failed for good).</returns>
    public static async Task<bool> AttachAsync(Image image, string path)
    {
        // An explicit ask from a view replaces whatever this Image was doing or waiting for.
        var slot = Slots.GetOrCreateValue(image);
        slot.Generation++;
        RemovePaused(image);
        StopFor(image);
        return await StartAsync(image, path, slot.Generation, errors: 0);
    }

    /// <summary>
    /// The attach itself, shared by an explicit ask and by the ticker promoting a paused want.
    /// <paramref name="generation"/> is the number the ask started with: only the newest one for
    /// an Image may put its frames there.
    /// </summary>
    private static async Task<bool> StartAsync(Image image, string path, int generation, int errors)
    {
        var slot = Slots.GetOrCreateValue(image);
        IRandomAccessStream? stream = null;
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            var now = DateTime.UtcNow;
            Prune(now);
            var animation = Parse(File.ReadAllBytes(path));
            if (animation is null) return false;
            if (generation != slot.Generation) return false;

            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            if (generation != slot.Generation) return false;
            stream = await file.OpenAsync(Windows.Storage.FileAccessMode.Read);
            if (generation != slot.Generation) { stream.Dispose(); return false; }
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (generation != slot.Generation) { stream.Dispose(); return false; }
            if (decoder.FrameCount < 2) { stream.Dispose(); return false; }
            // However many the file and the codec agree on; one of them may count a frame less.
            if (animation.Frames.Length != (int)decoder.FrameCount) animation.Frames = [.. animation.Frames[..(int)Math.Min(animation.Frames.Length, decoder.FrameCount)]];

            // A sticker is shown at 150-200 px: a 320 px canvas is enough, and the rest is bytes that
            // never reach the screen. The canvas keeps the file's own size for its frame rectangles.
            var scale = Math.Max(1, (int)Math.Ceiling(Math.Max(animation.Width, animation.Height) / 320.0));
            var outWidth = Math.Max(1, animation.Width / scale);
            var outHeight = Math.Max(1, animation.Height / scale);

            // Room is made here, right before the add and with no await in between: two stickers
            // finishing their setup together can't both pass an earlier check and overlap the cap.
            // The sticker being asked for now plays even when the group is full, taking the place
            // of whichever has gone longest without being asked for; refusing instead is how a
            // panel preview and a freshly sent bubble both used to stay still.
            while (Playing.Count >= Max) Evict(DateTime.UtcNow);
            var player = new Player
            {
                Target = image,
                Path = path,
                Animation = animation,
                Stream = stream,
                Decoder = decoder,
                Canvas = new byte[animation.Width * animation.Height * 4],
                Scale = scale,
                OutWidth = outWidth,
                OutHeight = outHeight,
                Output = new byte[outWidth * outHeight * 4],
                Picture = new WriteableBitmap(outWidth, outHeight),
                Still = image.Source,
                Slot = slot,
                Generation = generation,
                Errors = errors,
                LastUsed = now,
            };
            Playing.Add(player);
            stream = null;   // the player owns it now
            (_ticker ??= NewTicker()).Start();
            return await Step(player, 0);   // the first frame at once, rather than an empty tile
        }
        catch (Exception e)
        {
            stream?.Dispose();
            // Superseded while setting up: the newer ask owns this Image, and this one just drops.
            if (generation != slot.Generation) return false;
            // Setting up failed (file gone, decoder refused, ...): log it and try again shortly.
            errors++;
            AppLog.Write($"A sticker failed to start ({errors}/{MaxErrors}): {path}", e);
            if (errors >= MaxErrors) return false;
            var retryAt = DateTime.UtcNow;
            Paused.Add(new PausedWant { Image = new(image), Path = path, Errors = errors, Since = retryAt, RetryAfter = retryAt.AddMilliseconds(Backoff(errors)) });
            (_ticker ??= NewTicker()).Start();   // the ticker promotes paused wants too
            return false;
        }
    }

    /// <summary>Stops <paramref name="image"/>'s animation, if it has one, and drops its want.</summary>
    public static void Detach(Image image)
    {
        Slots.GetOrCreateValue(image).Generation++;   // a load still in flight for it is now stale
        RemovePaused(image);
        StopFor(image);
    }

    /// <summary>Whether <paramref name="image"/> is playing right now.</summary>
    public static bool IsPlaying(Image image) => Playing.Exists(p => ReferenceEquals(p.Target, image));

    private static void StopFor(Image image)
    {
        var player = Playing.Find(p => ReferenceEquals(p.Target, image));
        if (player is not null) Stop(player);
    }

    private static void RemovePaused(Image image)
    {
        for (var i = Paused.Count - 1; i >= 0; i--)
            if (Paused[i].Image.TryGetTarget(out var target) && ReferenceEquals(target, image))
                Paused.RemoveAt(i);
    }

    /// <summary>Makes room: one off the tree first, else the one asked for longest ago.</summary>
    private static void Evict(DateTime now)
    {
        var player = Playing.Find(p => !p.Target.IsLoaded)
            ?? Playing.OrderBy(p => p.LastUsed).FirstOrDefault();
        if (player is null) return;
        Pause(player, now);
    }

    /// <summary>
    /// Stops a player but keeps its want: it goes back to its still and takes a free place on its
    /// own (the ticker promotes paused wants). This is what keeps a sticker that made room for a
    /// newer one from staying frozen on whatever frame it was left on.
    /// </summary>
    private static void Pause(Player player, DateTime now)
    {
        var (target, path, errors) = (player.Target, player.Path, player.Errors);
        Stop(player);
        Paused.Add(new PausedWant { Image = new(target), Path = path, Errors = errors, Since = now, RetryAfter = now });
    }

    /// <summary>Takes a sticker off the ticker and frees its place for another.</summary>
    private static void Stop(Player player)
    {
        Playing.Remove(player);
        player.Stopped = true;
        player.StepToken++;   // an in-flight frame, if any, may no longer present
        player.Stream.Dispose();
        // Back to the still the Image had before the frames took over, so a paused sticker looks
        // like a sticker and not like one frozen mid-animation — unless the Image moved on
        // meanwhile and already shows something else.
        if (player.Still is not null && ReferenceEquals(player.Target.Source, player.Picture))
            player.Target.Source = player.Still;
        if (Playing.Count == 0 && Paused.Count == 0) _ticker?.Stop();
    }

    /// <summary>Leaves a sticker as a still for good (until a view asks again) and logs why.</summary>
    private static void GiveUp(Player player, string why)
    {
        AppLog.Write($"A sticker was left as a still ({why}): {player.Path}");
        RemovePaused(player.Target);
        Stop(player);
    }

    /// <summary>
    /// A row the list has recycled keeps its Image object but leaves the tree, and its unload
    /// isn't always heard: the place it holds would never come back, and once four had leaked no
    /// sticker anywhere would play again (until a restart emptied the list). So the ones whose
    /// Image is no longer in the tree give their place up on their own. They are paused rather
    /// than dropped: when IsLoaded only flapped, the ticker hands the place back within a tick.
    /// </summary>
    private static void Prune(DateTime now)
    {
        foreach (var player in Playing.ToArray())
        {
            // A grace while its first frame is being decoded, before it is in the tree.
            var started = player.Index >= 0 || now - player.Created > TimeSpan.FromSeconds(3);
            if (started && !player.Target.IsLoaded) Pause(player, now);
        }
    }

    private static DispatcherTimer NewTicker()
    {
        // Sticker frames dwell 50-100 ms: a 15 ms wake-up mostly found nothing to do.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) => Tick();
        return timer;
    }

    private static void Tick()
    {
        var now = DateTime.UtcNow;
        Prune(now);

        // A decode that never comes back would hold its place (and its Busy) forever: take the
        // place back and count it as a failure, so the retry policy decides what happens next.
        foreach (var player in Playing.ToArray())
        {
            if (!player.Busy || now - player.BusySince <= WatchdogAfter) continue;
            player.StepToken++;   // whatever the hung frame brings back is stale now
            player.Busy = false;
            player.Errors++;
            AppLog.Write($"A sticker frame hung for over {WatchdogAfter.TotalSeconds:0}s: {player.Path}");
            if (player.Errors >= MaxErrors) GiveUp(player, "its frames hung");
            else player.Due = now.AddMilliseconds(Backoff(player.Errors));
        }

        // Paused stickers take a free place on their own.
        for (var i = Paused.Count - 1; i >= 0; i--)
        {
            var want = Paused[i];
            if (!want.Image.TryGetTarget(out var image)) { Paused.RemoveAt(i); continue; }
            if (!image.IsLoaded)
            {
                // Gone from the tree without a word (a recycled row whose Unloaded wasn't
                // heard): drop it after a grace — a row that comes back re-asks on Loaded.
                if (now - want.Since > GhostGrace) Paused.RemoveAt(i);
                continue;
            }
            if (now < want.RetryAfter || Playing.Count >= Max) continue;
            Paused.RemoveAt(i);
            _ = StartAsync(image, want.Path, Slots.GetOrCreateValue(image).Generation, want.Errors);
        }

        foreach (var player in Playing.ToArray())
        {
            if (player.Busy || now < player.Due) continue;
            _ = Step(player, (player.Index + 1) % player.Animation.Frames.Length);
        }

        if (Playing.Count == 0 && Paused.Count == 0) _ticker?.Stop();
    }

    /// <summary>Puts frame <paramref name="index"/> on the canvas and shows it.</summary>
    private static async Task<bool> Step(Player player, int index)
    {
        var animation = player.Animation;
        var token = ++player.StepToken;
        player.Busy = true;
        player.BusySince = DateTime.UtcNow;
        try
        {
            // What the frame before disposed of goes first: a cleared rectangle is left empty.
            if (player.Index >= 0 && animation.Frames[player.Index].Clear)
            {
                var gone = animation.Frames[player.Index];
                for (var y = 0; y < gone.Height; y++)
                    Array.Clear(player.Canvas, ((gone.Y + y) * animation.Width + gone.X) * 4, gone.Width * 4);
            }

            var frame = await player.Decoder.GetFrameAsync((uint)index);
            if (Stale(player, token)) return false;
            var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                                                     ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            if (Stale(player, token)) return false;
            Composite(player.Canvas, animation.Width, animation.Frames[index], data.DetachPixelData());
            player.Index = index;

            Present(player);
            player.Errors = 0;

            var delay = animation.Frames[index].Delay;
            player.Due = DateTime.UtcNow.AddMilliseconds(delay < 20 ? 100 : delay);
            return true;
        }
        catch (Exception e)
        {
            // Stopped or superseded while decoding: not a failure, just late.
            if (Stale(player, token)) return false;
            // A bad frame is retried in place — the index doesn't advance, so the same frame is
            // attempted again after a backoff; a file that keeps failing is left as a still.
            player.Errors++;
            AppLog.Write($"A sticker frame failed ({player.Errors}/{MaxErrors}): {player.Path}", e);
            if (player.Errors >= MaxErrors) GiveUp(player, "too many bad frames");
            else player.Due = DateTime.UtcNow.AddMilliseconds(Backoff(player.Errors));
            return false;
        }
        finally
        {
            if (token == player.StepToken) player.Busy = false;
        }
    }

    /// <summary>Whether this step may still touch its Image: not stopped, not replaced, not invalidated.</summary>
    private static bool Stale(Player player, int token) =>
        player.Stopped || token != player.StepToken || player.Generation != player.Slot.Generation;

    /// <summary>
    /// Shows the canvas. One bitmap per sticker is kept and written into — a canvas-sized one per
    /// frame was a megabyte of garbage sixteen times a second — and it is sampled down to the
    /// sticker's size on screen first: a chat bubble shows 150-200 px, so a 320 px canvas crosses
    /// at a quarter of the bytes, the canvas itself staying whole for the frames' own coordinates.
    /// </summary>
    private static void Present(Player player)
    {
        var (width, canvas) = (player.Animation.Width, player.Canvas);
        var (outWidth, outHeight, output) = (player.OutWidth, player.OutHeight, player.Output);
        if (player.Scale > 1)
        {
            for (var y = 0; y < outHeight; y++)
            {
                var from = y * player.Scale * width * 4;
                var to = y * outWidth * 4;
                for (var x = 0; x < outWidth; x++, to += 4, from += player.Scale * 4)
                {
                    output[to] = canvas[from];
                    output[to + 1] = canvas[from + 1];
                    output[to + 2] = canvas[from + 2];
                    output[to + 3] = canvas[from + 3];
                }
            }
        }
        if (player.Scale == 1) Write(player.Picture, canvas, canvas.Length);
        else
        {
            Write(player.Picture, output, output.Length);
        }
        // The same bitmap every frame; the Image is pointed at it once.
        if (!ReferenceEquals(player.Target.Source, player.Picture)) player.Target.Source = player.Picture;
    }

    private static void Write(WriteableBitmap picture, byte[] pixels, int length)
    {
        using var buffer = picture.PixelBuffer.AsStream();
        buffer.Seek(0, SeekOrigin.Begin);
        buffer.Write(pixels, 0, length);
        picture.Invalidate();
    }

    /// <summary>Draws one frame's rectangle onto the canvas, in premultiplied alpha.</summary>
    private static void Composite(byte[] canvas, int canvasWidth, Frame f, byte[] frame)
    {
        for (var y = 0; y < f.Height; y++)
        {
            var at = ((f.Y + y) * canvasWidth + f.X) * 4;
            for (var x = 0; x < f.Width; x++, at += 4)
            {
                int a = frame[at + 3];
                if (a == 0) continue;                       // nothing drawn here
                if (!f.Blend)
                {
                    // Replace, premultiplied.
                    canvas[at] = (byte)(frame[at] * a / 255);
                    canvas[at + 1] = (byte)(frame[at + 1] * a / 255);
                    canvas[at + 2] = (byte)(frame[at + 2] * a / 255);
                    canvas[at + 3] = (byte)a;
                    continue;
                }
                // Over: what is there already, times what this frame leaves of it.
                var keep = 255 - a;
                canvas[at] = (byte)(frame[at] * a / 255 + canvas[at] * keep / 255);
                canvas[at + 1] = (byte)(frame[at + 1] * a / 255 + canvas[at + 1] * keep / 255);
                canvas[at + 2] = (byte)(frame[at + 2] * a / 255 + canvas[at + 2] * keep / 255);
                canvas[at + 3] = (byte)(a + canvas[at + 3] * keep / 255);
            }
        }
    }

    /// <summary>
    /// The frames of a WebP file, or null when it holds one picture (or isn't a WebP at all).
    /// Only what an animated sticker needs is read: the canvas, and each frame's place, time and
    /// how it goes on the last (the <c>ANMF</c> chunk's rectangle, 24-bit dwell and flags).
    /// </summary>
    private static Animation? Parse(byte[] file)
    {
        if (file.Length < 21 || Magic(file, 0) != "RIFF" || Magic(file, 8) != "WEBP") return null;
        var animation = new Animation();
        var frames = new List<Frame>();
        for (var at = 12; at + 8 <= file.Length;)
        {
            var tag = Magic(file, at);
            var size = (int)Math.Min(int.MaxValue, BitConverter.ToUInt32(file, at + 4));
            var body = at + 8;
            if (body + size > file.Length) break;
            if (tag == "VP8X" && size >= 10)
            {
                animation.Width = U24(file, body + 4) + 1;
                animation.Height = U24(file, body + 7) + 1;
            }
            else if (tag == "ANMF" && size >= 16)
            {
                var flags = file[body + 15];
                frames.Add(new Frame(
                    U24(file, body) * 2, U24(file, body + 3) * 2,          // positions are in half pixels
                    U24(file, body + 6) + 1, U24(file, body + 9) + 1,
                    U24(file, body + 12),                                   // dwell, ms (0: as fast as fits)
                    Blend: (flags & 0b10) == 0,
                    Clear: (flags & 0b1) != 0));
            }
            at = body + size + (size & 1);                                  // chunks are even-sized
        }
        if (animation.Width <= 0 || animation.Height <= 0 || frames.Count == 0) return null;
        animation.Frames = [.. frames];
        return animation;
    }

    private static string Magic(byte[] file, int at) =>
        new([(char)file[at], (char)file[at + 1], (char)file[at + 2], (char)file[at + 3]]);

    private static int U24(byte[] file, int at) => file[at] | file[at + 1] << 8 | file[at + 2] << 16;
}
