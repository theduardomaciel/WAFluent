using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace WhatsAppNative.Helpers;

/// <summary>The video codec a track declares, classified from its sample-entry fourcc alone.
/// <see cref="Encrypted"/> wins over the wrapped format: an encv entry (or any entry carrying a
/// sinf protection box) reports Encrypted and keeps the original fourcc in
/// <see cref="Mp4VideoTrack.OriginalFormat"/>.</summary>
public enum Mp4Codec { Avc, Hevc, Vp8, Vp9, Av1, Mpeg4Part2, Encrypted, Unknown }

/// <summary>One `vide` handler track of an MP4/QuickTime file. Width/Height are the stored size
/// (tkhd 16.16, falling back to the sample entry when tkhd is zero); OrientedWidth/OrientedHeight
/// are what a player shows after applying the tkhd rotation matrix (swapped at 90/270 degrees).
/// HasAvcC/HasHvcC only note that the codec-config box is present — the fourcc alone classifies
/// the codec, a missing avcC does not make an avc1 entry anything else.</summary>
public record Mp4VideoTrack(
    uint TrackId,
    Mp4Codec Codec,
    string SampleEntry,
    bool Encrypted,
    string? OriginalFormat,
    string? Scheme,
    int Width,
    int Height,
    int Rotation,
    int OrientedWidth,
    int OrientedHeight,
    double Seconds,
    bool HasAvcC,
    bool HasHvcC)
{
    /// <summary>Number of sample descriptions in this track's stsd, not just the first one.</summary>
    public int SampleEntryCount { get; init; }
    /// <summary>True only for one unencrypted AVC description with a usable configuration.</summary>
    public bool SingleAvcSampleEntry { get; init; }
    /// <summary>Whether every AVC description has a valid avcC, or is avc3 using in-band sets.</summary>
    public bool AvcConfigValid { get; init; }
}

/// <summary>What <see cref="Mp4Parser.Parse"/> found in a file, plus the error when the file is
/// corrupt — Parse never throws for bad input, it returns this with <see cref="Error"/> set.
/// Width/Height/Rotation/Seconds/HasAvcC/HasHvcC describe the primary (first) video track, already
/// rotation-oriented. <see cref="LooksLikeMp4"/> is true when the file starts with a plausible
/// ISO-BMFF top-level box (so a corrupt MP4 is distinguishable from a GIF); <see cref="Length"/>
/// is -1 when the file could not be read at all.</summary>
public record Mp4Info(
    string ContainerMime,
    string MajorBrand,
    IReadOnlyList<string> CompatibleBrands,
    bool FastStart,
    bool Fragmented,
    bool LooksLikeMp4,
    long Length,
    IReadOnlyList<Mp4VideoTrack> VideoTracks,
    int Width,
    int Height,
    int Rotation,
    double Seconds,
    bool HasAvcC,
    bool HasHvcC,
    string? Error);

/// <summary>A pure C# ISO-BMFF (MP4/QuickTime) box parser with no WinRT dependency, so it runs in
/// a plain console harness. It walks the whole file's top-level boxes with bounded header reads
/// and seeks over mdat payloads; only moov metadata is read into memory, capped at 32 MiB, 64
/// tracks and 64 sample entries per stsd. Fourcc bytes inside mdat/free/xml payloads are never
/// interpreted, so decoys cannot invent tracks. Only `vide` handler tracks become video tracks —
/// HEIC/AVIF `pict` handlers do not.</summary>
public static class Mp4Parser
{
    private const int MaxMoovBytes = 32 * 1024 * 1024;
    private const int MaxTracks = 64;
    private const int MaxSampleEntries = 64;
    private const int MaxBrands = 64;

    /// <summary>Top-level box types that mark a file as ISO-BMFF at all.</summary>
    private static readonly HashSet<string> TopLevelTypes = new()
    { "ftyp", "moov", "mdat", "moof", "mfra", "free", "skip", "wide", "uuid", "pnot" };

    /// <summary>Sample entries that share the VisualSampleEntry layout (width/height at +24).</summary>
    private static readonly HashSet<string> VisualEntries = new()
    { "avc1", "avc3", "hvc1", "hev1", "vp08", "vp09", "av01", "mp4v", "encv" };

    /// <summary>Visual entries whose child boxes (avcC/hvcC/sinf) sit at the standard +78 offset
    /// and are worth walking. vp08/vp09/av01/mp4v are classified by fourcc only — their config
    /// boxes follow vendor-specific layouts we deliberately do not parse.</summary>
    private static readonly HashSet<string> ConfigEntries = new() { "avc1", "avc3", "hvc1", "hev1", "encv" };

    private static readonly HashSet<string> HeicBrands = new()
    { "heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs", "mif1", "msf1" };
    private static readonly HashSet<string> AvifBrands = new() { "avif", "avis" };

