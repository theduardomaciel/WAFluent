#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace WhatsAppNative.Helpers;

/// <summary>The outcome of <see cref="Mp4InfoTests.Run"/>: a human-readable report plus the
/// pass/fail counts, so a console harness can print it and exit nonzero on any failure.</summary>
public record Mp4TestReport(string Report, int Passed, int Failed);

/// <summary>Pure synthetic fixture suite for <see cref="Mp4Parser"/> and <see cref="MediaDecision"/>,
/// no WinRT: every fixture is a tiny hand-built box tree written to a temp file, and the temp
/// directory is deleted afterwards. Run from a plain console harness (or WAFLUENT_SELFTEST=mp4);
/// returns a report instead of throwing.</summary>
public static class Mp4InfoTests
{
    public static Mp4TestReport Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wafluent-mp4-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        var passed = 0;
        var failed = 0;
        try
        {
            foreach (var (name, body) in Cases())
            {
                try
                {
                    body(dir);
                    lines.Add("PASS " + name);
                    passed++;
                }
                catch (Exception ex)
                {
                    lines.Add("FAIL " + name + ": " + ex.Message);
                    failed++;
                }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
        lines.Add($"{passed} passed, {failed} failed");
        return new Mp4TestReport(string.Join(Environment.NewLine, lines), passed, failed);
    }

    private static IEnumerable<(string Name, Action<string> Body)> Cases()
    {
        yield return ("faststart avc1 passes through with parser metadata", dir =>
        {
            var path = WriteFile(dir, "faststart.mp4",
                Ftyp("isom", "isom", "iso2", "avc1", "mp41"),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[64]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Check(info.LooksLikeMp4, "looks like mp4");
            Eq("video/mp4", info.ContainerMime, "mime");
            Eq("isom", info.MajorBrand, "major brand");
            Eq(4, info.CompatibleBrands.Count, "compatible brand count");
            Check(info.CompatibleBrands.Contains("avc1"), "compatible brands list");
            Check(info.FastStart, "faststart");
            Check(!info.Fragmented, "not fragmented");
            Eq(1, info.VideoTracks.Count, "video track count");
            var t = info.VideoTracks[0];
            Eq(Mp4Codec.Avc, t.Codec, "codec");
            Eq("avc1", t.SampleEntry, "sample entry");
            Check(t.HasAvcC && !t.HasHvcC, "avcC presence noted");
            Check(!t.Encrypted, "not encrypted");
            Eq(640, t.Width, "stored width");
            Eq(360, t.Height, "stored height");
            Eq(0, t.Rotation, "rotation");
            Eq(640, t.OrientedWidth, "oriented width");
            Eq(360, t.OrientedHeight, "oriented height");
            Eq(2.0, t.Seconds, "seconds");
            Eq(640, info.Width, "info width");
            Eq(360, info.Height, "info height");

            // Declared shell values are wrong on purpose: the parser must win.
            var d = MediaDecision.Decide(path, 9999, 9999, 77, hd: false, requireMp4: true);
            Eq(MediaPreparationAction.Passthrough, d.Action, "action");
            Eq("video/mp4", d.Mime, "decision mime");
            Eq(640, d.Width, "decision width");
            Eq(360, d.Height, "decision height");
            Eq(2, d.Seconds, "decision seconds");
            Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(path, 0, 0, 0, hd: true, requireMp4: false).Action, "hd action");
        });

        yield return ("moov after mdat over 1 MiB is not faststart", dir =>
        {
            var big = new byte[1024 * 1024 + 13];
            for (var i = 0; i < big.Length; i++) big[i] = (byte)(i * 7 + 3); // deterministic pattern
            var path = WriteFile(dir, "late-moov.mp4",
                Ftyp("isom", "isom"),
                Box("mdat", big),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC())));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq(1, info.VideoTracks.Count, "moov found after >1 MiB mdat (whole-file walk)");
            Check(!info.FastStart, "not faststart");
            var d = MediaDecision.Decide(path, 640, 360, 2, hd: false, requireMp4: false);
            Eq(MediaPreparationAction.Transcode, d.Action, "action");
            Check(d.Reason.Contains("moov after mdat"), "reason mentions faststart: " + d.Reason);
            Eq("video/mp4", d.Mime, "transcode output mime");
            Eq(640, d.Width, "width");
            Eq(360, d.Height, "height");
        });

        yield return ("avc3 classifies as AVC without avcC", dir =>
        {
            var path = WriteFile(dir, "avc3.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "avc3", 640, 360, 1000, 2000)),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            var t = info.VideoTracks[0];
            Eq(Mp4Codec.Avc, t.Codec, "codec from fourcc alone");
            Check(!t.HasAvcC, "avcC absence noted, not required");
            Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "action");
        });

