using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Pictures decoded once and kept for a while, so scrolling back over them costs nothing.
///
/// The conversation's rows are reused: a row that leaves the view has its picture let go of
/// (MainWindow.Memory.cs, Controls/AlbumGrid.cs) and the picture is decoded from disk again when
/// the row comes back. Turning the wheel one way and then the other walks the same photos out of
/// the view and back in, so each photo was decoded twice per reversal — each decode a large array
/// on the large object heap, which is what brought on the gen2 collections measured at about one
/// a second while scrolling, and the pauses that came with them (0.1 to 0.4 s of every second).
///
/// Here a decode is kept by path and size, and the rows going back on screen take the picture that
/// was already decoded. The keeping is bounded: least recently asked for goes first once the cache
/// holds more than a couple of screens' worth or more than the byte budget below, so this holds a
/// slice of memory rather than the chat's pictures.
///
/// Asked from the UI thread only (the templates and the album grid), so there's no lock.
/// </summary>
public static class PhotoCache
{
    /// <summary>How much decoded picture the cache may hold. Roughly two screens of photos.</summary>
    private const long Budget = 48 * 1024 * 1024;

    /// <summary>And how many pictures, so a wall of small ones can't keep a big one out forever.</summary>
    private const int Most = 64;

    private readonly record struct Key(string Path, int Width);

    private sealed class Entry
    {
        public required Key Key;
        public required ImageSource Picture;
        public required long Bytes;
    }

    /// <summary>The pictures held, newest first: the tail is what goes when room is needed.</summary>
    private static readonly LinkedList<Entry> Order = [];

    private static readonly Dictionary<Key, LinkedListNode<Entry>> Found = [];

    private static long _held;

    /// <summary>
    /// What the cache did since it was made, for the self-test: pictures taken from it, asked for
    /// and not held, and decoded. The decoded count is the decodes scrolling would have made.
    /// </summary>
    internal static int Hits, Misses, Decoded;

    /// <summary>What it holds right now (the self-test reads it): pictures, and the bytes it counts them as.</summary>
    internal static int HeldCount => Found.Count;
    internal static long HeldBytes => _held;

    /// <summary>A picture of the file at this size, decoded on the first ask and kept for the next.</summary>
    public static ImageSource? Get(string? path, int decodeWidth)
    {
        if (string.IsNullOrEmpty(path) || decodeWidth <= 0) return null;
        var key = new Key(path, decodeWidth);
        if (Found.TryGetValue(key, out var kept))
        {
            Hits++;
            Order.Remove(kept);
            Order.AddFirst(kept);
            return kept.Value.Picture;
        }
        Misses++;
        // A picture that isn't there is not worth a decode; asking again is cheap (the stat is the
        // only thing that happens), and a download that lands fills the path in.
        if (!File.Exists(path)) return null;

        var entry = new Entry
        {
            Key = key,
            Picture = new BitmapImage(new Uri(path)) { DecodePixelWidth = decodeWidth },
            // Four bytes a pixel of the size it's decoded at. The shape isn't known before the
            // decoder reads the file, so a square is assumed: it errs towards a smaller cache.
            Bytes = (long)decodeWidth * decodeWidth * 4,
        };
        Found[key] = Order.AddFirst(entry);
        Decoded++;
        _held += entry.Bytes;
        while ((_held > Budget || Found.Count > Most) && Order.Last is { } oldest)
        {
            Order.RemoveLast();
            Helpers.NativeAudit.Hit("photocache.evict");
            Found.Remove(oldest.Value.Key);
            _held -= oldest.Value.Bytes;
        }
        return entry.Picture;
    }
}
