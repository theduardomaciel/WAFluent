using Windows.Media.Core;
using Windows.Media.Playback;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Players for the videos just watched, and for the one most likely to be watched next. Opening one
/// takes 450–500 ms even for a small file already on this PC — from a path, a StorageFile or the
/// bytes held in memory alike, so no source is quicker — against 30 ms to start it once open: the
/// first video of a session pays that, and every viewing after it (the same video again, or the next
/// one of its album) is ready the moment it is clicked. Two at most, so watching stays cheap: the
/// player that has just finished, and the one after it.
/// </summary>
public static class VideoPreload
{
    /// <summary>How many opened players are worth keeping: the video just watched, and the next one.</summary>
    private const int Capacity = 2;

    /// <summary>How long an open is given before the queue moves on, so one bad file can't hold it.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static readonly Dictionary<string, MediaPlayer> Ready = [];   // by file path
    private static readonly List<string> Order = [];                       // the oldest to be let go first
    private static readonly Queue<string> Wanted = [];
    private static readonly HashSet<string> Waiting = [];                  // queued, or being opened
    private static bool Opening;

    /// <summary>An opened player for a file, if one is held: it is the caller's from here.</summary>
    public static MediaPlayer? Take(string path)
    {
        if (!Ready.Remove(path, out var player)) return null;
        Order.Remove(path);
        return player;
    }

    /// <summary>Keeps a player that has just been used — paused, at its start — to be used again.</summary>
    public static void Keep(string path, MediaPlayer player)
    {
        // One that never opened is no use to anybody: the next attempt should be a fresh one.
        if (player.PlaybackSession is not { NaturalVideoWidth: > 0, NaturalVideoHeight: > 0 })
        {
            player.Dispose();
            return;
        }
        player.Pause();
        player.IsMuted = true;
        player.PlaybackSession.Position = TimeSpan.Zero;
        Hold(path, player);
    }

    /// <summary>Opens a player for a file in the background, one at a time, unless one is held already.</summary>
    public static void Warm(string path)
    {
        if (Ready.ContainsKey(path) || !Waiting.Add(path)) return;
        Wanted.Enqueue(path);
        _ = PumpAsync();
    }

    /// <summary>Lets go of every player held (the window is closing).</summary>
    public static void Drop()
    {
        foreach (var player in Ready.Values) player.Dispose();
        Ready.Clear();
        Order.Clear();
        Wanted.Clear();
        Waiting.Clear();
    }

    private static void Hold(string path, MediaPlayer player)
    {
        if (Ready.TryGetValue(path, out var held))
        {
            if (!ReferenceEquals(held, player)) held.Dispose();   // the same file, opened twice
        }
        else Order.Add(path);
        Ready[path] = player;
        while (Order.Count > Capacity)
        {
            var oldest = Order[0];
            Order.RemoveAt(0);
            if (Ready.Remove(oldest, out var gone)) gone.Dispose();
        }
    }

    private static async Task PumpAsync()
    {
        if (Opening) return;
        Opening = true;
        try
        {
            while (Wanted.Count > 0)
            {
                var path = Wanted.Dequeue();
                Waiting.Remove(path);
                if (Ready.ContainsKey(path)) continue;

                var player = new MediaPlayer { AutoPlay = false, IsMuted = true };
                var opened = new TaskCompletionSource<bool>();
                void Done(MediaPlayer sender, object reason) => opened.TrySetResult(true);
                player.MediaOpened += Done;
                player.MediaFailed += (_, _) => opened.TrySetResult(false);
                var ok = false;
                try
                {
                    player.Source = MediaSource.CreateFromUri(new Uri(path));
                    ok = await opened.Task.WaitAsync(Patience);
                }
                catch (Exception e)
                {
                    AppLog.Write($"no warm-up for {path}", e);
                }
                finally
                {
                    player.MediaOpened -= Done;
                }
                if (ok) Hold(path, player);
                else player.Dispose();
            }
        }
        finally
        {
            Opening = false;
            if (Wanted.Count > 0) _ = PumpAsync();   // something asked while this was finishing
        }
    }
}