        yield return ("hvc1 HEVC never passes through", dir =>
        {
            var path = WriteFile(dir, "hvc1.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "hvc1", 640, 360, 1000, 2000, entryChildren: HvcC())),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            var t = info.VideoTracks[0];
            Eq(Mp4Codec.Hevc, t.Codec, "codec");
            Check(t.HasHvcC && !t.HasAvcC, "hvcC presence noted");
            foreach (var hd in new[] { false, true })
            {
                var d = MediaDecision.Decide(path, 640, 360, 2, hd, requireMp4: false);
                Eq(MediaPreparationAction.Transcode, d.Action, "HEVC transcodes (hd=" + hd + ")");
                Check(d.Reason.Contains("HEVC"), "reason: " + d.Reason);
            }
        });

        yield return ("hev1 HEVC never passes through", dir =>
        {
            var path = WriteFile(dir, "hev1.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 320, 240, "hev1", 320, 240, 1000, 1000)),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq(Mp4Codec.Hevc, info.VideoTracks[0].Codec, "codec");
            Eq(MediaPreparationAction.Transcode, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "action");
        });

        yield return ("fragmented fMP4 with empty sample tables transcodes", dir =>
        {
            var trak = Box("trak",
                Tkhd(1, 640, 360),
                Box("mdia", Mdhd(1000, 0), Hdlr("vide"),
                    Box("minf", Box("stbl",
                        Stsd(VisualEntry("avc1", 640, 360, AvcC())),
                        EmptySampleTables()))));
            var path = WriteFile(dir, "fmp4.mp4",
                Ftyp("iso5", "iso5", "dash"),
                Box("moov", Box("mvex"), trak),
                Box("moof"),
                Box("mdat", new byte[32]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Check(info.Fragmented, "fragmented via mvex/moof");
            Check(info.FastStart, "faststart");
            Eq(1, info.VideoTracks.Count, "video track count");
            Eq(Mp4Codec.Avc, info.VideoTracks[0].Codec, "codec");
            var d = MediaDecision.Decide(path, 640, 360, 2, false, false);
            Eq(MediaPreparationAction.Transcode, d.Action, "action");
            Check(d.Reason.Contains("fragmented"), "reason: " + d.Reason);
            var inspected = MediaPreparationInspector.InspectTranscoded(path, "fixture");
            Eq(MediaPreparationOutcome.Failed, inspected.Outcome, "strict inspection rejects fragmented output");
            Check(inspected.Reason.Contains("fragmented"), "inspection reason: " + inspected.Reason);
        });

        yield return ("sound track before video still passes through", dir =>
        {
            var path = WriteFile(dir, "sound-first.mp4",
                Ftyp("isom", "isom"),
                Box("moov",
                    SoundTrak(1),
                    VideoTrak(2, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq(1, info.VideoTracks.Count, "only the vide handler track counts");
            Eq(2u, info.VideoTracks[0].TrackId, "primary is the video track");
            Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "action");
        });

        yield return ("multiple video tracks are preserved and transcode", dir =>
        {
            var path = WriteFile(dir, "multi.mp4",
                Ftyp("isom", "isom"),
                Box("moov",
                    VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC()),
                    VideoTrak(2, 320, 240, "avc1", 320, 240, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq(2, info.VideoTracks.Count, "both tracks preserved");
            Eq(1u, info.VideoTracks[0].TrackId, "primary first");
            Eq(640, info.Width, "primary dimensions");
            var d = MediaDecision.Decide(path, 9999, 9999, 77, false, false);
            Eq(MediaPreparationAction.Transcode, d.Action, "action");
            Check(d.Reason.Contains("2 video tracks"), "reason: " + d.Reason);
            Eq(640, d.Width, "parser dimensions win over declared for transcode scaling");
            Eq(360, d.Height, "parser dimensions win over declared for transcode scaling");
            Eq(2, d.Seconds, "parser seconds win over declared");
        });

        yield return ("vp8/vp9/av1/mp4v/unknown codecs classify and transcode", dir =>
        {
            var codecs = new (string Fourcc, Mp4Codec Codec)[]
            {
                ("vp08", Mp4Codec.Vp8), ("vp09", Mp4Codec.Vp9), ("av01", Mp4Codec.Av1),
                ("mp4v", Mp4Codec.Mpeg4Part2), ("xyz1", Mp4Codec.Unknown),
            };
            foreach (var (fourcc, codec) in codecs)
            {
                var path = WriteFile(dir, "codec-" + fourcc + ".mp4",
                    Ftyp("isom", "isom"),
                    Box("moov", VideoTrak(1, 640, 360, fourcc, 640, 360, 1000, 2000)),
                    Box("mdat", new byte[16]));
                var info = Mp4Parser.Parse(path);
                Eq(null, info.Error, "error " + fourcc);
                Eq(codec, info.VideoTracks[0].Codec, "codec " + fourcc);
                var d = MediaDecision.Decide(path, 640, 360, 2, false, false);
                Eq(MediaPreparationAction.Transcode, d.Action, "non-AVC never passes through: " + fourcc);
                Check(d.Reason.Contains("not H.264"), "reason: " + d.Reason);
            }
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(Path.Combine(dir, "missing.mp4"), 640, 360, 2, false, false).Action,
                "missing file fails");
        });

        yield return ("fourcc decoys in mdat/free/xml do not count", dir =>
        {
            var decoy = Concat(Ascii4("avc1"), Ascii4("avcC"), Ascii4("moov"), Ascii4("vide"), BE32(64), Ascii4("trak"));
            var pathA = WriteFile(dir, "decoys-a.mp4",
                Ftyp("isom", "isom"),
                Box("free", decoy),
                Box("mdat", decoy),
                Box("xml ", Ascii4("<rdf avc1 hvc1 vide moov>")),
                Box("moov", SoundTrak(1)));
            var infoA = Mp4Parser.Parse(pathA);
            Eq(null, infoA.Error, "error a");
            Eq(0, infoA.VideoTracks.Count, "decoys created no tracks");
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(pathA, 640, 360, 2, false, false).Action, "no video track fails");

            var pathB = WriteFile(dir, "decoys-b.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "hvc1", 640, 360, 1000, 2000, entryChildren: HvcC())),
                Box("mdat", decoy));
            var infoB = Mp4Parser.Parse(pathB);
            Eq(null, infoB.Error, "error b");
            Eq(Mp4Codec.Hevc, infoB.VideoTracks[0].Codec, "mdat avc1 decoy did not override the real hvc1 entry");
        });

        yield return ("largesize, size-zero and uuid boxes walk correctly", dir =>
        {
            var userType = new byte[16];
            for (var i = 0; i < 16; i++) userType[i] = (byte)(0xA0 + i);
            var path = WriteFile(dir, "extended.mp4",
                Ftyp("isom", "isom"),
                Box64("free", new byte[32]),
                UuidBox(userType, new byte[24]),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC())),
                Box0("mdat", new byte[48])); // size==0 runs to EOF: must be the last box
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq(1, info.VideoTracks.Count, "video track count");
            Check(info.FastStart, "faststart");
            Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "action");

            // A size-zero box swallows everything after it: this moov is mdat payload, not a box.
            var path2 = WriteFile(dir, "zero-swallow.mp4",
                Ftyp("isom", "isom"),
                Box0("mdat", new byte[32]),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000)));
            var info2 = Mp4Parser.Parse(path2);
            Check(info2.Error != null, "moov inside a size-zero mdat is not found: " + info2.Error);
            Check(info2.LooksLikeMp4, "still looks like mp4");
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(path2, 0, 0, 0, false, false).Action, "corrupt with no declared dims fails");
        });

