using System.Xml.Linq;

namespace Kitecue.Kdenlive;

public sealed record SimpleClipSpec(
    string SourcePath,
    int InFrameInclusive,
    int OutFrameInclusive);

/// <summary>
/// Versioned Kdenlive 26.12.x project draft writer using safe atomic staging
/// (write .tmp on same volume -> validate XML -> atomic File.Move).
/// Uses clean chain/control_uuid/main_bin structure matching Kdenlive 26.12.
/// </summary>
public static class KdenliveDraftWriter
{
    public static void WriteTwoClipDraftAtomic(
        string outputPath,
        IReadOnlyList<SimpleClipSpec> clips,
        int width = 1920,
        int height = 1080,
        int fpsNum = 60,
        int fpsDen = 1,
        string? mediaSourceLengthTimecode = "00:01:36.000",
        int mediaLengthFrames = 5760)
    {
        if (clips.Count == 0) throw new ArgumentException("At least one clip is required.", nameof(clips));
        var outDir = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        Directory.CreateDirectory(outDir);

        string seqUuid = $"{{{Guid.NewGuid()}}}";
        string clipControlUuid = $"{{{Guid.NewGuid()}}}";
        string docId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        string sourceAbs = Path.GetFullPath(clips[0].SourcePath).Replace('\\', '/');
        string clipName = Path.GetFileName(sourceAbs);
        string rootDir = Path.GetDirectoryName(sourceAbs)?.Replace('\\', '/') ?? "";
        int totalFrames = clips.Sum(c => (c.OutFrameInclusive - c.InFrameInclusive + 1));
        int totalOutFrames = Math.Max(0, totalFrames - 1);
        string totalOutTc = KdenliveProjectParser.FramesToMltTimecode(totalOutFrames, fpsNum, fpsDen);
        string maxOutTc = KdenliveProjectParser.FramesToMltTimecode(Math.Max(0, mediaLengthFrames - 1), fpsNum, fpsDen);

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("mlt",
                new XAttribute("LC_NUMERIC", "C"),
                new XAttribute("producer", "main_bin"),
                new XAttribute("version", "7.43.0"),
                new XAttribute("root", rootDir),
                new XElement("profile",
                    new XAttribute("colorspace", "709"),
                    new XAttribute("description", $"{width}x{height} {fpsNum / fpsDen} fps"),
                    new XAttribute("display_aspect_den", height.ToString()),
                    new XAttribute("display_aspect_num", width.ToString()),
                    new XAttribute("frame_rate_den", fpsDen.ToString()),
                    new XAttribute("frame_rate_num", fpsNum.ToString()),
                    new XAttribute("height", height.ToString()),
                    new XAttribute("progressive", "1"),
                    new XAttribute("sample_aspect_den", "1"),
                    new XAttribute("sample_aspect_num", "1"),
                    new XAttribute("width", width.ToString())),

                // Bin source chain (kdenlive:id="4") — referenced directly by main_bin
                BuildClipChain("chain0", sourceAbs, clipName, maxOutTc, mediaLengthFrames, "4", clipControlUuid),

                // Black track background
                new XElement("producer",
                    new XAttribute("id", "producer0"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "length"), 2147483647),
                    new XElement("property", new XAttribute("name", "eof"), "pause"),
                    new XElement("property", new XAttribute("name", "resource"), "black"),
                    new XElement("property", new XAttribute("name", "aspect_ratio"), "1"),
                    new XElement("property", new XAttribute("name", "mlt_service"), "color"),
                    new XElement("property", new XAttribute("name", "kdenlive:playlistid"), "black_track"),
                    new XElement("property", new XAttribute("name", "mlt_image_format"), "rgba")),

                // Audio track A1 (empty placeholder)
                new XElement("playlist", new XAttribute("id", "playlist0"),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1")),
                new XElement("playlist", new XAttribute("id", "playlist1"),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1")),
                new XElement("tractor", new XAttribute("id", "tractor0"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:trackheight"), "67"),
                    new XElement("property", new XAttribute("name", "kdenlive:timeline_active"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:track_name"), "A1"),
                    new XElement("track", new XAttribute("hide", "video"), new XAttribute("producer", "playlist0")),
                    new XElement("track", new XAttribute("hide", "video"), new XAttribute("producer", "playlist1"))),

                // Video track V1 referencing bin chain0 (matching kdenlive:id="4" and clipControlUuid)
                new XElement("playlist", new XAttribute("id", "playlist2"),
                    clips.Select(c =>
                        new XElement("entry",
                            new XAttribute("in", KdenliveProjectParser.FramesToMltTimecode(c.InFrameInclusive, fpsNum, fpsDen)),
                            new XAttribute("out", KdenliveProjectParser.FramesToMltTimecode(c.OutFrameInclusive, fpsNum, fpsDen)),
                            new XAttribute("producer", "chain0"),
                            new XElement("property", new XAttribute("name", "kdenlive:id"), "4")))),
                new XElement("playlist", new XAttribute("id", "playlist3")),
                new XElement("tractor", new XAttribute("id", "tractor1"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:trackheight"), "67"),
                    new XElement("property", new XAttribute("name", "kdenlive:timeline_active"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:track_name"), "V1"),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist2")),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist3"))),

                // Sequence tractor (kdenlive:id="3", kdenlive:producer_type="17")
                new XElement("tractor",
                    new XAttribute("id", seqUuid),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:uuid"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:clipname"), "Sequence 1"),
                    new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.hasAudio"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.hasVideo"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.activeTrack"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.tracksCount"), "2"),
                    new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.documentuuid"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "3"),
                    new XElement("property", new XAttribute("name", "kdenlive:producer_type"), "17"),
                    new XElement("property", new XAttribute("name", "kdenlive:control_uuid"), seqUuid),
                    new XElement("track", new XAttribute("producer", "producer0")),
                    new XElement("track", new XAttribute("producer", "tractor0")),
                    new XElement("track", new XAttribute("producer", "tractor1"))),

                // main_bin playlist containing BOTH chain0 (kdenlive:id="4") and sequence tractor (kdenlive:id="3")
                new XElement("playlist",
                    new XAttribute("id", "main_bin"),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.activetimeline"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.documentid"), docId),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.openSequence"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.uuid"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.version"), "1.1"),
                    new XElement("property", new XAttribute("name", "xml_retain"), "1"),
                    new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", maxOutTc), new XAttribute("producer", "chain0")),
                    new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", totalOutTc), new XAttribute("producer", seqUuid))),

                // Top-level project tractor
                new XElement("tractor",
                    new XAttribute("id", "tractor_project"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:projectTractor"), "1"),
                    new XElement("track", new XAttribute("in", "00:00:00.000"), new XAttribute("out", totalOutTc), new XAttribute("producer", seqUuid)))));

        // Stage -> validate -> atomic commit on same volume
        string stagedPath = outputPath + $".tmp-{Guid.NewGuid():N}";
        doc.Save(stagedPath);
        _ = KdenliveProjectParser.ParseFile(stagedPath);
        File.Move(stagedPath, outputPath, overwrite: true);
    }

    private static XElement BuildClipChain(
        string id, string resourceAbs, string clipName, string outTc, int lengthFrames, string kdenliveId, string controlUuid)
    {
        return new XElement("chain",
            new XAttribute("id", id),
            new XAttribute("out", outTc),
            new XElement("property", new XAttribute("name", "length"), lengthFrames.ToString()),
            new XElement("property", new XAttribute("name", "eof"), "pause"),
            new XElement("property", new XAttribute("name", "resource"), resourceAbs),
            new XElement("property", new XAttribute("name", "mlt_service"), "avformat-novalidate"),
            new XElement("property", new XAttribute("name", "kdenlive:clipname"), clipName),
            new XElement("property", new XAttribute("name", "kdenlive:clip_type"), "0"),
            new XElement("property", new XAttribute("name", "kdenlive:id"), kdenliveId),
            new XElement("property", new XAttribute("name", "kdenlive:folderid"), "-1"),
            new XElement("property", new XAttribute("name", "kdenlive:control_uuid"), controlUuid));
    }
}
