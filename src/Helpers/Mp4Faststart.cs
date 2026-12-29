using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WhatsAppNative.Helpers;

/// <summary>
/// Moves a simple, nonfragmented MP4's trailing moov box in front of its mdat without re-encoding.
/// Only the chunk-offset tables change: media payload bytes and the file length stay identical.
/// Known fragment, external-reference and absolute-offset boxes at walked levels are refused. Only
/// the Microsoft muxer's top-level numeric version UUID is accepted; UUIDs at walked moov levels are
/// refused. Opaque nested metadata is copied without interpretation, so the proven input is the
/// observed Microsoft muxer layout rather than arbitrary MP4 files.
/// </summary>
public static class Mp4Faststart
{
    private const int MaxMoovContentBytes = 32 * 1024 * 1024;
    private const int CopyBufferBytes = 128 * 1024;

    private static readonly HashSet<string> TopLevelTypes = new()
    { "ftyp", "free", "skip", "wide", "uuid", "mdat", "moov" };

    // Raw UUID bytes read from the diagnosed Microsoft output, not Guid.ToByteArray's mixed-endian
    // form. The payload is a length-prefixed numeric version such as "10.0.26300.0", with no media
    // offsets; arbitrary UUID payloads are not safe to move.
    private static readonly byte[] MicrosoftVersionUuidUserType =
    {
        0x5C, 0xA7, 0x08, 0xFB, 0x32, 0x8E, 0x42, 0x05,
        0xA8, 0x61, 0x65, 0x0E, 0xCA, 0x0A, 0x95, 0x96,
    };

    private static readonly HashSet<string> ContainerTypes = new()
    { "moov", "trak", "mdia", "minf", "stbl", "dinf", "edts", "udta" };

    private static readonly HashSet<string> FragmentTypes = new()
    { "mvex", "moof", "traf", "trun", "tfhd", "tfdt", "mfra" };

    // These can carry absolute media offsets outside stco/co64. Handling them correctly needs
    // their own layout rules, so a simple faststart remux refuses them explicitly.
    private static readonly HashSet<string> OtherOffsetTypes = new()
    { "iloc", "sidx", "ssix", "prft" };

    private readonly record struct Box(string Type, long Start, long ContentStart, long End, bool SizeZero)
    {
        public long Length => End - Start;
    }

    private sealed class PatchContext
    {
        public long MdatContentStart;
        public long MdatEnd;
        public ulong Delta;
        public int ChunkTables;
        public int ChunkOffsets;
        public int DataReferences;
    }

