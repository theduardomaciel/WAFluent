using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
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
/// shows.
///
/// Each playing sticker has a worker on a thread-pool thread that decodes frames already at
/// the size they are shown, composites them and publishes them ahead of their time; the UI
/// thread only copies a published frame
/// into the sticker's bitmap when its time comes, so decoding never jitters the window. Frame
/// times follow the file's own dwells on a fixed timeline, so a slow decode delays a frame
/// instead of stretching the whole animation. A few stickers animate at once (<see cref="Max"/>);
/// the rest keep their first frame. Losing the place is not losing the want: a sticker that
/// makes room for a newer ask is paused (back to its still) and takes a free place again on
/// its own, so none stays frozen on a random frame because somebody else wanted to play.
/// </summary>
public static class AnimatedWebp
{
    /// <summary>
    /// How many stickers may animate at the same time; the others show their first frame.
    /// Decoding happens off the UI thread, so this is about cores and memory, not window jank.
    /// </summary>
    public const int Max = 12;

    /// <summary>Failures (setting up or decoding a frame) before a sticker is left as a still.</summary>
    private const int MaxErrors = 3;

    /// <summary>A worker that publishes nothing for this long counts as hung: it is restarted.</summary>
    private static readonly TimeSpan WatchdogAfter = TimeSpan.FromSeconds(5);

    /// <summary>A timeline this far behind is reset, so a stalled worker resyncs instead of bursting.</summary>
    private static readonly TimeSpan ResyncAfter = TimeSpan.FromSeconds(1);

    /// <summary>A paused sticker whose Image left the tree without a word is dropped after this.</summary>
    private static readonly TimeSpan GhostGrace = TimeSpan.FromSeconds(3);

    /// <summary>Wait before retrying a failure: half a second, then a second, then give up.</summary>
    private static int Backoff(int errors) => 500 * (1 << (errors - 1));

    /// <summary>A frame's dwell; browsers show anything up to 10 ms as 100 ms, and so do we.</summary>
    private static int Dwell(int delay) => delay <= 10 ? 100 : delay;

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
        public required byte[] Canvas;   // premultiplied BGRA, the size the sticker is shown at; frames accumulate on it
        public int Workers;              // workers alive for this player: the canvas goes back when the last ends
        public bool CanvasReturned;
        public required WriteableBitmap Picture;   // what the Image shows; written on the UI thread only
        public ImageSource? Still;                 // what the Image showed before the frames took over
        public required Slot Slot;
        public int Generation;                     // the load this player belongs to
        public int OutWidth, OutHeight;
        public int Index = -1;           // the frame last composited
        public DateTime Created = DateTime.UtcNow;
        public DateTime Due;             // when the next prepared frame should appear (fixed timeline)
        public DateTime LastUsed;        // when a view last asked for it: the eviction order
        public int Errors;               // consecutive failures; a good frame resets them
        public bool Stopped;

        // Worker hand-off. The worker writes its own pair of buffers and publishes one under
        // Gate; the UI copies a published buffer into Picture and releases Consumed, which is
        // what paces the worker to one frame ahead.
        public readonly object Gate = new();
        public byte[]? Ready;            // newest published frame, sampled down to the shown size
        public int ReadyFrame = -1;
        public DateTime ReadyDue;
        public readonly SemaphoreSlim Consumed = new(0, 1);
        public CancellationTokenSource Cts = new();
        public int WorkerToken;          // bumped by StartWorker and Stop: in-flight work goes stale
        public DateTime LastPublish;
        public int PresentedFrame = -1;  // UI thread only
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
    private static bool _awake = true;   // the window's own state, set from MainWindow
    private static DispatcherQueue? _ui;   // captured on the UI thread; workers use it to call back

