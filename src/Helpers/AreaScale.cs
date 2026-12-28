namespace WhatsAppNative.Helpers;

/// <summary>
/// A frame at the size a sticker is shown, from one at the size the file draws, by averaging the
/// area each shown pixel covers.
///
/// The averaging happens in premultiplied alpha, which is the whole reason this isn't two lines of
/// nearest-neighbour: a sticker has hard edges against transparency, and averaging the colour of a
/// transparent pixel into an opaque neighbour drags whatever colour the encoder left under the
/// transparency into the edge — a dark or coloured halo around the sticker. Weighted by alpha, a
/// transparent pixel contributes nothing to the colour, which is what it should contribute.
///
/// Weights are worked out once for a pair of sizes and reused for every frame, and the two axes
/// are done one after the other (rows, then columns) because an area average separates that way:
/// each pass touches the picture once instead of every shown pixel touching a whole box. Any ratio
/// works, including a shown size larger than the file's, where a box falls inside one source pixel
/// and the answer is that pixel.
/// </summary>
internal sealed class AreaScale
{
    private readonly int _fromWidth;
    private readonly int _fromHeight;
    private readonly int _toWidth;
    private readonly int _toHeight;

    // For each destination index: where its taps start, which source lines they are, how much of each.
    private readonly int[] _xStart;
    private readonly int[] _xSource;
    private readonly float[] _xWeight;
    private readonly int[] _yStart;
    private readonly int[] _ySource;
    private readonly float[] _yWeight;

    /// <summary>Rows at the destination width, premultiplied, between the two passes.</summary>
    private readonly byte[] _between;

    public AreaScale(int fromWidth, int fromHeight, int toWidth, int toHeight)
    {
        _fromWidth = fromWidth;
        _fromHeight = fromHeight;
        _toWidth = toWidth;
        _toHeight = toHeight;
        (_xStart, _xSource, _xWeight) = Taps(fromWidth, toWidth);
        (_yStart, _ySource, _yWeight) = Taps(fromHeight, toHeight);
        _between = new byte[toWidth * fromHeight * 4];
    }

    /// <summary>
    /// Scales <paramref name="source"/> (fromWidth × fromHeight, BGRA, straight alpha) into
    /// <paramref name="destination"/> (toWidth × toHeight, BGRA, straight alpha).
    /// </summary>
    public void Into(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        // Columns first, into the in-between buffer, premultiplied as it goes.
        for (var y = 0; y < _fromHeight; y++)
        {
            var rowIn = y * _fromWidth * 4;
            var rowOut = y * _toWidth * 4;
            for (var x = 0; x < _toWidth; x++)
            {
                float blue = 0, green = 0, red = 0, alpha = 0;
                for (var t = _xStart[x]; t < _xStart[x + 1]; t++)
                {
                    var at = rowIn + _xSource[t] * 4;
                    var w = _xWeight[t];
                    var a = source[at + 3] * w;
                    blue += source[at] * a / 255f;
                    green += source[at + 1] * a / 255f;
                    red += source[at + 2] * a / 255f;
                    alpha += a;
                }
                var to = rowOut + x * 4;
                _between[to] = Byte(blue);
                _between[to + 1] = Byte(green);
                _between[to + 2] = Byte(red);
                _between[to + 3] = Byte(alpha);
            }
        }

        // Then rows, and back out of premultiplied into the straight alpha the compositor reads.
        for (var y = 0; y < _toHeight; y++)
        {
            for (var x = 0; x < _toWidth; x++)
            {
                float blue = 0, green = 0, red = 0, alpha = 0;
                for (var t = _yStart[y]; t < _yStart[y + 1]; t++)
                {
                    var at = _ySource[t] * _toWidth * 4 + x * 4;
                    var w = _yWeight[t];
                    blue += _between[at] * w;
                    green += _between[at + 1] * w;
                    red += _between[at + 2] * w;
                    alpha += _between[at + 3] * w;
                }
                var to = y * _toWidth * 4 + x * 4;
                var a = Byte(alpha);
                destination[to + 3] = a;
                if (a == 0)
                {
                    destination[to] = 0;
                    destination[to + 1] = 0;
                    destination[to + 2] = 0;
                    continue;
                }
                // Straight alpha again: the compositor premultiplies its own way, per frame, as it
                // always has, so this hands it what it expects.
                var scale = 255f / a;
                destination[to] = Byte(blue * scale);
                destination[to + 1] = Byte(green * scale);
                destination[to + 2] = Byte(red * scale);
            }
        }
    }

    private static byte Byte(float value) => value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)(value + 0.5f);

    /// <summary>
    /// Which source lines each destination line covers, and how much of each: an area average, so
    /// the weights are the lengths of the overlaps and they add up to one per destination line.
    /// </summary>
    private static (int[] Start, int[] Source, float[] Weight) Taps(int source, int destination)
    {
        var start = new int[destination + 1];
        var indices = new List<int>(destination * 2);
        var weights = new List<float>(destination * 2);
        var ratio = (double)source / destination;
        for (var d = 0; d < destination; d++)
        {
            start[d] = indices.Count;
            var from = d * ratio;
            var to = (d + 1) * ratio;
            var first = Math.Clamp((int)Math.Floor(from), 0, source - 1);
            var last = Math.Clamp((int)Math.Ceiling(to) - 1, 0, source - 1);
            var total = 0.0;
            for (var s = first; s <= last; s++)
            {
                var overlap = Math.Min(to, s + 1) - Math.Max(from, s);
                if (overlap <= 0) continue;   // a shown pixel larger than the source: skip, then fall back
                indices.Add(s);
                weights.Add((float)overlap);
                total += overlap;
            }
            if (total <= 0)
            {
                // Growing the picture: this line falls inside one source line.
                indices.Add(first);
                weights.Add(1);
                total = 1;
            }
            for (var i = start[d]; i < indices.Count; i++) weights[i] = (float)(weights[i] / total);
        }
        start[destination] = indices.Count;
        return (start, [.. indices], [.. weights]);
    }
}