    /// <summary>
    /// Remuxes <paramref name="source"/> into a new <paramref name="destination"/>. The source is
    /// never modified. An existing destination is never overwritten, and an incomplete new output
    /// is deleted on failure. InvalidDataException describes every unsupported or corrupt layout.
    /// </summary>
    public static void Remux(string source, string destination, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var parsed = Mp4Parser.Parse(source);
        if (parsed.Error is not null)
            throw new InvalidDataException($"cannot remux an unreadable MP4 ({parsed.Error})");
        if (parsed.Fragmented)
            throw new InvalidDataException("cannot remux a fragmented MP4");
        if (parsed.FastStart)
            throw new InvalidDataException("MP4 is already faststart");

        var created = false;
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            var scratch = new byte[16];
            var boxes = ReadTopLevel(input, scratch, cancel);
            var moov = default(Box);
            var mdat = default(Box);
            var moovCount = 0;
            var mdatCount = 0;
            foreach (var box in boxes)
            {
                if (box.Type == "moov") { moov = box; moovCount++; }
                if (box.Type == "mdat") { mdat = box; mdatCount++; }
            }
            if (moovCount != 1 || mdatCount != 1)
                throw new InvalidDataException($"faststart remux requires one moov and one mdat, found {moovCount} and {mdatCount}");
            if (moov.Start < mdat.Start)
                throw new InvalidDataException("MP4 is already faststart");
            if (moov.SizeZero || mdat.SizeZero)
                throw new InvalidDataException("size-zero moov/mdat boxes cannot be reordered safely");
            if (moov.End - moov.ContentStart > MaxMoovContentBytes)
                throw new InvalidDataException($"moov metadata exceeds the {MaxMoovContentBytes / (1024 * 1024)} MiB remux cap");

            var moovBytes = new byte[checked((int)moov.Length)];
            input.Position = moov.Start;
            if (ReadFull(input, moovBytes, 0, moovBytes.Length) != moovBytes.Length)
                throw new EndOfStreamException("truncated moov while preparing the faststart remux");

            var context = new PatchContext
            {
                MdatContentStart = mdat.ContentStart,
                MdatEnd = mdat.End,
                Delta = (ulong)moov.Length,
            };
            using (var moovStream = new MemoryStream(moovBytes, writable: true))
                PatchMoov(moovStream, scratch, context, cancel);
            if (context.DataReferences == 0)
                throw new InvalidDataException("faststart remux found no self-contained data-reference table");
            if (context.ChunkTables == 0 || context.ChunkOffsets == 0)
                throw new InvalidDataException("faststart remux found no chunk offsets to adjust");

            var copyBuffer = new byte[CopyBufferBytes];
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                foreach (var box in boxes)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (box.Start == moov.Start) continue;
                    if (box.Start == mdat.Start)
                    {
                        output.Write(moovBytes, 0, moovBytes.Length);
                        cancel.ThrowIfCancellationRequested();
                    }
                    CopyBox(input, output, box, copyBuffer, cancel);
                }
                if (output.Length != input.Length)
                    throw new InvalidDataException($"faststart remux changed the file length from {input.Length} to {output.Length}");
            }
        }
        catch
        {
            if (created) TryDelete(destination);
            throw;
        }
    }

    private static List<Box> ReadTopLevel(Stream input, byte[] scratch, CancellationToken cancel)
    {
        var boxes = new List<Box>();
        long pos = 0;
        while (pos < input.Length)
        {
            cancel.ThrowIfCancellationRequested();
            if (!TryReadBox(input, pos, input.Length, scratch, out var box, out var error))
                throw new InvalidDataException(error);
            if (!TopLevelTypes.Contains(box.Type))
                throw new InvalidDataException($"top-level box '{SafeType(box.Type)}' is not supported by the faststart remux");
            if (FragmentTypes.Contains(box.Type) || OtherOffsetTypes.Contains(box.Type))
                throw new InvalidDataException($"top-level box '{SafeType(box.Type)}' carries unsupported fragment/offset metadata");
            if (box.Type == "uuid") ValidateMicrosoftVersionUuid(input, box, scratch);
            boxes.Add(box);
            pos = box.End;
        }
        return boxes;
    }

    private static void ValidateMicrosoftVersionUuid(Stream input, Box box, byte[] scratch)
    {
        input.Position = box.ContentStart - 16;
        if (ReadFull(input, scratch, 0, 16) != 16)
            throw new EndOfStreamException("truncated top-level UUID user type");
        for (var i = 0; i < MicrosoftVersionUuidUserType.Length; i++)
            if (scratch[i] != MicrosoftVersionUuidUserType[i])
                throw new InvalidDataException("top-level UUID is not the Microsoft muxer's version metadata");

        var size = box.End - box.ContentStart;
        if (size < 5 || size > 256)
            throw new InvalidDataException($"Microsoft version UUID has an unsupported payload size {size}");
        var payload = new byte[(int)size];
        input.Position = box.ContentStart;
        if (ReadFull(input, payload, 0, payload.Length) != payload.Length)
            throw new EndOfStreamException("truncated Microsoft version UUID payload");
        var textLength = BE32(payload, 0);
        if (textLength != (uint)(payload.Length - 4) ||
            !System.Version.TryParse(Encoding.ASCII.GetString(payload, 4, payload.Length - 4), out _))
            throw new InvalidDataException("Microsoft version UUID payload is not a length-prefixed numeric version");
    }

    private static void PatchMoov(Stream moov, byte[] scratch, PatchContext context, CancellationToken cancel)
    {
        if (!TryReadBox(moov, 0, moov.Length, scratch, out var root, out var error) || root.Type != "moov" || root.End != moov.Length)
            throw new InvalidDataException(error ?? "invalid moov header");
        WalkBoxes(moov, root.ContentStart, root.End, root.Type, scratch, context, cancel);
    }

    private static void WalkBoxes(Stream moov, long start, long end, string parent, byte[] scratch,
        PatchContext context, CancellationToken cancel)
    {
        var pos = start;
        while (pos < end)
        {
            cancel.ThrowIfCancellationRequested();
            if (!TryReadBox(moov, pos, end, scratch, out var box, out var error))
                throw new InvalidDataException(error);
            if (FragmentTypes.Contains(box.Type))
                throw new InvalidDataException($"fragment box '{SafeType(box.Type)}' is not supported by the faststart remux");
            if (OtherOffsetTypes.Contains(box.Type))
                throw new InvalidDataException($"box '{SafeType(box.Type)}' carries absolute offsets outside stco/co64");

            switch (box.Type)
            {
                case "uuid":
                    throw new InvalidDataException("UUID boxes inside moov are not supported by the faststart remux");
                case "stco":
                case "co64":
                    if (parent != "stbl")
                        throw new InvalidDataException($"chunk-offset box '{box.Type}' appears under '{SafeType(parent)}', not stbl");
                    PatchChunkOffsets(moov, box, scratch, context, cancel);
                    break;
                case "dref":
                    if (parent != "dinf")
                        throw new InvalidDataException($"data-reference box appears under '{SafeType(parent)}', not dinf");
                    ValidateDataReferences(moov, box, scratch, cancel);
                    context.DataReferences++;
                    break;
                case "meta":
                    if (box.End - box.ContentStart < 4)
                        throw new InvalidDataException("meta box is shorter than its full-box header");
                    WalkBoxes(moov, box.ContentStart + 4, box.End, box.Type, scratch, context, cancel);
                    break;
                default:
                    if (ContainerTypes.Contains(box.Type))
                        WalkBoxes(moov, box.ContentStart, box.End, box.Type, scratch, context, cancel);
                    break;
            }
            pos = box.End;
        }
    }

    private static void ValidateDataReferences(Stream moov, Box box, byte[] scratch, CancellationToken cancel)
    {
        var size = box.End - box.ContentStart;
        if (size < 8)
            throw new InvalidDataException("dref box is shorter than its full-box header and entry count");
        moov.Position = box.ContentStart;
        if (ReadFull(moov, scratch, 0, 8) != 8)
            throw new EndOfStreamException("truncated dref header");
        var count = BE32(scratch, 4);
        if (count == 0 || (ulong)count > (ulong)(size - 8) / 8)
            throw new InvalidDataException($"dref declares an impossible entry count {count}");

        var pos = box.ContentStart + 8;
        for (uint i = 0; i < count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            if (!TryReadBox(moov, pos, box.End, scratch, out var entry, out var error))
                throw new InvalidDataException(error);
            if (entry.Type != "url " || entry.End - entry.ContentStart < 4)
                throw new InvalidDataException($"data reference '{SafeType(entry.Type)}' is not a self-contained URL entry");
            moov.Position = entry.ContentStart;
            if (ReadFull(moov, scratch, 0, 4) != 4)
                throw new EndOfStreamException("truncated data-reference flags");
            if ((BE32(scratch, 0) & 0x00FFFFFFu & 1u) == 0)
                throw new InvalidDataException("external data references are not supported by the faststart remux");
            pos = entry.End;
        }
        if (pos != box.End)
            throw new InvalidDataException("dref entry count does not match its contents");
    }

    private static void PatchChunkOffsets(Stream moov, Box box, byte[] scratch, PatchContext context,
        CancellationToken cancel)
    {
        var size = box.End - box.ContentStart;
        if (size < 8)
            throw new InvalidDataException($"{box.Type} box is shorter than its full-box header and entry count");
        moov.Position = box.ContentStart;
        if (ReadFull(moov, scratch, 0, 8) != 8)
            throw new EndOfStreamException($"truncated {box.Type} header");
        var count = BE32(scratch, 4);
        var step = box.Type == "stco" ? 4 : 8;
        if (size != 8 + (long)count * step)
            throw new InvalidDataException($"{box.Type} declares {count} entries but its size is {size} bytes");

        context.ChunkTables++;
        for (uint i = 0; i < count; i++)
        {
            if ((i & 0xFF) == 0) cancel.ThrowIfCancellationRequested();
            var at = box.ContentStart + 8 + (long)i * step;
            moov.Position = at;
            if (ReadFull(moov, scratch, 0, step) != step)
                throw new EndOfStreamException($"truncated {box.Type} entry {i}");
            var oldOffset = step == 4 ? BE32(scratch, 0) : BE64(scratch, 0);
            if (oldOffset < (ulong)context.MdatContentStart || oldOffset >= (ulong)context.MdatEnd)
                throw new InvalidDataException($"{box.Type} entry {i} offset {oldOffset} lies outside the single mdat payload");

            ulong newOffset;
            try
            {
                newOffset = checked(oldOffset + context.Delta);
            }
            catch (OverflowException e)
            {
                throw new InvalidDataException($"{box.Type} entry {i} overflows when adjusted for faststart", e);
            }
            if (newOffset > long.MaxValue || (step == 4 && newOffset > uint.MaxValue))
                throw new InvalidDataException($"{box.Type} entry {i} offset {newOffset} does not fit its table or the output file");

            if (step == 4) WriteBE32(scratch, 0, (uint)newOffset);
            else WriteBE64(scratch, 0, newOffset);
            moov.Position = at;
            moov.Write(scratch, 0, step);
            context.ChunkOffsets++;
        }
    }

    private static void CopyBox(Stream input, Stream output, Box box, byte[] buffer, CancellationToken cancel)
    {
        input.Position = box.Start;
        var remaining = box.Length;
        while (remaining > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) throw new EndOfStreamException($"truncated '{SafeType(box.Type)}' box during remux");
            output.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    private static bool TryReadBox(Stream stream, long pos, long end, byte[] scratch, out Box box, out string? error)
    {
        box = default;
        error = null;
        var available = end - pos;
        if (available < 8)
        {
            error = $"truncated box header at offset {pos} ({available} bytes left)";
            return false;
        }
        stream.Position = pos;
        if (ReadFull(stream, scratch, 0, 8) != 8)
        {
            error = $"truncated box header at offset {pos}";
            return false;
        }
        var size32 = BE32(scratch, 0);
        var type = Ascii(scratch, 4);
        long headerSize = 8;
        ulong boxSize = size32;
        if (size32 == 1)
        {
            if (available < 16)
            {
                error = $"truncated largesize at offset {pos}";
                return false;
            }
            if (ReadFull(stream, scratch, 0, 8) != 8)
            {
                error = $"truncated largesize at offset {pos}";
                return false;
            }
            boxSize = BE64(scratch, 0);
            headerSize = 16;
        }
        if (type == "uuid") headerSize += 16;
        if (available < headerSize)
        {
            error = $"truncated {SafeType(type)} header at offset {pos}";
            return false;
        }

        long contentEnd;
        if (size32 == 0)
        {
            contentEnd = end;
        }
        else
        {
            if (boxSize < (ulong)headerSize)
            {
                error = $"box '{SafeType(type)}' at {pos} has size {boxSize} smaller than its header {headerSize}";
                return false;
            }
            if (boxSize > (ulong)(end - pos))
            {
                error = $"box '{SafeType(type)}' at {pos} declares {boxSize} bytes past the end {end}";
                return false;
            }
            contentEnd = pos + (long)boxSize;
        }
        box = new Box(type, pos, pos + headerSize, contentEnd, size32 == 0);
        return true;
    }

    private static int ReadFull(Stream stream, byte[] buffer, int offset, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, offset + total, count - total);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    private static uint BE32(byte[] bytes, int offset) =>
        (uint)((bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3]);

    private static ulong BE64(byte[] bytes, int offset) => ((ulong)BE32(bytes, offset) << 32) | BE32(bytes, offset + 4);

    private static void WriteBE32(byte[] bytes, int offset, uint value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
    }

    private static void WriteBE64(byte[] bytes, int offset, ulong value)
    {
        WriteBE32(bytes, offset, (uint)(value >> 32));
        WriteBE32(bytes, offset + 4, (uint)value);
    }

    private static string Ascii(byte[] bytes, int offset) => Encoding.ASCII.GetString(bytes, offset, 4);

    private static string SafeType(string type)
    {
        var chars = type.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] < 0x20 || chars[i] > 0x7E) chars[i] = '?';
        return new string(chars);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* preserve the original failure */ }
    }
}
