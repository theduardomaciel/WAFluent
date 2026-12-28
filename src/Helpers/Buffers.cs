namespace WhatsAppNative.Helpers;

/// <summary>
/// Pixel buffers handed out and taken back, so a sticker that is scrolled away and read again
/// doesn't buy its canvas again.
///
/// A playing sticker holds a canvas the frames accumulate on, a bitmap the Image shows, and two
/// buffers the worker publishes through. Every one of those was allocated fresh each time the
/// sticker was asked for — which in a conversation of stickers is every time one scrolls back
/// into view — and at a sticker's shown size each is large enough to land on the large object
/// heap, the part of the heap only a full collection empties.
///
/// A buffer comes back here when its owner is done with it, never before: the worker releases its
/// own pair as it exits, so a replacement worker can never be handed a buffer a dying worker may
/// still be writing into, and a player's canvas is only returned once no worker of that player is
/// alive. Leases come back cleared, because a canvas is a picture in progress and a stale one
/// would show the animation before it.
///
/// What it may keep is bounded — the whole point of a pool is to stop allocating, not to become a
/// place where memory collects: past the budget, a returned buffer is simply let go.
/// </summary>
internal static class Buffers
{
    /// <summary>How much this may hold on to while nobody is using it: a couple of stickers' worth.</summary>
    private const long Budget = 24 * 1024 * 1024;

    /// <summary>And how many buffers, so a run of tiny ones can't keep a big one out forever.</summary>
    private const int Most = 32;

    private static readonly Dictionary<int, Stack<byte[]>> Free = [];
    private static readonly object Gate = new();
    private static long _held;
    private static int _count;

    /// <summary>A buffer of exactly <paramref name="size"/> bytes, cleared, or a new one.</summary>
    public static byte[] Lease(int size)
    {
        if (size <= 0) return [];
        lock (Gate)
        {
            if (Free.TryGetValue(size, out var stack) && stack.Count > 0)
            {
                var kept = stack.Pop();
                _held -= kept.Length;
                _count--;
                Array.Clear(kept);   // a canvas is a picture in progress: the next one starts blank
                return kept;
            }
        }
        return new byte[size];
    }

    /// <summary>Gives <paramref name="buffer"/> back for the next sticker, unless this pool is full.</summary>
    public static void Release(byte[]? buffer)
    {
        if (buffer is null || buffer.Length == 0) return;
        lock (Gate)
        {
            if (_held + buffer.Length > Budget || _count >= Most) return;   // let it go instead
            if (!Free.TryGetValue(buffer.Length, out var stack)) Free[buffer.Length] = stack = new Stack<byte[]>();
            stack.Push(buffer);
            _held += buffer.Length;
            _count++;
            NativeAudit.Hit("sticker.buffer-reuse");
        }
    }
}