    /// <summary>
    /// Whether the window is somewhere the eye can be. Asleep, the ticker stops — and that alone
    /// stops the decoding with it: a worker publishes one frame ahead and then parks until the
    /// ticker presents it, so a window behind another one, minimized or in the tray costs
    /// nothing. Waking re-anchors every timeline to now, so the frames that came due while it
    /// was out of sight aren't rushed through on the way back in.
    /// </summary>
    public static void SetAwake(bool awake)
    {
        if (_awake == awake) return;
        _awake = awake;
        if (!awake) { _ticker?.Stop(); return; }
        var now = DateTime.UtcNow;
        foreach (var player in Playing)
        {
            player.LastPublish = now;   // a worker parked on purpose is not a hung one
            if (player.Due < now) player.Due = now;
        }
        Wake();
    }

    /// <summary>Starts the ticker for whatever wants it, unless the window is out of sight.</summary>
    private static void Wake()
    {
        if (!_awake) return;
        (_ticker ??= NewTicker()).Start();
    }

    /// <summary>
    /// Whether stickers animate at all. The self-test turns it off to measure the ceiling: what a
    /// scroll costs when not one frame is decoded, which is the most any change to this file can
    /// win. A sticker then keeps the still its row drew.
    /// </summary>
    public static bool Animate { get; set; } = true;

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
        if (!Animate) return false;
        var slot = Slots.GetOrCreateValue(image);
        _ui ??= DispatcherQueue.GetForCurrentThread();
        IRandomAccessStream? stream = null;
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            var now = DateTime.UtcNow;
            Prune(now);
            var animation = Parse(await File.ReadAllBytesAsync(path));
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