    /// <summary>Parses a file without throwing: corrupt input comes back as an <see cref="Mp4Info"/>
    /// with <see cref="Mp4Info.Error"/> set.</summary>
    public static Mp4Info Parse(string path)
    {
        var ctx = new Ctx();
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            ctx.Length = s.Length;
            WalkTopLevel(s, ctx);
        }
        catch (Exception ex)
        {
            // Length stays -1 when the open itself failed, so callers can tell "unreadable"
            // apart from "read but not an MP4".
            ctx.Error ??= $"cannot read '{Path.GetFileName(path)}': {ex.Message}";
        }
        return ToInfo(ctx);
    }

    private sealed class Ctx
    {
        public string? Error;
        public bool LooksLikeMp4;
        public long Length = -1;
        public bool FtypSeen;
        public string MajorBrand = "";
        public readonly List<string> CompatibleBrands = new();
        public bool SeenMoov, SeenMdat, Fragmented;
        public long MoovPos = -1, MdatPos = -1;
        public int TrackCount;
        public readonly List<TrackBuilder> Videos = new();
    }

    private sealed class TrackBuilder
    {
        public uint TrackId;
        public string Handler = "";
        public int TkhdWidth, TkhdHeight, Rotation;
        public uint Timescale;
        public ulong Duration;
        public readonly List<EntryBuilder> Entries = new();

        public Mp4VideoTrack Finalize()
        {
            var encrypted = Entries.Any(e => e.Encrypted);
            var first = Entries.Count > 0 ? Entries[0] : null;
            var width = TkhdWidth > 0 ? TkhdWidth : Entries.FirstOrDefault(e => e.Width > 0)?.Width ?? 0;
            var height = TkhdHeight > 0 ? TkhdHeight : Entries.FirstOrDefault(e => e.Height > 0)?.Height ?? 0;
            var swap = Rotation == 90 || Rotation == 270;
            var codec = encrypted ? Mp4Codec.Encrypted
                : Entries.Count == 1 && first != null ? Classify(first.Fourcc) : Mp4Codec.Unknown;
            var singleAvc = Entries.Count == 1 && !encrypted && first != null
                && (first.Fourcc == "avc1" || first.Fourcc == "avc3") && first.AvcConfigValid;
            var avcConfigValid = Entries.Count > 0 && Entries.All(e =>
                (e.Fourcc != "avc1" && e.Fourcc != "avc3") || e.AvcConfigValid);
            return new Mp4VideoTrack(
                TrackId,
                codec,
                first?.Fourcc ?? "",
                encrypted,
                Entries.FirstOrDefault(e => e.OriginalFormat != null)?.OriginalFormat,
                Entries.FirstOrDefault(e => e.Scheme != null)?.Scheme,
                width, height, Rotation,
                swap ? height : width, swap ? width : height,
                Timescale > 0 ? Duration / (double)Timescale : 0,
                Entries.Any(e => e.HasAvcC), Entries.Any(e => e.HasHvcC))
            {
                SampleEntryCount = Entries.Count,
                SingleAvcSampleEntry = singleAvc,
                AvcConfigValid = avcConfigValid,
            };
        }
    }

    private sealed class EntryBuilder
    {
        public string Fourcc = "";
        public int Width, Height;
        public bool HasAvcC, HasHvcC, Encrypted, AvcCValid, AvcConfigValid;
        public string? OriginalFormat, Scheme;
    }

    private readonly record struct BoxHeader(string Type, long Start, long ContentStart, long ContentEnd);

    private static Mp4Info ToInfo(Ctx ctx)
    {
        var tracks = ctx.Videos.Select(v => v.Finalize()).ToList();
        var primary = tracks.Count > 0 ? tracks[0] : null;
        var fastStart = ctx.SeenMoov && (!ctx.SeenMdat || ctx.MoovPos < ctx.MdatPos);
        return new Mp4Info(
            DetermineMime(ctx),
            ctx.MajorBrand,
            ctx.CompatibleBrands,
            fastStart,
            ctx.Fragmented,
            ctx.LooksLikeMp4,
            ctx.Length,
            tracks,
            primary?.OrientedWidth ?? 0,
            primary?.OrientedHeight ?? 0,
            primary?.Rotation ?? 0,
            primary?.Seconds ?? 0,
            primary?.HasAvcC ?? false,
            primary?.HasHvcC ?? false,
            ctx.Error);
    }

    private static string DetermineMime(Ctx ctx)
    {
        if (ctx.FtypSeen)
        {
            var major = ctx.MajorBrand;
            if (major == "qt  ") return "video/quicktime";
            if (AvifBrands.Contains(major)) return "image/avif";
            if (HeicBrands.Contains(major) && major != "mif1" && major != "msf1") return "image/heic";
            // mif1/msf1 are generic HEIF brands: only for those majors do compatible brands
            // disambiguate the image coding. An explicit video major stays a video container
            // even when a compatible brand happens to say avif or heic.
            if (major == "mif1" || major == "msf1")
            {
                if (ctx.CompatibleBrands.Any(AvifBrands.Contains)) return "image/avif";
                if (ctx.CompatibleBrands.Any(b => HeicBrands.Contains(b) && b != "mif1" && b != "msf1")) return "image/heic";
                return "image/heif";
            }
            if (major.StartsWith("3gp", StringComparison.Ordinal)) return "video/3gpp";
            if (major.StartsWith("3g2", StringComparison.Ordinal)) return "video/3gpp2";
            return "video/mp4";
        }
        // No ftyp at all but a real box structure with moov: legacy QuickTime.
        if (ctx.LooksLikeMp4 && ctx.SeenMoov) return "video/quicktime";
        return "";
    }

    private static Mp4Codec Classify(string fourcc) => fourcc switch
    {
        "avc1" or "avc3" => Mp4Codec.Avc,
        "hvc1" or "hev1" => Mp4Codec.Hevc,
        "vp08" => Mp4Codec.Vp8,
        "vp09" => Mp4Codec.Vp9,
        "av01" => Mp4Codec.Av1,
        "mp4v" => Mp4Codec.Mpeg4Part2,
        "encv" => Mp4Codec.Encrypted,
        _ => Mp4Codec.Unknown,
    };

    // ---- Top-level walk ----------------------------------------------------------------------

    private static void WalkTopLevel(Stream s, Ctx ctx)
    {
        var scratch = new byte[32];
        var end = s.Length;

        // Peek the first box type so a file that starts as an MP4 but is already corrupt still
        // counts as MP4 (corrupt-MP4 path) instead of "not an MP4".
        if (end >= 8)
        {
            s.Position = 0;
            if (ReadFull(s, scratch, 0, 8) == 8)
                ctx.LooksLikeMp4 = TopLevelTypes.Contains(Ascii(scratch, 4));
        }

        long pos = 0;
        while (pos < end)
        {
            if (!TryReadHeader(s, pos, end, scratch, out var h, out var error)) { ctx.Error ??= error; return; }
            switch (h.Type)
            {
                case "ftyp":
                    if (!ctx.FtypSeen) ReadFtyp(s, h, ctx);
                    break;
                case "moov":
                    if (!ctx.SeenMoov) { ctx.SeenMoov = true; ctx.MoovPos = h.Start; }
                    ReadMoov(s, h, ctx);
                    break;
                case "mdat":
                    // Seeked over, never read: payload fourccs are decoys, not boxes.
                    if (!ctx.SeenMdat) { ctx.SeenMdat = true; ctx.MdatPos = h.Start; }
                    break;
                case "moof":
                case "mfra":
                    ctx.Fragmented = true;
                    break;
            }
            pos = h.ContentEnd;
        }

        if (ctx.Error == null && ctx.LooksLikeMp4)
        {
            if (!ctx.SeenMoov) ctx.Error = "no moov box found";
            else if (!ctx.SeenMdat) ctx.Error = "no mdat box found";
        }
    }

    /// <summary>Reads one box header at <paramref name="pos"/> with bounded reads. size32, size==1
    /// (64-bit largesize), size==0 (runs to the parent/EOF) and the uuid extra 16-byte user type
    /// are all handled; a box that would overflow its parent or the file is rejected here, before
    /// anything is allocated from its declared size.</summary>
    private static bool TryReadHeader(Stream s, long pos, long end, byte[] scratch, out BoxHeader h, out string? error)
    {
        h = default;
        error = null;
        var avail = end - pos;
        if (avail < 8) { error = $"truncated box header at offset {pos} ({avail} bytes left)"; return false; }

        s.Position = pos;
        if (ReadFull(s, scratch, 0, 8) < 8) { error = $"truncated box header at offset {pos}"; return false; }
        var size32 = BE32(scratch, 0);
        var type = Ascii(scratch, 4);
        long headerSize = 8;
        ulong boxSize = size32;

        if (size32 == 1)
        {
            if (avail < 16) { error = $"truncated largesize at offset {pos}"; return false; }
            if (ReadFull(s, scratch, 0, 8) < 8) { error = $"truncated largesize at offset {pos}"; return false; }
            boxSize = BE64(scratch, 0);
            headerSize = 16;
        }
        if (type == "uuid")
        {
            if (avail < headerSize + 16) { error = $"truncated uuid user type at offset {pos}"; return false; }
            headerSize += 16; // user type bytes are skipped, never interpreted
        }

        var contentStart = pos + headerSize;
        long contentEnd;
        if (size32 == 0)
        {
            contentEnd = end; // box runs to the end of its parent (EOF at top level)
        }
        else
        {
            var shown = SafeType(type);
            if (boxSize < (ulong)headerSize) { error = $"box '{shown}' at {pos} has size {boxSize} smaller than its header {headerSize}"; return false; }
            if (boxSize > (ulong)(end - pos)) { error = $"box '{shown}' at {pos} declares {boxSize} bytes, past the end {end}"; return false; }
            contentEnd = pos + (long)boxSize;
        }
        h = new BoxHeader(type, pos, contentStart, contentEnd);
        return true;
    }

    private static void ReadFtyp(Stream s, BoxHeader h, Ctx ctx)
    {
        ctx.FtypSeen = true;
        var size = h.ContentEnd - h.ContentStart;
        if (size < 8) { ctx.Error ??= $"ftyp box too small ({size} bytes)"; return; }
        var read = (int)Math.Min(size, 8 + 4L * MaxBrands);
        var buf = new byte[read];
        s.Position = h.ContentStart;
        if (ReadFull(s, buf, 0, read) < read) { ctx.Error ??= "truncated ftyp box"; return; }
        ctx.MajorBrand = Ascii(buf, 0);
        var brands = (read - 8) / 4;
        for (var i = 0; i < brands && i < MaxBrands; i++)
            ctx.CompatibleBrands.Add(Ascii(buf, 8 + i * 4));
    }

    private static void ReadMoov(Stream s, BoxHeader h, Ctx ctx)
    {
        var size = h.ContentEnd - h.ContentStart;
        if (size > MaxMoovBytes)
        {
            ctx.Error ??= $"moov metadata is {size} bytes, over the {MaxMoovBytes / (1024 * 1024)} MiB cap";
            return;
        }
        var buf = new byte[(int)size]; // bounded by the cap above
        s.Position = h.ContentStart;
        if (ReadFull(s, buf, 0, buf.Length) < buf.Length) { ctx.Error ??= "truncated moov box"; return; }
        using var ms = new MemoryStream(buf, writable: false);
        WalkMoov(ms, 0, buf.Length, ctx);
    }

    // ---- moov / trak / mdia / minf / stbl / stsd walk (all inside the moov memory stream) -----

    private static void WalkMoov(Stream ms, long start, long end, Ctx ctx)
    {
        var scratch = new byte[32];
        var pos = start;
        while (pos < end)
        {
            if (!TryReadHeader(ms, pos, end, scratch, out var h, out var error)) { ctx.Error ??= error; return; }
            switch (h.Type)
            {
                case "trak":
                    ctx.TrackCount++;
                    if (ctx.TrackCount > MaxTracks) { ctx.Error ??= $"moov has more than {MaxTracks} tracks"; return; }
                    ReadTrak(ms, h, ctx);
                    break;
                case "mvex":
                    ctx.Fragmented = true;
                    break;
            }
            pos = h.ContentEnd;
        }
    }

    private static void ReadTrak(Stream ms, BoxHeader h, Ctx ctx)
    {
        var tb = new TrackBuilder();
        var scratch = new byte[32];
        var pos = h.ContentStart;
        while (pos < h.ContentEnd)
        {
            if (!TryReadHeader(ms, pos, h.ContentEnd, scratch, out var c, out var error)) { ctx.Error ??= error; return; }
            switch (c.Type)
            {
                case "tkhd": ReadTkhd(ms, c, tb); break;
                case "mdia": ReadMdia(ms, c, tb, ctx); break;
            }
            pos = c.ContentEnd;
        }
        // Only an explicit 'vide' handler makes a video track: HEIC/AVIF 'pict' and 'soun'
        // tracks never reach the video list, whatever sample entries they carry.
        if (tb.Handler == "vide") ctx.Videos.Add(tb);
    }

    private static void ReadTkhd(Stream ms, BoxHeader h, TrackBuilder tb)
    {
        var size = h.ContentEnd - h.ContentStart;
        var read = (int)Math.Min(size, 96);
        if (read < 4) return; // too short to even hold the version: leave defaults (0x0, no rotation)
        var buf = new byte[read];
        ms.Position = h.ContentStart;
        if (ReadFull(ms, buf, 0, read) < read) return;
        var version = buf[0];
        int matrixAt, widthAt, trackIdAt;
        if (version == 1) { if (read < 96) return; trackIdAt = 20; matrixAt = 52; widthAt = 88; }
        else { if (read < 84) return; trackIdAt = 12; matrixAt = 40; widthAt = 76; }

        tb.TrackId = BE32(buf, trackIdAt);
        tb.TkhdWidth = (int)(BE32(buf, widthAt) >> 16);       // 16.16 fixed point
        tb.TkhdHeight = (int)(BE32(buf, widthAt + 4) >> 16);
        var a = (int)BE32(buf, matrixAt) / 65536.0;
        var b = (int)BE32(buf, matrixAt + 4) / 65536.0;
        var degrees = (int)Math.Round(Math.Atan2(b, a) * 180.0 / Math.PI);
        tb.Rotation = ((degrees % 360) + 360) % 360;
    }

    private static void ReadMdia(Stream ms, BoxHeader h, TrackBuilder tb, Ctx ctx)
    {
        var scratch = new byte[32];
        var pos = h.ContentStart;
        while (pos < h.ContentEnd)
        {
            if (!TryReadHeader(ms, pos, h.ContentEnd, scratch, out var c, out var error)) { ctx.Error ??= error; return; }
            switch (c.Type)
            {
                case "mdhd": ReadMdhd(ms, c, tb); break;
                case "hdlr": ReadHdlr(ms, c, tb); break;
                case "minf": ReadMinf(ms, c, tb, ctx); break;
            }
            pos = c.ContentEnd;
        }
    }

    private static void ReadMdhd(Stream ms, BoxHeader h, TrackBuilder tb)
    {
        var size = h.ContentEnd - h.ContentStart;
        var read = (int)Math.Min(size, 32);
        if (read < 4) return;
        var buf = new byte[read];
        ms.Position = h.ContentStart;
        if (ReadFull(ms, buf, 0, read) < read) return;
        if (buf[0] == 1)
        {
            if (read < 32) return;
            tb.Timescale = BE32(buf, 20);
            tb.Duration = BE64(buf, 24);
        }
        else
        {
            if (read < 20) return;
            tb.Timescale = BE32(buf, 12);
            tb.Duration = BE32(buf, 16);
        }
    }

    private static void ReadHdlr(Stream ms, BoxHeader h, TrackBuilder tb)
    {
        var size = h.ContentEnd - h.ContentStart;
        if (size < 12) return;
        var buf = new byte[12];
        ms.Position = h.ContentStart;
        if (ReadFull(ms, buf, 0, 12) < 12) return;
        tb.Handler = Ascii(buf, 8);
    }

    private static void ReadMinf(Stream ms, BoxHeader h, TrackBuilder tb, Ctx ctx)
    {
        var scratch = new byte[32];
        var pos = h.ContentStart;
        while (pos < h.ContentEnd)
        {
            if (!TryReadHeader(ms, pos, h.ContentEnd, scratch, out var c, out var error)) { ctx.Error ??= error; return; }
            if (c.Type == "stbl") ReadStbl(ms, c, tb, ctx);
            pos = c.ContentEnd;
        }
    }

    private static void ReadStbl(Stream ms, BoxHeader h, TrackBuilder tb, Ctx ctx)
    {
        var scratch = new byte[32];
        var pos = h.ContentStart;
        while (pos < h.ContentEnd)
        {
            if (!TryReadHeader(ms, pos, h.ContentEnd, scratch, out var c, out var error)) { ctx.Error ??= error; return; }
            // Only stsd is interpreted; stts/stsc/stsz/stco payloads are skipped, so sample
            // table contents can never alias into track metadata.
            if (c.Type == "stsd") ReadStsd(ms, c, tb, ctx);
            pos = c.ContentEnd;
        }
    }

    private static void ReadStsd(Stream ms, BoxHeader h, TrackBuilder tb, Ctx ctx)
    {
        var scratch = new byte[32];
        var size = h.ContentEnd - h.ContentStart;
        if (size < 8) { ctx.Error ??= "stsd box too small"; return; }
        var head = new byte[8];
        ms.Position = h.ContentStart;
        if (ReadFull(ms, head, 0, 8) < 8) { ctx.Error ??= "truncated stsd box"; return; }
        var declared = BE32(head, 4);
        if (declared > MaxSampleEntries) { ctx.Error ??= $"stsd declares {declared} sample entries, over the {MaxSampleEntries} cap"; return; }

        var pos = h.ContentStart + 8;
        var count = 0;
        while (pos < h.ContentEnd)
        {
            if (!TryReadHeader(ms, pos, h.ContentEnd, scratch, out var e, out var error)) { ctx.Error ??= error; return; }
            if (++count > MaxSampleEntries) { ctx.Error ??= $"stsd has more than {MaxSampleEntries} sample entries"; return; }
            var eb = new EntryBuilder { Fourcc = e.Type };
            ReadSampleEntry(ms, e, eb, ctx);
            tb.Entries.Add(eb);
            pos = e.ContentEnd;
        }
        if (declared != (uint)count)
            ctx.Error ??= $"stsd declares {declared} sample entries but contains {count}";
    }

    private static void ReadSampleEntry(Stream ms, BoxHeader e, EntryBuilder eb, Ctx ctx)
    {
        if (e.Type == "encv") eb.Encrypted = true;
        if (!VisualEntries.Contains(e.Type)) return; // audio/text/... entries: fourcc only

        var size = e.ContentEnd - e.ContentStart;
        if (size < 78)
        {
            ctx.Error ??= $"visual sample entry '{SafeType(e.Type)}' is {size} bytes, shorter than the 78-byte visual fields";
            return;
        }
        var scratch = new byte[32];
        var fields = new byte[28];
        ms.Position = e.ContentStart;
        if (ReadFull(ms, fields, 0, 28) == 28)
        {
            eb.Width = BE16(fields, 24);
            eb.Height = BE16(fields, 26);
        }
        if (!ConfigEntries.Contains(e.Type))
        {
            eb.AvcConfigValid = false;
            return;
        }

        // VisualSampleEntry child boxes (avcC/hvcC/sinf) start after the 78-byte visual fields.
        var pos = e.ContentStart + 78;
        while (pos < e.ContentEnd)
        {
            if (!TryReadHeader(ms, pos, e.ContentEnd, scratch, out var c, out var error)) { ctx.Error ??= error; return; }
            switch (c.Type)
            {
                case "avcC":
                    eb.HasAvcC = true;
                    eb.AvcCValid = ReadAvcC(ms, c, ctx, requireParameterSets: e.Type == "avc1");
                    break;
                case "hvcC": eb.HasHvcC = true; break;
                case "sinf": ReadSinf(ms, c, eb, ctx); break;
            }
            pos = c.ContentEnd;
        }
        // avc1 carries its parameter sets in avcC. avc3 may legitimately omit avcC and carry
        // them in band; when avcC is present it still has to be structurally valid.
        eb.AvcConfigValid = (e.Type == "avc3" && !eb.HasAvcC) || (eb.HasAvcC && eb.AvcCValid);
    }

    /// <summary>Validates the bounded AVCDecoderConfigurationRecord inside an avcC box.</summary>
    private static bool ReadAvcC(Stream ms, BoxHeader h, Ctx ctx, bool requireParameterSets)
    {
        var size = h.ContentEnd - h.ContentStart;
        const int maxConfigBytes = 1024 * 1024;
        if (size < 7 || size > maxConfigBytes)
        {
            ctx.Error ??= $"avcC has invalid size {size}";
            return false;
        }
        var buf = new byte[(int)size];
        ms.Position = h.ContentStart;
        if (ReadFull(ms, buf, 0, buf.Length) != buf.Length)
        {
            ctx.Error ??= "truncated avcC configuration";
            return false;
        }
        if (buf[0] != 1 || (buf[4] & 0xFC) != 0xFC || (buf[5] & 0xE0) != 0xE0)
        {
            ctx.Error ??= "avcC has an invalid version or reserved bits";
            return false;
        }
        var offset = 5;
        var spsCount = buf[offset++] & 0x1F;
        if (!ReadParameterSets(buf, ref offset, spsCount))
        {
            ctx.Error ??= "avcC has a truncated sequence-parameter set";
            return false;
        }
        if (offset >= buf.Length)
        {
            ctx.Error ??= "avcC has no picture-parameter-set count";
            return false;
        }
        var ppsCount = buf[offset++];
        if (!ReadParameterSets(buf, ref offset, ppsCount))
        {
            ctx.Error ??= "avcC has a truncated picture-parameter set";
            return false;
        }
        if (requireParameterSets && (spsCount == 0 || ppsCount == 0))
        {
            ctx.Error ??= "avc1 avcC has no SPS/PPS parameter sets";
            return false;
        }
        return true;
    }

    private static bool ReadParameterSets(byte[] buf, ref int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (offset + 2 > buf.Length) return false;
            var length = BE16(buf, offset);
            offset += 2;
            if (length == 0 || offset + length > buf.Length) return false;
            offset += length;
        }
        return true;
    }

    private static void ReadSinf(Stream ms, BoxHeader h, EntryBuilder eb, Ctx ctx)
    {
        eb.Encrypted = true; // a protection scheme box is present, whatever it contains
        var scratch = new byte[32];
        var pos = h.ContentStart;
        while (pos < h.ContentEnd)
        {
            if (!TryReadHeader(ms, pos, h.ContentEnd, scratch, out var c, out var error)) { ctx.Error ??= error; return; }
            var size = c.ContentEnd - c.ContentStart;
            if (c.Type == "frma" && size >= 4)
            {
                var buf = new byte[4];
                ms.Position = c.ContentStart;
                if (ReadFull(ms, buf, 0, 4) == 4) eb.OriginalFormat ??= Ascii(buf, 0);
            }
            else if (c.Type == "schm" && size >= 8)
            {
                var buf = new byte[8];
                ms.Position = c.ContentStart;
                if (ReadFull(ms, buf, 0, 8) == 8) eb.Scheme ??= Ascii(buf, 4); // version/flags, then scheme_type
            }
            pos = c.ContentEnd;
        }
    }

    // ---- small binary readers -----------------------------------------------------------------

    private static int ReadFull(Stream s, byte[] buf, int offset, int count)
    {
        var total = 0;
        while (total < count)
        {
            var n = s.Read(buf, offset + total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static uint BE32(byte[] b, int o) => (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
    private static ulong BE64(byte[] b, int o) => ((ulong)BE32(b, o) << 32) | BE32(b, o + 4);
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static string Ascii(byte[] b, int o) => Encoding.ASCII.GetString(b, o, 4);

    /// <summary>A fourcc safe to embed in log/UI messages: non-printable bytes become '?'.</summary>
    private static string SafeType(string type)
    {
        var chars = type.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] < 0x20 || chars[i] > 0x7E) chars[i] = '?';
        return new string(chars);
    }
}

/// <summary>What to do with an outgoing video, from <see cref="MediaDecision.Decide"/>.</summary>
public enum MediaPreparationAction { Passthrough, Transcode, Fail }

/// <summary>The decision for one outgoing video. Mime/Width/Height/Seconds describe the bytes that
/// would actually be sent: for Passthrough the original file's real container and parser-measured
/// oriented dimensions; for Transcode the H.264 MP4 the transcoder will produce (scaled to the
/// target short side); for Fail nothing is sent and the fields are empty/zero.</summary>
public record MediaDecisionResult(
    MediaPreparationAction Action,
    string Mime,
    int Width,
    int Height,
    int Seconds,
    string Reason);

/// <summary>The passthrough/transcode/fail table for outgoing videos. Passthrough is allowed only
/// for a verified single primary H.264 track: not encrypted, not fragmented, exactly one video
/// track, faststart (moov before mdat), valid nonzero oriented dimensions with short side within
/// the target (480 SD / 720 HD, mirroring MediaCompression.VideoSd/VideoHd), and an acceptable
/// actual container (video/mp4, or video/quicktime when requireMp4 is false). HEVC always
/// transcodes — there is no recipient capability signal. Parser metadata wins over the declared
/// shell values; declared values are only a fallback for transcode scaling. Every outcome carries
/// a concrete reason suitable for logs and UI.</summary>
public static class MediaDecision
{
    /// <summary>Short-side targets, mirroring MediaCompression.VideoSd/VideoHd (kept as own
    /// constants so this file stays free of WinRT dependencies).</summary>
    public const int SdShortSide = 480, HdShortSide = 720;

    public static MediaDecisionResult Decide(string path, int declaredWidth, int declaredHeight, int declaredSeconds, bool hd, bool requireMp4)
    {
        var target = hd ? HdShortSide : SdShortSide;
        if (!File.Exists(path)) return Fail($"file not found: {path}");

        var info = Mp4Parser.Parse(path);
        if (info.Length < 0) return Fail(info.Error ?? "file could not be read");
        var declaredOk = declaredWidth > 0 && declaredHeight > 0;

        if (!info.LooksLikeMp4)
        {
            // Not an ISO-BMFF container at all (GIF, JPEG, WebP, text...). The original bytes must
            // never go out stamped as video/mp4; a transcode produces real MP4 bytes.
            if (info.Length > 0 && declaredOk)
                return Transcode(declaredWidth, declaredHeight, declaredSeconds, target,
                    $"not an MP4 container; transcoding to H.264 MP4 (declared {declaredWidth}x{declaredHeight} used for scaling)");
            return Fail(info.Length == 0
                ? "file is empty"
                : $"not an MP4 container and declared dimensions {declaredWidth}x{declaredHeight} are unusable");
        }

        if (info.Error != null)
        {
            // Structurally an MP4 but corrupt: never send the original bytes through.
            var parserOk = info.Width > 0 && info.Height > 0;
            var w = parserOk ? info.Width : declaredWidth;
            var h = parserOk ? info.Height : declaredHeight;
            if (w > 0 && h > 0)
                return Transcode(w, h, info.Seconds > 0 ? (int)Math.Round(info.Seconds) : declaredSeconds, target,
                    $"corrupt MP4 ({info.Error}); transcode attempt instead of sending the original");
            return Fail($"corrupt MP4 ({info.Error}); no usable dimensions (parser {info.Width}x{info.Height}, declared {declaredWidth}x{declaredHeight})");
        }

        if (info.VideoTracks.Count == 0)
            return Fail($"no video track in {(info.ContainerMime.Length > 0 ? info.ContainerMime : "unknown")} container");

        var track = info.VideoTracks[0];
        if (track.Encrypted || track.Codec == Mp4Codec.Encrypted)
            return Fail($"encrypted video track (scheme {track.Scheme ?? "unknown"}, original format {track.OriginalFormat ?? track.SampleEntry}); protected content cannot be transcoded or sent");

        var reasons = new List<string>();
        if (track.SampleEntryCount != 1) reasons.Add($"{track.SampleEntryCount} sample entries, exactly one required");
        if (track.Codec == Mp4Codec.Hevc) reasons.Add("HEVC always transcodes (no recipient capability signal)");
        else if (track.Codec != Mp4Codec.Avc) reasons.Add($"codec {track.Codec} ({track.SampleEntry}) is not H.264");
        else if (!track.SingleAvcSampleEntry) reasons.Add("AVC sample entry has no valid avcC/in-band configuration");
        if (info.Fragmented) reasons.Add("fragmented MP4 (mvex/moof/mfra)");
        if (info.VideoTracks.Count > 1) reasons.Add($"{info.VideoTracks.Count} video tracks, exactly one required");
        if (!info.FastStart) reasons.Add("moov after mdat (not faststart)");
        var shortSide = Math.Min(info.Width, info.Height);
        if (info.Width <= 0 || info.Height <= 0) reasons.Add($"unusable dimensions {info.Width}x{info.Height}");
        else if (shortSide > target) reasons.Add($"short side {shortSide} exceeds target {target}");
        if (info.ContainerMime == "video/quicktime")
        {
            if (requireMp4) reasons.Add("QuickTime container refused (requireMp4)");
        }
        else if (info.ContainerMime != "video/mp4")
        {
            reasons.Add($"container '{info.ContainerMime}' is not video/mp4");
        }

        if (reasons.Count == 0 && track.SingleAvcSampleEntry)
            return new MediaDecisionResult(MediaPreparationAction.Passthrough, info.ContainerMime,
                info.Width, info.Height, (int)Math.Round(info.Seconds),
                $"verified single-track H.264 {info.ContainerMime}, faststart, {info.Width}x{info.Height}, short side {shortSide} <= {target}");

        var scaleFromParser = info.Width > 0 && info.Height > 0;
        var sw = scaleFromParser ? info.Width : declaredWidth;
        var sh = scaleFromParser ? info.Height : declaredHeight;
        if (sw <= 0 || sh <= 0)
            return Fail($"{string.Join("; ", reasons)}; no usable dimensions (parser {info.Width}x{info.Height}, declared {declaredWidth}x{declaredHeight})");
        var secs = info.Seconds > 0 ? (int)Math.Round(info.Seconds) : declaredSeconds;
        return Transcode(sw, sh, secs, target, string.Join("; ", reasons));
    }

    private static MediaDecisionResult Fail(string reason) => new(MediaPreparationAction.Fail, "", 0, 0, 0, reason);

    /// <summary>The transcode output is always an H.264 MP4 scaled so its short side fits the
    /// target, with even dimensions like MediaCompression.VideoAsync produces.</summary>
    private static MediaDecisionResult Transcode(int width, int height, int seconds, int target, string reason)
    {
        var shortSide = Math.Min(width, height);
        var scale = shortSide > target ? (double)target / shortSide : 1.0;
        var w = Math.Max(2, (int)Math.Round(width * scale / 2.0) * 2);
        var h = Math.Max(2, (int)Math.Round(height * scale / 2.0) * 2);
        return new MediaDecisionResult(MediaPreparationAction.Transcode, "video/mp4", w, h, seconds,
            $"{reason}; transcode to H.264 MP4 at {w}x{h}");
    }
}

/// <summary>The outcome of a completed media preparation, for the MediaCompression integration:
/// what actually happened to the file, not just what was decided.</summary>
public enum MediaPreparationOutcome { Passthrough, Transcoded, Failed }

/// <summary>The result MediaCompression hands back after preparing an outgoing video: the path of
/// the bytes to send (the original for Passthrough, the transcoded file for Transcoded), their real
/// MIME and oriented dimensions/seconds, and a concrete reason — especially for Failed, which the
/// bubble shows and the log keeps instead of silently falling back to another send path.</summary>
public record MediaPreparationResult(
    MediaPreparationOutcome Outcome,
    string Path,
    string Mime,
    int Width,
    int Height,
    int Seconds,
    string Reason);

/// <summary>Validates the bytes a transcoder actually wrote before they can be sent. Kept free of
/// WinRT so the app-owned fixtures exercise the same inspection as VideoAsync and GifAsync.</summary>
public static class MediaPreparationInspector
{
    public static MediaPreparationResult InspectTranscoded(string path, string reason)
    {
        var info = Mp4Parser.Parse(path);
        if (info.Error is not null) return Failed($"transcoded output is not a readable MP4 ({info.Error})");
        if (info.ContainerMime != "video/mp4") return Failed($"transcoded output has container '{info.ContainerMime}', not video/mp4");
        if (!info.FastStart) return Failed("transcoded output is not faststart (moov follows mdat)");
        if (info.Fragmented) return Failed("transcoded output is fragmented (mvex/moof/mfra)");
        if (info.VideoTracks.Count != 1) return Failed($"transcoded output has {info.VideoTracks.Count} video tracks, expected one");
        var track = info.VideoTracks[0];
        if (track.Encrypted || track.Codec != Mp4Codec.Avc || !track.SingleAvcSampleEntry || track.SampleEntryCount != 1)
            return Failed($"transcoded output is {track.Codec} ({track.SampleEntry}) with {track.SampleEntryCount} sample entries, not one verified unencrypted H.264 description");
        if (info.Width <= 0 || info.Height <= 0) return Failed($"transcoded output has unusable dimensions {info.Width}x{info.Height}");
        var seconds = info.Seconds > 0 ? (int)Math.Round(info.Seconds) : 0;
        var duration = info.Seconds > 0 ? "" : "; the output container reports no duration";
        return new(MediaPreparationOutcome.Transcoded, path, "video/mp4", info.Width, info.Height, seconds,
            $"{reason}; verified faststart transcoded H.264 MP4 at {info.Width}x{info.Height}{duration}");
    }

    private static MediaPreparationResult Failed(string reason) =>
        new(MediaPreparationOutcome.Failed, "", "", 0, 0, 0, reason);
}