        yield return ("encv with sinf/frma/schm is encrypted", dir =>
        {
            var path = WriteFile(dir, "encrypted.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "encv", 640, 360, 1000, 2000, entryChildren: Sinf("avc1", "cenc"))),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            var t = info.VideoTracks[0];
            Eq(Mp4Codec.Encrypted, t.Codec, "codec");
            Check(t.Encrypted, "encrypted flag");
            Eq("avc1", t.OriginalFormat, "frma original format");
            Eq("cenc", t.Scheme, "schm scheme");
            var d = MediaDecision.Decide(path, 640, 360, 2, false, false);
            Eq(MediaPreparationAction.Fail, d.Action, "encrypted never passes through");
            Check(d.Reason.Contains("encrypted"), "reason: " + d.Reason);
        });

        yield return ("HEIC pict handler is not a video track", dir =>
        {
            var path = WriteFile(dir, "image.heic",
                Ftyp("heic", "mif1", "heic"),
                Box("moov", PictTrak(1, "hvc1", HvcC())),
                Box("mdat", new byte[32]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq("image/heic", info.ContainerMime, "mime");
            Eq(0, info.VideoTracks.Count, "pict handler with an hvc1 entry is not video");
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(path, 1920, 1080, 0, false, false).Action, "no video track fails");
        });

        yield return ("AVIF pict handler is not a video track", dir =>
        {
            var path = WriteFile(dir, "image.avif",
                Ftyp("avif", "avif", "mif1"),
                Box("moov", PictTrak(1, "av01")),
                Box("mdat", new byte[32]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq("image/avif", info.ContainerMime, "mime");
            Eq(0, info.VideoTracks.Count, "pict handler with an av01 entry is not video");
        });

        yield return ("generic HEIF brands use compatible brands", dir =>
        {
            var avif = WriteFile(dir, "generic-avif.heif",
                Ftyp("mif1", "avif", "mif1"),
                Box("moov", PictTrak(1, "av01")), Box("mdat", new byte[32]));
            Eq("image/avif", Mp4Parser.Parse(avif).ContainerMime, "compatible avif wins over generic mif1");

            var generic = WriteFile(dir, "generic.heif",
                Ftyp("mif1", "mif1"),
                Box("moov", PictTrak(1, "hvc1", HvcC())), Box("mdat", new byte[32]));
            Eq("image/heif", Mp4Parser.Parse(generic).ContainerMime, "unknown generic HEIF coding is not called HEIC");

            var video = WriteFile(dir, "video-with-image-brand.mp4",
                Ftyp("mp41", "avif"),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            Eq("video/mp4", Mp4Parser.Parse(video).ContainerMime, "an explicit video major is not overridden by a compatible image brand");
            Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(video, 0, 0, 0, false, false).Action, "the explicit video major still passes through");
        });

        yield return ("QuickTime without ftyp keeps its real MIME", dir =>
        {
            var path = WriteFile(dir, "legacy.mov",
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Check(info.LooksLikeMp4, "looks like mp4");
            Eq("video/quicktime", info.ContainerMime, "mime");
            Check(info.FastStart, "faststart");

            var allow = MediaDecision.Decide(path, 0, 0, 0, hd: false, requireMp4: false);
            Eq(MediaPreparationAction.Passthrough, allow.Action, "quicktime allowed when requireMp4=false");
            Eq("video/quicktime", allow.Mime, "passthrough never stamps the original video/mp4");
            Eq(640, allow.Width, "width");

            var refuse = MediaDecision.Decide(path, 0, 0, 0, hd: false, requireMp4: true);
            Eq(MediaPreparationAction.Transcode, refuse.Action, "requireMp4 forces transcode");
            Check(refuse.Reason.Contains("requireMp4"), "reason: " + refuse.Reason);
        });

        yield return ("box declaring past EOF is rejected", dir =>
        {
            var path = WriteFile(dir, "lying-ftyp.mp4", Concat(BE32(1000), Ascii4("ftyp"), Ascii4("isom"), BE32(0)));
            var info = Mp4Parser.Parse(path);
            Check(info.Error != null, "error set");
            Check(info.LooksLikeMp4, "ftyp peek still marks it mp4");
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "corrupt with no dims fails");
            var d2 = MediaDecision.Decide(path, 640, 360, 2, false, false);
            Eq(MediaPreparationAction.Transcode, d2.Action, "corrupt with declared dims transcodes");
            Check(d2.Action != MediaPreparationAction.Passthrough, "never passes the original through");
        });

        yield return ("huge largesize is rejected without allocation", dir =>
        {
            var path = WriteFile(dir, "huge-largesize.mp4",
                Ftyp("isom", "isom"),
                Concat(BE32(1), Ascii4("free"), BE64(ulong.MaxValue)));
            var info = Mp4Parser.Parse(path);
            Check(info.Error != null, "error set: " + info.Error);
            Check(info.LooksLikeMp4, "looks like mp4");
            Eq(0, info.VideoTracks.Count, "no tracks");
            Check(MediaDecision.Decide(path, 0, 0, 0, false, false).Action != MediaPreparationAction.Passthrough, "never passthrough");
        });

        yield return ("box smaller than its header is rejected", dir =>
        {
            var path = WriteFile(dir, "tiny-box.mp4",
                Ftyp("isom", "isom"),
                Concat(BE32(4), Ascii4("free")));
            var info = Mp4Parser.Parse(path);
            Check(info.Error != null, "error set: " + info.Error);
            Check(MediaDecision.Decide(path, 0, 0, 0, false, false).Action != MediaPreparationAction.Passthrough, "never passthrough");
        });

        yield return ("trailing partial header rejects an otherwise valid file", dir =>
        {
            var path = WriteFile(dir, "trailing.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[16]),
                new byte[4]); // half a box header at EOF
            var info = Mp4Parser.Parse(path);
            Check(info.Error != null, "error set: " + info.Error);
            Eq(1, info.VideoTracks.Count, "moov was parsed before the corruption");
            // Even with usable parsed dimensions, a corrupt file never passes the original through.
            var d = MediaDecision.Decide(path, 0, 0, 0, false, false);
            Eq(MediaPreparationAction.Transcode, d.Action, "corrupt with usable dims transcodes");
            Check(d.Action != MediaPreparationAction.Passthrough, "never passthrough");
        });

        yield return ("truncated box inside moov is rejected", dir =>
        {
            var path = WriteFile(dir, "moov-truncated.mp4",
                Ftyp("isom", "isom"),
                Box("moov", Concat(BE32(500), Ascii4("trak"))), // trak declares 500 bytes inside an 8-byte moov
                Box("mdat", new byte[8]));
            var info = Mp4Parser.Parse(path);
            Check(info.Error != null, "error set: " + info.Error);
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "fails with no dims");
        });

        yield return ("0x0 dimensions never pass through", dir =>
        {
            var path = WriteFile(dir, "zero-dims.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 0, 0, "avc1", 0, 0, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            Eq(0, info.Width, "parser width");
            Eq(0, info.Height, "parser height");
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "no dims anywhere fails");
            var d2 = MediaDecision.Decide(path, 640, 360, 2, false, false);
            Eq(MediaPreparationAction.Transcode, d2.Action, "declared dims allow a transcode");
            Eq(640, d2.Width, "scaled from declared width");
            Eq(360, d2.Height, "scaled from declared height");
        });

        yield return ("rotation 90/270 swaps oriented dimensions", dir =>
        {
            var path90 = WriteFile(dir, "rot90.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, matrix: Matrix90, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path90);
            Eq(null, info.Error, "error");
            var t = info.VideoTracks[0];
            Eq(90, t.Rotation, "rotation");
            Eq(640, t.Width, "stored width");
            Eq(360, t.Height, "stored height");
            Eq(360, t.OrientedWidth, "oriented width swapped");
            Eq(640, t.OrientedHeight, "oriented height swapped");
            Eq(360, info.Width, "info width oriented");
            var d = MediaDecision.Decide(path90, 0, 0, 0, false, false);
            Eq(MediaPreparationAction.Passthrough, d.Action, "action");
            Eq(360, d.Width, "decision width oriented");
            Eq(640, d.Height, "decision height oriented");

            var path270 = WriteFile(dir, "rot270.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, matrix: Matrix270, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var t270 = Mp4Parser.Parse(path270).VideoTracks[0];
            Eq(270, t270.Rotation, "rotation 270");
            Eq(360, t270.OrientedWidth, "oriented width swapped");
            Eq(640, t270.OrientedHeight, "oriented height swapped");

            var path180 = WriteFile(dir, "rot180.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 1000, 2000, matrix: Matrix180, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var t180 = Mp4Parser.Parse(path180).VideoTracks[0];
            Eq(180, t180.Rotation, "rotation 180");
            Eq(640, t180.OrientedWidth, "180 does not swap width");
            Eq(360, t180.OrientedHeight, "180 does not swap height");
        });

        yield return ("GIF input is never sent as original video/mp4", dir =>
        {
            var gif = Concat(Ascii4("GIF8"), new byte[] { 57, 97, 1, 0, 1, 0, 0, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0x3B });
            var path = WriteFile(dir, "anim.gif", gif);
            var info = Mp4Parser.Parse(path);
            Check(!info.LooksLikeMp4, "gif is not an mp4 container");
            var d = MediaDecision.Decide(path, 400, 300, 3, false, false);
            Eq(MediaPreparationAction.Transcode, d.Action, "gif with declared dims transcodes");
            Eq("video/mp4", d.Mime, "the transcode output is mp4");
            Eq(400, d.Width, "width");
            Eq(300, d.Height, "height");
            Eq(MediaPreparationAction.Fail, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "gif without declared dims fails");
        });

        yield return ("version-1 tkhd and mdhd parse", dir =>
        {
            var path = WriteFile(dir, "v1.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 640, 360, "avc1", 640, 360, 90000, 180000, version: 1, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var info = Mp4Parser.Parse(path);
            Eq(null, info.Error, "error");
            var t = info.VideoTracks[0];
            Eq(640, t.Width, "width");
            Eq(360, t.Height, "height");
            Eq(2.0, t.Seconds, "seconds from v1 mdhd");
            Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(path, 0, 0, 0, false, false).Action, "action");
        });

        yield return ("large H264 transcodes scaled to the target short side", dir =>
        {
            var path = WriteFile(dir, "large.mp4",
                Ftyp("isom", "isom"),
                Box("moov", VideoTrak(1, 1920, 1080, "avc1", 1920, 1080, 1000, 2000, entryChildren: AvcC())),
                Box("mdat", new byte[16]));
            var sd = MediaDecision.Decide(path, 0, 0, 0, hd: false, requireMp4: false);
            Eq(MediaPreparationAction.Transcode, sd.Action, "sd action");
            Eq(854, sd.Width, "sd scaled width");
            Eq(480, sd.Height, "sd scaled height");
            var hd = MediaDecision.Decide(path, 0, 0, 0, hd: true, requireMp4: false);
            Eq(MediaPreparationAction.Transcode, hd.Action, "hd action");
            Eq(1280, hd.Width, "hd scaled width");
            Eq(720, hd.Height, "hd scaled height");
        });

        yield return ("mixed and malformed sample descriptions never pass through", dir =>
        {
            byte[] Track(params byte[][] entries) => Box("trak",
                Tkhd(1, 640, 360),
                Box("mdia", Mdhd(1000, 2000), Hdlr("vide"),
                    Box("minf", Box("stbl", Stsd(entries)))));

            var mixed = WriteFile(dir, "mixed.mp4",
                Ftyp("isom", "isom"),
                Box("moov", Track(
                    VisualEntry("avc1", 640, 360, AvcC()),
                    VisualEntry("hvc1", 640, 360, HvcC()))),
                Box("mdat", new byte[16]));
            var mixedInfo = Mp4Parser.Parse(mixed);
            Eq(null, mixedInfo.Error, "mixed entries are structurally readable");
            Eq(2, mixedInfo.VideoTracks[0].SampleEntryCount, "all sample entries are retained");
            Eq(Mp4Codec.Unknown, mixedInfo.VideoTracks[0].Codec, "mixed entries do not collapse to the first codec");
            Eq(MediaPreparationAction.Transcode, MediaDecision.Decide(mixed, 0, 0, 0, false, false).Action, "mixed entries transcode");

            var mismatch = WriteFile(dir, "count-mismatch.mp4",
                Ftyp("isom", "isom"),
                Box("moov", Box("trak", Tkhd(1, 640, 360),
                    Box("mdia", Mdhd(1000, 2000), Hdlr("vide"),
                        Box("minf", Box("stbl", Box("stsd", BE32(0), BE32(2), VisualEntry("avc1", 640, 360, AvcC()))))))),
                Box("mdat", new byte[16]));
            var mismatchInfo = Mp4Parser.Parse(mismatch);
            Check(mismatchInfo.Error?.Contains("declares 2") == true, "declared/actual stsd count is checked: " + mismatchInfo.Error);
            Check(MediaDecision.Decide(mismatch, 0, 0, 0, false, false).Action != MediaPreparationAction.Passthrough, "count mismatch never passes through");

            var missing = WriteFile(dir, "missing-avcc.mp4",
                Ftyp("isom", "isom"), Box("moov", Track(VisualEntry("avc1", 640, 360))), Box("mdat", new byte[16]));
            var missingInfo = Mp4Parser.Parse(missing);
            Eq(null, missingInfo.Error, "missing avcC is a decision failure, not a parser crash");
            Eq(Mp4Codec.Avc, missingInfo.VideoTracks[0].Codec, "fourcc still classifies AVC");
            Check(!missingInfo.VideoTracks[0].SingleAvcSampleEntry, "avc1 without avcC is not verified");
            Eq(MediaPreparationAction.Transcode, MediaDecision.Decide(missing, 0, 0, 0, false, false).Action, "avc1 without avcC transcodes");

            var invalid = WriteFile(dir, "invalid-avcc.mp4",
                Ftyp("isom", "isom"), Box("moov", Track(VisualEntry("avc1", 640, 360, Box("avcC", new byte[7])))), Box("mdat", new byte[16]));
            Check(Mp4Parser.Parse(invalid).Error != null, "invalid avcC is rejected");
            Check(MediaDecision.Decide(invalid, 0, 0, 0, false, false).Action != MediaPreparationAction.Passthrough, "invalid avcC never passes through");

            var shortEntry = WriteFile(dir, "short-entry.mp4",
                Ftyp("isom", "isom"), Box("moov", Track(Box("avc1", new byte[20]))), Box("mdat", new byte[16]));
            Check(Mp4Parser.Parse(shortEntry).Error?.Contains("shorter") == true, "short visual entry is rejected");
            Check(MediaDecision.Decide(shortEntry, 0, 0, 0, false, false).Action != MediaPreparationAction.Passthrough, "short entry never passes through");
        });

        yield return ("faststart remux adjusts stco/co64 and strict inspection accepts the result", dir =>
        {
            foreach (var wide in new[] { false, true })
            {
                var source = WriteRemuxFixture(dir, wide ? "late-co64.mp4" : "late-stco.mp4",
                    wide: wide, surroundingBoxes: true);
                var sourceBytes = File.ReadAllBytes(source);
                var before = MediaPreparationInspector.InspectTranscoded(source, "fixture");
                Eq(MediaPreparationOutcome.Failed, before.Outcome, "non-faststart output is rejected, wide=" + wide);
                Check(before.Reason.Contains("faststart"), "rejection names faststart: " + before.Reason);

                var output = Path.Combine(dir, wide ? "fast-co64.mp4" : "fast-stco.mp4");
                Mp4Faststart.Remux(source, output);
                Check(sourceBytes.SequenceEqual(File.ReadAllBytes(source)), "remux never modifies its source");
                var outputBytes = File.ReadAllBytes(output);
                Eq(sourceBytes.Length, outputBytes.Length, "remux preserves the file length");
                var info = Mp4Parser.Parse(output);
                Eq(null, info.Error, "remuxed output parses, wide=" + wide);
                Check(info.FastStart, "remuxed output is faststart");
                var after = MediaPreparationInspector.InspectTranscoded(output, "fixture");
                Eq(MediaPreparationOutcome.Transcoded, after.Outcome, "strict inspection accepts remuxed output");
                Eq(64, after.Width, "width survives remux");
                Eq(64, after.Height, "height survives remux");
                Eq(2, after.Seconds, "duration survives remux");
                Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(output, 0, 0, 0, false, false).Action,
                    "the app's own decision now accepts the remuxed bytes");

                var sourceBoxes = ReadBoxes(sourceBytes, 0, sourceBytes.Length);
                var outputBoxes = ReadBoxes(outputBytes, 0, outputBytes.Length);
                var sourceMoov = sourceBoxes.Single(b => b.Type == "moov");
                var outputMoov = outputBoxes.Single(b => b.Type == "moov");
                var sourceMdat = sourceBoxes.Single(b => b.Type == "mdat");
                var outputMdat = outputBoxes.Single(b => b.Type == "mdat");
                Eq(outputMoov.End, outputMdat.Start, "moov is inserted immediately before mdat");
                Check(Content(sourceBytes, sourceMdat).SequenceEqual(Content(outputBytes, outputMdat)),
                    "mdat payload bytes are stream-copied unchanged");

                var delta = (ulong)(sourceMoov.End - sourceMoov.Start);
                var oldOffsets = ReadChunkOffsets(sourceBytes, wide);
                var newOffsets = ReadChunkOffsets(outputBytes, wide);
                Eq(4, oldOffsets.Length, "both video and audio chunk tables are covered");
                Eq(oldOffsets.Length, newOffsets.Length, "chunk count survives remux");
                for (var i = 0; i < oldOffsets.Length; i++)
                {
                    Eq(oldOffsets[i] + delta, newOffsets[i], $"chunk offset {i} moves by the moov length, wide={wide}");
                    Eq(oldOffsets[i] - (ulong)sourceMdat.ContentStart,
                        newOffsets[i] - (ulong)outputMdat.ContentStart,
                        $"chunk offset {i} keeps its relative payload position, wide={wide}");
                }
            }
        });

        yield return ("already faststart output passes inspection and remux refuses it", dir =>
        {
            var path = WriteRemuxFixture(dir, "already-fast.mp4", faststart: true);
            var original = File.ReadAllBytes(path);
            var inspected = MediaPreparationInspector.InspectTranscoded(path, "fixture");
            Eq(MediaPreparationOutcome.Transcoded, inspected.Outcome, "faststart output passes strict inspection");
            Eq(MediaPreparationAction.Passthrough, MediaDecision.Decide(path, 0, 0, 0, false, false).Action,
                "faststart fixture is otherwise passthrough-eligible");
            var output = Path.Combine(dir, "should-not-exist.mp4");
            var error = Throws<InvalidDataException>(() => Mp4Faststart.Remux(path, output), "already-faststart remux");
            Check(error.Message.Contains("already faststart"), "refusal is explicit: " + error.Message);
            Check(!File.Exists(output), "already-faststart refusal creates no output");
            Check(original.SequenceEqual(File.ReadAllBytes(path)), "already-faststart source is untouched");
        });

        yield return ("unsupported remux layouts fail explicitly without output or source changes", dir =>
        {
            foreach (var kind in new[] { "fragmented", "external", "second-mdat", "second-moov", "bad-offset", "unsupported-top-level", "unknown-uuid", "moov-uuid" })
            {
                var path = WriteRemuxFixture(dir, kind + ".mp4",
                    fragmented: kind == "fragmented",
                    external: kind == "external",
                    secondMdat: kind == "second-mdat",
                    secondMoov: kind == "second-moov",
                    badOffset: kind == "bad-offset",
                    unsupportedTopLevel: kind == "unsupported-top-level",
                    unknownUuid: kind == "unknown-uuid",
                    moovUuid: kind == "moov-uuid");
                var original = File.ReadAllBytes(path);
                var output = Path.Combine(dir, kind + "-output.mp4");
                var error = Throws<InvalidDataException>(() => Mp4Faststart.Remux(path, output), kind);
                Check(error.Message.Length > 0, kind + " has a concrete failure reason");
                Check(!File.Exists(output), kind + " leaves no incomplete output");
                Check(original.SequenceEqual(File.ReadAllBytes(path)), kind + " leaves the source unchanged");
            }
        });

        yield return ("remux preserves existing destinations and honors pre-cancellation", dir =>
        {
            var source = WriteRemuxFixture(dir, "cancel-source.mp4");
            var existing = Path.Combine(dir, "existing.mp4");
            var original = new byte[] { 9, 8, 7, 6 };
            File.WriteAllBytes(existing, original);
            Throws<IOException>(() => Mp4Faststart.Remux(source, existing), "existing destination");
            Check(original.SequenceEqual(File.ReadAllBytes(existing)), "create-new never overwrites an existing destination");

            var cancelled = Path.Combine(dir, "cancelled.mp4");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Throws<OperationCanceledException>(() => Mp4Faststart.Remux(source, cancelled, cts.Token), "pre-cancelled remux");
            Check(!File.Exists(cancelled), "pre-cancellation creates no output");
        });

        yield return ("metadata caps are enforced", dir =>
        {
            // moov over 32 MiB: a sparse file with only headers written, no big allocation.
            var pathA = Path.Combine(dir, "big-moov.mp4");
            using (var fs = new FileStream(pathA, FileMode.Create, FileAccess.Write))
            {
                var ftyp = Ftyp("isom", "isom");
                fs.Write(ftyp, 0, ftyp.Length);
                const long moovContent = 40L * 1024 * 1024;
                var head = Concat(BE32((uint)(moovContent + 8)), Ascii4("moov"));
                fs.Write(head, 0, head.Length);
                fs.SetLength(ftyp.Length + moovContent + 8);
            }
            var infoA = Mp4Parser.Parse(pathA);
            Check(infoA.Error != null && infoA.Error.Contains("cap"), "moov cap enforced: " + infoA.Error);

            var traks = new List<byte[]>();
            for (uint i = 1; i <= 65; i++) traks.Add(VideoTrak(i, 64, 64, "avc1", 64, 64, 1000, 1000));
            var pathB = WriteFile(dir, "many-tracks.mp4",
                Ftyp("isom", "isom"), Box("moov", traks.ToArray()), Box("mdat", new byte[8]));
            var infoB = Mp4Parser.Parse(pathB);
            Check(infoB.Error != null && infoB.Error.Contains("64"), "track cap enforced: " + infoB.Error);

            var entries = new List<byte[]>();
            for (var i = 0; i < 65; i++) entries.Add(VisualEntry("avc1", 64, 64));
            var pathC = WriteFile(dir, "many-entries.mp4",
                Ftyp("isom", "isom"),
                Box("moov", Box("trak", Tkhd(1, 64, 64),
                    Box("mdia", Mdhd(1000, 1000), Hdlr("vide"),
                        Box("minf", Box("stbl", Stsd(entries.ToArray())))))),
                Box("mdat", new byte[8]));
            var infoC = Mp4Parser.Parse(pathC);
            Check(infoC.Error != null && infoC.Error.Contains("64"), "sample entry cap enforced: " + infoC.Error);

            foreach (var p in new[] { pathA, pathB, pathC })
                Check(MediaDecision.Decide(p, 0, 0, 0, false, false).Action != MediaPreparationAction.Passthrough,
                    "capped file never passes through: " + p);
        });
    }

    // ---- assertions ---------------------------------------------------------------------------

    private static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception("assert failed: " + what);
    }

    private static void Eq<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception($"{what}: expected '{expected}', got '{actual}'");
    }

    private static T Throws<T>(Action body, string what) where T : Exception
    {
        try
        {
            body();
        }
        catch (T e)
        {
            return e;
        }
        catch (Exception e)
        {
            throw new Exception($"{what}: expected {typeof(T).Name}, got {e.GetType().Name}: {e.Message}", e);
        }
        throw new Exception($"{what}: expected {typeof(T).Name}, but no exception was thrown");
    }

    // ---- box writers --------------------------------------------------------------------------

    private static readonly int[] MatrixIdentity = { 0x00010000, 0, 0, 0, 0x00010000, 0, 0, 0, 0x40000000 };
    private static readonly int[] Matrix90 = { 0, 0x00010000, 0, -0x00010000, 0, 0, 0, 0, 0x40000000 };
    private static readonly int[] Matrix180 = { -0x00010000, 0, 0, 0, -0x00010000, 0, 0, 0, 0x40000000 };
    private static readonly int[] Matrix270 = { 0, -0x00010000, 0, 0x00010000, 0, 0, 0, 0, 0x40000000 };

    private static string WriteFile(string dir, string name, params byte[][] parts)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, Concat(parts));
        return path;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var p in parts) total += p.Length;
        var b = new byte[total];
        var o = 0;
        foreach (var p in parts) { p.CopyTo(b, o); o += p.Length; }
        return b;
    }

    private static void WriteBE32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static void WriteBE64(byte[] b, int o, ulong v)
    {
        WriteBE32(b, o, (uint)(v >> 32));
        WriteBE32(b, o + 4, (uint)v);
    }

    private static void WriteBE16(byte[] b, int o, int v)
    {
        b[o] = (byte)(v >> 8); b[o + 1] = (byte)v;
    }

    private static void WriteAscii(byte[] b, int o, string s)
    {
        for (var i = 0; i < 4; i++) b[o + i] = (byte)(i < s.Length ? s[i] : ' ');
    }

    private static byte[] BE32(uint v) { var b = new byte[4]; WriteBE32(b, 0, v); return b; }
    private static byte[] BE64(ulong v) { var b = new byte[8]; WriteBE64(b, 0, v); return b; }
    private static byte[] Ascii4(string s) { var b = new byte[4]; WriteAscii(b, 0, s); return b; }

    private static byte[] Box(string type, params byte[][] children)
    {
        var content = Concat(children);
        var b = new byte[8 + content.Length];
        WriteBE32(b, 0, (uint)b.Length);
        WriteAscii(b, 4, type);
        content.CopyTo(b, 8);
        return b;
    }

    /// <summary>size==1 box with a 64-bit largesize.</summary>
    private static byte[] Box64(string type, params byte[][] children)
    {
        var content = Concat(children);
        var b = new byte[16 + content.Length];
        WriteBE32(b, 0, 1);
        WriteAscii(b, 4, type);
        WriteBE64(b, 8, (ulong)b.Length);
        content.CopyTo(b, 16);
        return b;
    }

    /// <summary>size==0 box: runs to EOF, only valid as the last box in the file.</summary>
    private static byte[] Box0(string type, params byte[][] children)
    {
        var content = Concat(children);
        var b = new byte[8 + content.Length];
        WriteBE32(b, 0, 0);
        WriteAscii(b, 4, type);
        content.CopyTo(b, 8);
        return b;
    }

    private static byte[] UuidBox(byte[] userType16, params byte[][] children)
    {
        var content = Concat(children);
        var b = new byte[24 + content.Length];
        WriteBE32(b, 0, (uint)b.Length);
        WriteAscii(b, 4, "uuid");
        userType16.CopyTo(b, 8);
        content.CopyTo(b, 24);
        return b;
    }

    private static byte[] Ftyp(string major, params string[] brands)
    {
        var parts = new List<byte[]> { Ascii4(major), BE32(0) };
        foreach (var b in brands) parts.Add(Ascii4(b));
        return Box("ftyp", parts.ToArray());
    }

    private static byte[] Tkhd(uint trackId, int width, int height, int[]? matrix = null, int version = 0, ulong duration = 0)
    {
        matrix ??= MatrixIdentity;
        if (version == 0)
        {
            var c = new byte[84];
            WriteBE32(c, 12, trackId);
            WriteBE32(c, 20, (uint)duration);
            for (var i = 0; i < 9; i++) WriteBE32(c, 40 + i * 4, unchecked((uint)matrix[i]));
            WriteBE32(c, 76, (uint)(width << 16));  // 16.16 fixed point
            WriteBE32(c, 80, (uint)(height << 16));
            return Box("tkhd", c);
        }
        var c1 = new byte[96];
        c1[0] = 1;
        WriteBE32(c1, 20, trackId);
        WriteBE64(c1, 28, duration);
        for (var i = 0; i < 9; i++) WriteBE32(c1, 52 + i * 4, unchecked((uint)matrix[i]));
        WriteBE32(c1, 88, (uint)(width << 16));
        WriteBE32(c1, 92, (uint)(height << 16));
        return Box("tkhd", c1);
    }

    private static byte[] Mdhd(uint timescale, ulong duration, int version = 0)
    {
        if (version == 0)
        {
            var c = new byte[20];
            WriteBE32(c, 12, timescale);
            WriteBE32(c, 16, (uint)duration);
            return Box("mdhd", c);
        }
        var c1 = new byte[32];
        c1[0] = 1;
        WriteBE32(c1, 20, timescale);
        WriteBE64(c1, 24, duration);
        return Box("mdhd", c1);
    }

    private static byte[] Hdlr(string handler)
    {
        var c = new byte[24];
        WriteAscii(c, 8, handler);
        return Box("hdlr", c);
    }

    private static byte[] Stsd(params byte[][] entries) => Box("stsd", BE32(0), BE32((uint)entries.Length), Concat(entries));

    /// <summary>A VisualSampleEntry: 78 bytes of visual fields (width/height at +24) then children.</summary>
    private static byte[] VisualEntry(string fourcc, int width, int height, params byte[][] children)
    {
        var c = new byte[78];
        WriteBE16(c, 6, 1);     // data_reference_index
        WriteBE16(c, 24, width);
        WriteBE16(c, 26, height);
        WriteBE16(c, 40, 1);    // frame_count
        WriteBE16(c, 74, 0x18); // depth
        return Box(fourcc, c, Concat(children));
    }

    private static byte[] AvcC() => Box("avcC", new byte[]
    {
        1, 0x42, 0, 0x1F, 0xFF, 0xE1, // version/profile/level, length size, one SPS
        0, 1, 0x67,                   // one-byte SPS
        1, 0, 1, 0x68,                // one PPS, one-byte PPS
    });
    private static byte[] HvcC() => Box("hvcC", new byte[23]);

    private static byte[] Sinf(string frma, string schm) =>
        Box("sinf", Box("frma", Ascii4(frma)), Box("schm", BE32(0), Ascii4(schm), BE32(0)));

    private static byte[] EmptySampleTables() => Concat(
        Box("stts", BE32(0), BE32(0)),
        Box("stsc", BE32(0), BE32(0)),
        Box("stsz", BE32(0), BE32(0), BE32(0)),
        Box("stco", BE32(0), BE32(0)));

    private readonly record struct FixtureBox(string Type, long Start, long ContentStart, long End);

    private static string WriteRemuxFixture(string dir, string name, bool wide = false, bool faststart = false,
        bool external = false, bool fragmented = false, bool secondMdat = false, bool secondMoov = false,
        bool badOffset = false, bool unsupportedTopLevel = false, bool unknownUuid = false, bool moovUuid = false,
        bool surroundingBoxes = false)
    {
        var payload = new byte[128];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 11 + 7);
        var prefix = Concat(Ftyp("isom", "isom", "iso2", "avc1", "mp41"),
            MicrosoftVersionUuid(), Box("free", new byte[12]));

        byte[] BuildMoov(ulong[] videoOffsets, ulong[] audioOffsets) => Box("moov",
            fragmented ? Box("mvex") : Array.Empty<byte>(),
            moovUuid ? UuidBox(new byte[16], new byte[8]) : Array.Empty<byte>(),
            RemuxVideoTrak(1, videoOffsets, wide, external),
            RemuxSoundTrak(2, audioOffsets, wide, external));

        // Chunk-table values do not change the box length, so a placeholder establishes where
        // mdat will start in either layout before the real offsets are written.
        var placeholder = BuildMoov(new ulong[2], new ulong[2]);
        var mdatContent = (ulong)prefix.Length + 8 + (faststart ? (ulong)placeholder.Length : 0);
        var videoOffsets = new[] { mdatContent + (badOffset ? 1000u : 0u), mdatContent + 32 };
        var audioOffsets = new[] { mdatContent + 64, mdatContent + 96 };
        var moov = BuildMoov(videoOffsets, audioOffsets);
        Eq(placeholder.Length, moov.Length, "fixture moov length is independent of offset values");
        var mdat = Box("mdat", payload);
        var parts = new List<byte[]> { prefix };
        if (faststart)
        {
            parts.Add(moov);
            parts.Add(mdat);
        }
        else
        {
            parts.Add(mdat);
            if (surroundingBoxes) parts.Add(Box("free", Ascii4("between")));
            parts.Add(moov);
            if (surroundingBoxes) parts.Add(Box("skip", Ascii4("after")));
        }
        if (secondMdat) parts.Add(Box("mdat", new byte[8]));
        if (secondMoov) parts.Add(moov);
        if (unsupportedTopLevel) parts.Add(Box("sidx", new byte[8]));
        if (unknownUuid) parts.Add(UuidBox(new byte[16], new byte[8]));
        return WriteFile(dir, name, parts.ToArray());
    }

    private static byte[] RemuxVideoTrak(uint trackId, ulong[] offsets, bool wide, bool external)
    {
        var stbl = Box("stbl",
            Stsd(VisualEntry("avc1", 64, 64, AvcC())),
            Box("stts", BE32(0), BE32(0)),
            Box("stsc", BE32(0), BE32(0)),
            Box("stsz", BE32(0), BE32(0), BE32(0)),
            ChunkOffsets(offsets, wide));
        var mdia = Box("mdia", Mdhd(1000, 2000), Hdlr("vide"),
            Box("minf", Box("dinf", DataReferences(external)), stbl));
        return Box("trak", Tkhd(trackId, 64, 64), mdia);
    }

    private static byte[] RemuxSoundTrak(uint trackId, ulong[] offsets, bool wide, bool external)
    {
        var stbl = Box("stbl",
            Stsd(Box("mp4a", new byte[28])),
            Box("stts", BE32(0), BE32(0)),
            Box("stsc", BE32(0), BE32(0)),
            Box("stsz", BE32(0), BE32(0), BE32(0)),
            ChunkOffsets(offsets, wide));
        var mdia = Box("mdia", Mdhd(1000, 1000), Hdlr("soun"),
            Box("minf", Box("dinf", DataReferences(external)), stbl));
        return Box("trak", Tkhd(trackId, 0, 0), mdia);
    }

    private static byte[] MicrosoftVersionUuid()
    {
        // Raw bytes from the real Microsoft output; Guid.ToByteArray would use mixed endianness.
        var userType = new byte[]
        {
            0x5C, 0xA7, 0x08, 0xFB, 0x32, 0x8E, 0x42, 0x05,
            0xA8, 0x61, 0x65, 0x0E, 0xCA, 0x0A, 0x95, 0x96,
        };
        var version = System.Text.Encoding.ASCII.GetBytes("10.0.26300.0");
        return UuidBox(userType, Concat(BE32((uint)version.Length), version));
    }

    private static byte[] ChunkOffsets(ulong[] offsets, bool wide)
    {
        var step = wide ? 8 : 4;
        var content = new byte[8 + offsets.Length * step];
        WriteBE32(content, 4, (uint)offsets.Length);
        for (var i = 0; i < offsets.Length; i++)
        {
            if (wide) WriteBE64(content, 8 + i * step, offsets[i]);
            else WriteBE32(content, 8 + i * step, checked((uint)offsets[i]));
        }
        return Box(wide ? "co64" : "stco", content);
    }

    private static byte[] DataReferences(bool external) =>
        Box("dref", BE32(0), BE32(1), Box("url ", BE32(external ? 0u : 1u)));

    private static List<FixtureBox> ReadBoxes(byte[] data, long start, long end)
    {
        var boxes = new List<FixtureBox>();
        var pos = start;
        while (pos < end)
        {
            if (end - pos < 8) throw new Exception($"fixture has a truncated header at {pos}");
            var size32 = ReadBE32(data, checked((int)pos));
            var type = System.Text.Encoding.ASCII.GetString(data, checked((int)pos + 4), 4);
            long header = 8;
            ulong size = size32;
            if (size32 == 1)
            {
                size = ReadBE64(data, checked((int)pos + 8));
                header = 16;
            }
            if (type == "uuid") header += 16;
            var boxEnd = size32 == 0 ? end : pos + checked((long)size);
            if (boxEnd < pos + header || boxEnd > end) throw new Exception($"fixture box '{type}' at {pos} is out of bounds");
            boxes.Add(new FixtureBox(type, pos, pos + header, boxEnd));
            pos = boxEnd;
        }
        return boxes;
    }

    private static FixtureBox Child(byte[] data, FixtureBox parent, string type) =>
        ReadBoxes(data, parent.ContentStart, parent.End).Single(b => b.Type == type);

    private static ulong[] ReadChunkOffsets(byte[] data, bool wide)
    {
        var moov = ReadBoxes(data, 0, data.Length).Single(b => b.Type == "moov");
        var offsets = new List<ulong>();
        foreach (var trak in ReadBoxes(data, moov.ContentStart, moov.End).Where(b => b.Type == "trak"))
        {
            var mdia = Child(data, trak, "mdia");
            var minf = Child(data, mdia, "minf");
            var stbl = Child(data, minf, "stbl");
            var table = Child(data, stbl, wide ? "co64" : "stco");
            var count = (int)ReadBE32(data, checked((int)table.ContentStart + 4));
            var step = wide ? 8 : 4;
            for (var i = 0; i < count; i++)
            {
                var at = checked((int)table.ContentStart + 8 + i * step);
                offsets.Add(wide ? ReadBE64(data, at) : ReadBE32(data, at));
            }
        }
        return offsets.ToArray();
    }

    private static byte[] Content(byte[] data, FixtureBox box)
    {
        var content = new byte[checked((int)(box.End - box.ContentStart))];
        Array.Copy(data, checked((int)box.ContentStart), content, 0, content.Length);
        return content;
    }

    private static uint ReadBE32(byte[] bytes, int offset) =>
        (uint)((bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3]);

    private static ulong ReadBE64(byte[] bytes, int offset) => ((ulong)ReadBE32(bytes, offset) << 32) | ReadBE32(bytes, offset + 4);

    private static byte[] VideoTrak(uint trackId, int width, int height, string entry, int entryWidth, int entryHeight,
        uint timescale, ulong duration, int[]? matrix = null, int version = 0, params byte[][] entryChildren)
    {
        var stbl = Box("stbl", Stsd(VisualEntry(entry, entryWidth, entryHeight, entryChildren)));
        var mdia = Box("mdia", Mdhd(timescale, duration, version), Hdlr("vide"), Box("minf", stbl));
        return Box("trak", Tkhd(trackId, width, height, matrix, version, duration), mdia);
    }

    private static byte[] SoundTrak(uint trackId)
    {
        var stbl = Box("stbl", Stsd(Box("mp4a", new byte[28]))); // audio entry: never walked as visual
        var mdia = Box("mdia", Mdhd(1000, 1000), Hdlr("soun"), Box("minf", stbl));
        return Box("trak", Tkhd(trackId, 0, 0), mdia);
    }

    /// <summary>An image track the way HEIC/AVIF files carry them: pict handler, visual entry.</summary>
    private static byte[] PictTrak(uint trackId, string entry, params byte[][] entryChildren)
    {
        var stbl = Box("stbl", Stsd(VisualEntry(entry, 1920, 1080, entryChildren)));
        var mdia = Box("mdia", Mdhd(1000, 1000), Hdlr("pict"), Box("minf", stbl));
        return Box("trak", Tkhd(trackId, 1920, 1080), mdia);
    }
}
#endif