            // A sticker is shown at 150-200 px: decoding each frame already at that size (see
            // Scaled) means the canvas is the shown size too, the decoder transfers a quarter
            // of the bytes, and the separate sampling pass disappears.
            var scale = Math.Max(1, (int)Math.Ceiling(Math.Max(animation.Width, animation.Height) / 320.0));
            var outWidth = Math.Max(1, animation.Width / scale);
            var outHeight = Math.Max(1, animation.Height / scale);
            animation = Scaled(animation, outWidth, outHeight);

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
                Canvas = Buffers.Lease(animation.Width * animation.Height * 4),
                OutWidth = outWidth,
                OutHeight = outHeight,
                Picture = new WriteableBitmap(outWidth, outHeight),
                Still = image.Source,
                Slot = slot,
                Generation = generation,
                Errors = errors,
                LastUsed = now,
            };
            Playing.Add(player);
            // The first worker takes over the file this was set up from, and closes it when it
            // ends; a worker replacing it opens its own.
            StartWorker(player, stream, decoder);
            stream = null;
            Wake();
            return true;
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
            Wake();   // the ticker promotes paused wants too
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

    /// <summary>
    /// Where a playing sticker is in its loop: the frame now shown and how long the loop takes.
    /// A sticker with sound is timed to its own animation, so this is what the track follows —
    /// starting with the frames, repeating with them, coming back to the frame it belongs to when
    /// the two drift apart.
    /// </summary>
    public static bool TryGetFrame(Image image, out TimeSpan position, out TimeSpan period)
    {
        position = default;
        period = default;
        var player = Playing.Find(p => ReferenceEquals(p.Target, image));
        if (player is null || player.PresentedFrame < 0) return false;
        var frames = player.Animation.Frames;
        var at = 0;
        for (var i = 0; i < frames.Length; i++)
        {
            if (i == player.PresentedFrame) position = TimeSpan.FromMilliseconds(at);
            at += Dwell(frames[i].Delay);
        }
        period = TimeSpan.FromMilliseconds(at);
        return period > TimeSpan.Zero;
    }

    /// <summary>Each frame as it goes up, on the UI thread: the tick a sticker's sound waits for.</summary>
    public static event Action<Image>? Presented;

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
        player.WorkerToken++;   // an in-flight worker frame is stale now
        player.Cts.Cancel();    // wakes a worker parked on Consumed or on a backoff
        // No stream is closed here: the worker that is reading the file closes it itself when it
        // ends. Closing it from here, while a decode on it was in flight, is a native read of a
        // stream that is already gone — damage that turns up later, anywhere (a scrambled XAML
        // call, an access violation inside coreclr), with the release itself showing up on the
        // finalizer thread. Cancelling is all this can safely do.
        // Back to the still the Image had before the frames took over, so a paused sticker looks
        // like a sticker and not like one frozen mid-animation — unless the Image moved on
        // meanwhile and already shows something else.
        if (player.Still is not null && ReferenceEquals(player.Target.Source, player.Picture))
            player.Target.Source = player.Still;
        ReturnCanvas(player);
        if (Playing.Count == 0 && Paused.Count == 0) _ticker?.Stop();
    }

    /// <summary>
    /// Hands a player's canvas back to the pool, but only once no worker of its own can still be
    /// compositing into it: a stopped player's worker may be parked in a decode, and its last act
    /// before leaving is to say so. Called from both sides — whoever gets there after the last
    /// worker has ended does the returning, and the flag makes sure of one return.
    /// </summary>
    private static void ReturnCanvas(Player player)
    {
        lock (player.Gate)
        {
            if (player.CanvasReturned || player.Workers > 0) return;
            player.CanvasReturned = true;
            Buffers.Release(player.Canvas);
        }
    }

    /// <summary>Leaves a sticker as a still for good (until a view asks again) and logs why.</summary>
    private static void GiveUp(Player player, string why)
    {
        if (player.Stopped) return;   // a worker reporting late about a sticker already stopped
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
        for (var i = Playing.Count - 1; i >= 0; i--)
        {
            var player = Playing[i];
            // A grace while its first frame is being decoded, before it is in the tree.
            var started = player.Index >= 0 || now - player.Created > TimeSpan.FromSeconds(3);
            if (started && !player.Target.IsLoaded) Pause(player, now);
        }
    }

    /// <summary>
    /// (Re)starts a player's worker: the thread-pool loop that decodes, composites and publishes
    /// frames ahead of their time. Fresh buffers each time, so a worker being replaced can never
    /// write into what its replacement reads.
    /// </summary>
    private static void StartWorker(Player player, IRandomAccessStream? stream = null, BitmapDecoder? decoder = null)
    {
        var token = ++player.WorkerToken;
        player.Cts.Cancel();
        player.Cts = new CancellationTokenSource();
        while (player.Consumed.Wait(0)) { }   // drop releases nobody consumed
        // From the pool, and this worker's own for its whole life: the pair only goes back when this
        // worker's loop has ended, so a worker replacing it can never be handed a buffer this one
        // may still be writing into.
        var output = new[] { Buffers.Lease(player.OutWidth * player.OutHeight * 4), Buffers.Lease(player.OutWidth * player.OutHeight * 4) };
        lock (player.Gate)
        {
            player.Ready = null;
            player.ReadyFrame = -1;
            player.ReadyDue = default;
        }
        player.PresentedFrame = -1;
        player.Due = DateTime.UtcNow;
        player.LastPublish = DateTime.UtcNow;
        lock (player.Gate) player.Workers++;
        _ = Task.Run(() => RunWorker(player, token, output, stream, decoder));
    }

    /// <summary>
    /// The player's worker, on a thread-pool thread: decodes each frame, draws it onto the
    /// canvas, samples it down and publishes it ahead of its time. The UI thread only copies
    /// published frames into the bitmap, so decoding never jitters the window. Paced by the
    /// UI's presentation (one frame ahead), which is what keeps a slow decode from piling up.
    /// </summary>
    private static async Task RunWorker(Player player, int token, byte[][] output,
                                        IRandomAccessStream? stream = null, BitmapDecoder? decoder = null)
    {
        var cancel = player.Cts.Token;
        var writeIndex = 0;
        try
        {
            // This worker's own view of the file, closed by this worker when it ends. A worker
            // replacing another one gets its own rather than sharing a decoder that the other may
            // still be reading from, and no decode here is ever reading a stream somebody closed.
            if (decoder is null)
            {
                stream ??= await (await Windows.Storage.StorageFile.GetFileFromPathAsync(player.Path))
                    .OpenAsync(Windows.Storage.FileAccessMode.Read);
                decoder = await BitmapDecoder.CreateAsync(stream);
            }
            while (true)
            {
                if (player.Stopped || token != player.WorkerToken) return;
                var animation = player.Animation;
                var index = (player.Index + 1) % animation.Frames.Length;
                try
                {
                    // What the frame before disposed of goes first: a cleared rectangle is left empty.
                    if (player.Index >= 0 && animation.Frames[player.Index].Clear)
                    {
                        var gone = animation.Frames[player.Index];
                        for (var y = 0; y < gone.Height; y++)
                            Array.Clear(player.Canvas, ((gone.Y + y) * animation.Width + gone.X) * 4, gone.Width * 4);
                    }

                    var frame = await decoder.GetFrameAsync((uint)index);
                    if (player.Stopped || token != player.WorkerToken) return;
                    // The decoder hands every frame back canvas-sized, its content already sitting at
                    // the frame's own place, so the transform scales the whole canvas to the
                    // shown size in one pass. Scaling a frame's sub-rectangle instead would
                    // squash the canvas into it and leave the composite reading past the data.
                    var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                                                             new BitmapTransform { ScaledWidth = (uint)animation.Width, ScaledHeight = (uint)animation.Height },
                                                             ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    if (player.Stopped || token != player.WorkerToken) return;
                    Composite(player.Canvas, animation.Width, animation.Frames[index], data.DetachPixelData());
                    // The canvas is already the shown size; the publish buffer snapshots it.
                    Array.Copy(player.Canvas, output[writeIndex], player.Canvas.Length);
                    player.Index = index;
                    player.Errors = 0;
                }
                catch (Exception e)
                {
                    // Stopped or replaced while decoding: not a failure, just late.
                    if (player.Stopped || token != player.WorkerToken) return;
                    // A bad frame is retried in place — the index doesn't advance — after a
                    // backoff; a file that keeps failing is left as a still.
                    player.Errors++;
                    AppLog.Write($"A sticker frame failed ({player.Errors}/{MaxErrors}): {player.Path}", e);
                    if (player.Errors >= MaxErrors)
                    {
                        _ui?.TryEnqueue(() => GiveUp(player, "too many bad frames"));
                        return;
                    }
                    await Task.Delay(Backoff(player.Errors), cancel);
                    continue;
                }

                // Publish ahead of the frame's time; the UI shows it when ReadyDue arrives. The
                // timeline is fixed (each frame adds its own dwell), so decode time never
                // stretches the animation; a worker that fell far behind resyncs instead of
                // bursting through the backlog. Checked once more here: the composite above
                // is synchronous, and a stop or restart may have landed during it.
                if (player.Stopped || token != player.WorkerToken) return;
                var now = DateTime.UtcNow;
                if (player.Due < now - ResyncAfter) player.Due = now;
                lock (player.Gate)
                {
                    player.Ready = output[writeIndex];
                    player.ReadyFrame = index;
                    player.ReadyDue = player.Due;
                }
                player.Due = player.Due.AddMilliseconds(Dwell(animation.Frames[index].Delay));
                player.LastPublish = now;
                writeIndex ^= 1;
                await player.Consumed.WaitAsync(cancel);   // presented by the UI: one frame ahead, no more
            }
        }
        catch (OperationCanceledException) { }   // stopped or replaced
        catch (Exception e)
        {
            if (player.Stopped || token != player.WorkerToken) return;
            AppLog.Write($"A sticker worker crashed: {player.Path}", e);
            _ui?.TryEnqueue(() => GiveUp(player, "its worker crashed"));
        }
        finally
        {
            Helpers.NativeAudit.Hit("webp.stream-close");
            stream?.Dispose();   // nothing is reading it now: this is the only place it is closed
            Buffers.Release(output[0]);
            Buffers.Release(output[1]);
            bool last;
            lock (player.Gate)
            {
                player.Workers--;
                last = player.Stopped && player.Workers == 0;
            }
            if (last) ReturnCanvas(player);
        }
    }

    private static DispatcherTimer NewTicker()
    {
        // The UI only copies finished frames into bitmaps now, so a 15 ms wake-up is cheap; it
        // also bounds how late a due frame is shown.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            try { Tick(); }
            catch (Exception e) { AppLog.Write("The sticker ticker failed", e); }
        };
        return timer;
    }

    private static void Tick()
    {
        var now = DateTime.UtcNow;
        Prune(now);

        for (var i = Playing.Count - 1; i >= 0; i--)
        {
            var player = Playing[i];

            // A worker that stopped publishing would hold its place forever. A published frame
            // still waiting for its time is not a hang — the worker is parked on purpose — and
            // while the debugger is attached every await looks hung, so the watchdog sits out.
            var waitingOnUi = false;
            lock (player.Gate) { waitingOnUi = player.Ready is not null && player.ReadyFrame != player.PresentedFrame; }
            if (!waitingOnUi && !System.Diagnostics.Debugger.IsAttached && now - player.LastPublish > WatchdogAfter)
            {
                player.Errors++;
                AppLog.Write($"A sticker worker hung for over {WatchdogAfter.TotalSeconds:0}s: {player.Path}");
                if (player.Errors >= MaxErrors) { GiveUp(player, "its worker hung"); continue; }
                StartWorker(player);
                continue;
            }

            // Show a published frame whose time has come. The copy runs outside the gate: the
            // worker is parked on Consumed until this present releases it, so it cannot be
            // writing the buffer being copied.
            byte[]? buffer = null;
            var frame = -1;
            lock (player.Gate)
            {
                if (player.Ready is not null && player.ReadyFrame != player.PresentedFrame && now >= player.ReadyDue)
                {
                    buffer = player.Ready;
                    frame = player.ReadyFrame;
                }
            }
            if (buffer is null) continue;
            Write(player.Picture, buffer, buffer.Length);
            if (!ReferenceEquals(player.Target.Source, player.Picture)) player.Target.Source = player.Picture;
            player.PresentedFrame = frame;
            if (player.Consumed.CurrentCount == 0) player.Consumed.Release();
            Presented?.Invoke(player.Target);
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

        if (Playing.Count == 0 && Paused.Count == 0) _ticker?.Stop();
    }

    /// <summary>
    /// The animation in the size it is shown at: the canvas and every frame's rectangle scaled
    /// into output pixels, so the decoder scales each frame down during decode and the composite
    /// works directly at the shown size — no full-size canvas and no sampling pass. Rounding can
    /// shift a rectangle's edge by a pixel; on a 150 px sticker that is invisible, and the CPU
    /// and bytes saved are real.
    /// </summary>
    private static Animation Scaled(Animation animation, int outWidth, int outHeight)
    {
        var frames = new Frame[animation.Frames.Length];
        for (var i = 0; i < frames.Length; i++)
        {
            var f = animation.Frames[i];
            var x = Math.Min(outWidth - 1, f.X * outWidth / animation.Width);
            var y = Math.Min(outHeight - 1, f.Y * outHeight / animation.Height);
            var w = Math.Max(1, Math.Min(outWidth - x, f.Width * outWidth / animation.Width));
            var h = Math.Max(1, Math.Min(outHeight - y, f.Height * outHeight / animation.Height));
            frames[i] = f with { X = x, Y = y, Width = w, Height = h };
        }
        return new Animation { Width = outWidth, Height = outHeight, Frames = frames };
    }

    /// <summary>Copies a finished frame into the sticker's bitmap. UI thread only.</summary>
    private static void Write(WriteableBitmap picture, byte[] pixels, int length)
    {
        using var buffer = picture.PixelBuffer.AsStream();
        buffer.Seek(0, SeekOrigin.Begin);
        buffer.Write(pixels, 0, length);
        picture.Invalidate();
    }

    /// <summary>
    /// The self-test's check that WIC hands back the same picture the WinRT decoder did, frame by
    /// frame. Both produce the canvas at the size a sticker is shown, and the two buffers are
    /// compared: alpha everywhere, colour only where there is alpha to carry it — in straight
    /// alpha the colour under a fully transparent pixel is whatever the encoder left there, and
    /// comparing it would report a difference nobody can see.
    /// </summary>
    internal static async Task<string?> CompareDecodersAsync(string path, int count)
    {
        var name = Path.GetFileName(path);
        Animation? parsed;
        try { parsed = Parse(await File.ReadAllBytesAsync(path)); }
        catch (Exception e) { return $"{name}: unreadable ({e.GetType().Name})"; }
        if (parsed is null) return null;   // a still: nothing to compare
        var scale = Math.Max(1, (int)Math.Ceiling(Math.Max(parsed.Width, parsed.Height) / 320.0));
        var outWidth = Math.Max(1, parsed.Width / scale);
        var outHeight = Math.Max(1, parsed.Height / scale);
        // WAFLUENT_TEST_NATIVE compares at the file's own size, where WIC needs no scaler.
        var native = Environment.GetEnvironmentVariable("WAFLUENT_TEST_NATIVE") is not null;
        if (native) { outWidth = parsed.Width; outHeight = parsed.Height; }
        var animation = Scaled(parsed, outWidth, outHeight);
        var wic = WicFrames.TryOpen(path, outWidth, outHeight);
        if (wic is null) return $"{name} ({parsed.Width}x{parsed.Height} to {outWidth}x{outHeight}): WIC can't open it ({WicFrames.LastOpenError}; {WicFrames.Probe})";
        try
        {
            if (wic.FrameCount != animation.Frames.Length)
                return $"{name}: frame counts differ (WIC {wic.FrameCount}, the file {animation.Frames.Length})";
            using var stream = await (await Windows.Storage.StorageFile.GetFileFromPathAsync(path)).OpenAsync(Windows.Storage.FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var frames = Math.Min(count, wic.FrameCount);
            long compared = 0, off = 0, offAlpha = 0;
            var worst = 0;
            for (var i = 0; i < frames; i++)
            {
                var frame = await decoder.GetFrameAsync((uint)i);
                var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                                                         new BitmapTransform { ScaledWidth = (uint)outWidth, ScaledHeight = (uint)outHeight },
                                                         ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                var theirs = data.DetachPixelData();
                if (!wic.Read(i)) return $"{name}: WIC refused frame {i} ({wic.LastError})";
                var ours = wic.Pixels;
                if (theirs.Length != ours.Length) return $"{name}: frame {i} is {theirs.Length} bytes against {ours.Length}";
                for (var at = 0; at < ours.Length; at += 4)
                {
                    compared++;
                    var alpha = Math.Abs(ours[at + 3] - theirs[at + 3]);
                    if (alpha > 8) offAlpha++;
                    if (ours[at + 3] == 0 && theirs[at + 3] == 0) continue;
                    var colour = Math.Max(Math.Abs(ours[at] - theirs[at]),
                                          Math.Max(Math.Abs(ours[at + 1] - theirs[at + 1]), Math.Abs(ours[at + 2] - theirs[at + 2])));
                    worst = Math.Max(worst, Math.Max(alpha, colour));
                    if (colour > 8) off++;
                }
            }
            return $"{name}: {frames} frame(s) at {outWidth}x{outHeight}, pixels off by more than 8 levels: {100.0 * off / Math.Max(1, compared):0.000}% "
                 + $"(alpha {100.0 * offAlpha / Math.Max(1, compared):0.000}%), worst channel delta {worst}";
        }
        catch (Exception e)
        {
            return $"{name}: {e.GetType().Name}: {e.Message}";
        }
        finally
        {
            wic.Dispose();
        }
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
