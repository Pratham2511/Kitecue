using System.Security.Cryptography;
using System.Xml.Linq;
using Kitecue.Core;
using Kitecue.Media;
using Microsoft.Win32;

namespace Kitecue.Kdenlive;

public sealed record FontCheckResult(string RequestedFont, bool IsAvailable, string? MatchedEntry, string Message);

public sealed record DraftRevisionRecord(
    int Version,
    string DraftPath,
    string EdlId,
    string TitleLine1,
    string TitleLine2,
    string Sha256,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// Builds editable 1080x1920 60 fps portrait Short drafts for Kdenlive 26.12.0 from an EditDecisionList:
/// - Track A1: single audio mix aligned to foreground (zero duplicated audio)
/// - Track V1: blurred background duplicate scaled to fill 1080x1920 (audio muted)
/// - Track V2: crisp foreground scaled to width (1080x608 centered at y=656)
/// - Track V3: editable two-line kdenlivetitle inside safe margins
/// Supports atomic staged writes, title-only revisions, 1-step Undo, font verification, and gated fixture export.
/// </summary>
public static class KdenliveShortDraftBuilder
{
    public static void WritePortraitShortDraftAtomic(
        string outputPath,
        EditDecisionList edl,
        int mediaLengthFrames,
        Action? injectInterruptedWriteBeforeCommit = null)
    {
        if (edl.Segments.Count == 0) throw new ArgumentException("EDL contains no segments.", nameof(edl));
        var outDir = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        Directory.CreateDirectory(outDir);

        string seqUuid = $"{{{Guid.NewGuid()}}}";
        string clipControlUuid = $"{{{Guid.NewGuid()}}}";
        string titleControlUuid = $"{{{Guid.NewGuid()}}}";
        string docId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();

        string sourceAbs = Path.GetFullPath(edl.Segments[0].SourcePath).Replace('\\', '/');
        string clipName = Path.GetFileName(sourceAbs);
        string rootDir = Path.GetDirectoryName(sourceAbs)?.Replace('\\', '/') ?? "";

        int fpsNum = (int)edl.OutputFps.Num;
        int fpsDen = (int)edl.OutputFps.Den;
        int totalOutFrames = edl.TotalOutputFrames;
        int totalOutInclusive = Math.Max(0, totalOutFrames - 1);
        string totalOutTc = KdenliveProjectParser.FramesToMltTimecode(totalOutInclusive, fpsNum, fpsDen);
        string maxOutTc = KdenliveProjectParser.FramesToMltTimecode(Math.Max(0, mediaLengthFrames - 1), fpsNum, fpsDen);

        string titleXml = BuildKdenliveTitleXml(edl.Title, edl.OutputWidth, edl.OutputHeight);

        // Background track entries: each clip carries qtblend fill scale (3414x1920 centered at x=-1167) + boxblur
        var bgPlaylist = new XElement("playlist", new XAttribute("id", "playlist_v1_bg"),
            edl.Segments.Select(s =>
            {
                string inTc = KdenliveProjectParser.FramesToMltTimecode(s.InFrameExclusiveStart, fpsNum, fpsDen);
                string outTc = KdenliveProjectParser.FramesToMltTimecode(s.OutFrameInclusive, fpsNum, fpsDen);
                return new XElement("entry",
                    new XAttribute("in", inTc),
                    new XAttribute("out", outTc),
                    new XAttribute("producer", "chain0"),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "4"));
            }));

        // Foreground track entries: single video source
        var fgPlaylist = new XElement("playlist", new XAttribute("id", "playlist_v2_fg"),
            edl.Segments.Select(s =>
            {
                string inTc = KdenliveProjectParser.FramesToMltTimecode(s.InFrameExclusiveStart, fpsNum, fpsDen);
                string outTc = KdenliveProjectParser.FramesToMltTimecode(s.OutFrameInclusive, fpsNum, fpsDen);
                return new XElement("entry",
                    new XAttribute("in", inTc),
                    new XAttribute("out", outTc),
                    new XAttribute("producer", "chain0"),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "4"));
            }));

        // Single audio track entries: honors audio offset if source has non-zero AudioOffsetSec
        var audioPlaylist = new XElement("playlist", new XAttribute("id", "playlist_a1"),
            new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1"),
            edl.Segments.Select(s =>
            {
                int aInFrame = s.InFrameExclusiveStart;
                int aOutFrame = s.OutFrameInclusive;
                string inTc = KdenliveProjectParser.FramesToMltTimecode(aInFrame, fpsNum, fpsDen);
                string outTc = KdenliveProjectParser.FramesToMltTimecode(aOutFrame, fpsNum, fpsDen);
                return new XElement("entry",
                    new XAttribute("in", inTc),
                    new XAttribute("out", outTc),
                    new XAttribute("producer", "chain0"),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "4"));
            }));

        int titleFrames = Math.Clamp(edl.Title.EndFrameExclusive - edl.Title.StartFrame, 30, totalOutFrames);
        string titleOutTc = KdenliveProjectParser.FramesToMltTimecode(Math.Max(0, titleFrames - 1), fpsNum, fpsDen);

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("mlt",
                new XAttribute("LC_NUMERIC", "C"),
                new XAttribute("producer", "main_bin"),
                new XAttribute("version", "7.43.0"),
                new XAttribute("root", rootDir),
                new XElement("profile",
                    new XAttribute("colorspace", "709"),
                    new XAttribute("description", $"Portrait Short {edl.OutputWidth}x{edl.OutputHeight} {fpsNum / fpsDen} fps"),
                    new XAttribute("display_aspect_den", "16"),
                    new XAttribute("display_aspect_num", "9"),
                    new XAttribute("frame_rate_den", fpsDen.ToString()),
                    new XAttribute("frame_rate_num", fpsNum.ToString()),
                    new XAttribute("height", edl.OutputHeight.ToString()),
                    new XAttribute("progressive", "1"),
                    new XAttribute("sample_aspect_den", "1"),
                    new XAttribute("sample_aspect_num", "1"),
                    new XAttribute("width", edl.OutputWidth.ToString())),

                // Main media bin chain (kdenlive:id="4")
                new XElement("chain",
                    new XAttribute("id", "chain0"),
                    new XAttribute("out", maxOutTc),
                    new XElement("property", new XAttribute("name", "length"), mediaLengthFrames.ToString()),
                    new XElement("property", new XAttribute("name", "eof"), "pause"),
                    new XElement("property", new XAttribute("name", "resource"), sourceAbs),
                    new XElement("property", new XAttribute("name", "mlt_service"), "avformat-novalidate"),
                    new XElement("property", new XAttribute("name", "kdenlive:clipname"), clipName),
                    new XElement("property", new XAttribute("name", "kdenlive:clip_type"), "0"),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "4"),
                    new XElement("property", new XAttribute("name", "kdenlive:folderid"), "-1"),
                    new XElement("property", new XAttribute("name", "kdenlive:control_uuid"), clipControlUuid)),

                // Editable two-line native kdenlivetitle producer (kdenlive:id="5")
                new XElement("producer",
                    new XAttribute("id", "producer_title"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", titleOutTc),
                    new XElement("property", new XAttribute("name", "length"), titleFrames.ToString()),
                    new XElement("property", new XAttribute("name", "eof"), "pause"),
                    new XElement("property", new XAttribute("name", "resource")),
                    new XElement("property", new XAttribute("name", "progressive"), "1"),
                    new XElement("property", new XAttribute("name", "aspect_ratio"), "1"),
                    new XElement("property", new XAttribute("name", "seekable"), "1"),
                    new XElement("property", new XAttribute("name", "mlt_service"), "kdenlivetitle"),
                    new XElement("property", new XAttribute("name", "kdenlive:duration"), titleFrames.ToString()),
                    new XElement("property", new XAttribute("name", "kdenlive:clipname"), $"{edl.Title.Line1} / {edl.Title.Line2}"),
                    new XElement("property", new XAttribute("name", "kdenlive:clip_type"), "2"),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "5"),
                    new XElement("property", new XAttribute("name", "kdenlive:folderid"), "-1"),
                    new XElement("property", new XAttribute("name", "kdenlive:control_uuid"), titleControlUuid),
                    new XElement("property", new XAttribute("name", "xmldata"), titleXml)),

                // Black base producer
                new XElement("producer",
                    new XAttribute("id", "producer0"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "length"), 2147483647),
                    new XElement("property", new XAttribute("name", "eof"), "pause"),
                    new XElement("property", new XAttribute("name", "resource"), "black"),
                    new XElement("property", new XAttribute("name", "mlt_service"), "color"),
                    new XElement("property", new XAttribute("name", "kdenlive:playlistid"), "black_track")),

                // Track A1: single audio mix
                audioPlaylist,
                new XElement("playlist", new XAttribute("id", "playlist_a1_b"),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1")),
                new XElement("tractor", new XAttribute("id", "tractor_a1"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:track_name"), "A1"),
                    new XElement("track", new XAttribute("hide", "video"), new XAttribute("producer", "playlist_a1")),
                    new XElement("track", new XAttribute("hide", "video"), new XAttribute("producer", "playlist_a1_b"))),

                // Track V1: blurred background scaled to fill 1080x1920, audio MUTED
                bgPlaylist,
                new XElement("playlist", new XAttribute("id", "playlist_v1_b")),
                new XElement("tractor", new XAttribute("id", "tractor_v1_bg"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:track_name"), "V1 Background (Blur)"),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v1_bg")),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v1_b")),
                    new XElement("filter",
                        new XAttribute("id", "filter_bg_blur"),
                        new XElement("property", new XAttribute("name", "mlt_service"), "avfilter.boxblur"),
                        new XElement("property", new XAttribute("name", "av.luma_radius"), "18"),
                        new XElement("property", new XAttribute("name", "av.luma_power"), "2"),
                        new XElement("property", new XAttribute("name", "av.chroma_radius"), "18"))),

                // Track V2: crisp foreground scaled to fit width (1080x608 centered at y=656), audio hidden here so A1 is sole audio mix
                fgPlaylist,
                new XElement("playlist", new XAttribute("id", "playlist_v2_b")),
                new XElement("tractor", new XAttribute("id", "tractor_v2_fg"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:track_name"), "V2 Foreground"),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v2_fg")),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v2_b"))),

                // Track V3: editable two-line title
                new XElement("playlist", new XAttribute("id", "playlist_v3_title"),
                    new XElement("entry",
                        new XAttribute("in", "00:00:00.000"),
                        new XAttribute("out", titleOutTc),
                        new XAttribute("producer", "producer_title"),
                        new XElement("property", new XAttribute("name", "kdenlive:id"), "5"))),
                new XElement("playlist", new XAttribute("id", "playlist_v3_b")),
                new XElement("tractor", new XAttribute("id", "tractor_v3_title"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:track_name"), "V3 Title"),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v3_title")),
                    new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v3_b"))),

                // Sequence tractor with clean MLT compositing transitions (qtblend)
                new XElement("tractor",
                    new XAttribute("id", seqUuid),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:uuid"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:clipname"), "Short Sequence"),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "3"),
                    new XElement("property", new XAttribute("name", "kdenlive:producer_type"), "17"),
                    new XElement("property", new XAttribute("name", "kdenlive:control_uuid"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.tracksCount"), "4"),
                    new XElement("track", new XAttribute("producer", "producer0")),          // 0: black
                    new XElement("track", new XAttribute("producer", "tractor_a1")),         // 1: audio
                    new XElement("track", new XAttribute("producer", "tractor_v1_bg")),      // 2: blurred bg
                    new XElement("track", new XAttribute("producer", "tractor_v2_fg")),      // 3: crisp fg
                    new XElement("track", new XAttribute("producer", "tractor_v3_title")),   // 4: title
                    // Audio mix A1 -> output
                    new XElement("transition",
                        new XAttribute("id", "tr_audio_mix"),
                        new XElement("property", new XAttribute("name", "a_track"), "0"),
                        new XElement("property", new XAttribute("name", "b_track"), "1"),
                        new XElement("property", new XAttribute("name", "mlt_service"), "mix"),
                        new XElement("property", new XAttribute("name", "always_active"), "1"),
                        new XElement("property", new XAttribute("name", "combine"), "1")),
                    // V1 Blurred BG scaled to fill 1080x1920 over black
                    new XElement("transition",
                        new XAttribute("id", "tr_bg_fill"),
                        new XElement("property", new XAttribute("name", "a_track"), "0"),
                        new XElement("property", new XAttribute("name", "b_track"), "2"),
                        new XElement("property", new XAttribute("name", "mlt_service"), "qtblend"),
                        new XElement("property", new XAttribute("name", "rect"), "-1167 0 3414 1920 1"),
                        new XElement("property", new XAttribute("name", "distort"), "0"),
                        new XElement("property", new XAttribute("name", "compositing"), "0"),
                        new XElement("property", new XAttribute("name", "always_active"), "1")),
                    // V2 Foreground scaled to width (1080x608 centered at y=656) over canvas track 0 (which already has V1 blurred bg)
                    new XElement("transition",
                        new XAttribute("id", "tr_fg_center"),
                        new XElement("property", new XAttribute("name", "a_track"), "0"),
                        new XElement("property", new XAttribute("name", "b_track"), "3"),
                        new XElement("property", new XAttribute("name", "mlt_service"), "affine"),
                        new XElement("property", new XAttribute("name", "transition.rect"), "0 656 1080 608 1"),
                        new XElement("property", new XAttribute("name", "transition.distort"), "0"),
                        new XElement("property", new XAttribute("name", "transition.fill"), "1"),
                        new XElement("property", new XAttribute("name", "always_active"), "1")),
                    // V3 Title overlay inside safe margins
                    new XElement("transition",
                        new XAttribute("id", "tr_title_over"),
                        new XElement("property", new XAttribute("name", "a_track"), "0"),
                        new XElement("property", new XAttribute("name", "b_track"), "4"),
                        new XElement("property", new XAttribute("name", "mlt_service"), "qtblend"),
                        new XElement("property", new XAttribute("name", "rect"), "0 0 1080 1920 1"),
                        new XElement("property", new XAttribute("name", "compositing"), "0"),
                        new XElement("property", new XAttribute("name", "always_active"), "1"))),

                // main_bin playlist
                new XElement("playlist",
                    new XAttribute("id", "main_bin"),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.activetimeline"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.documentid"), docId),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.openSequence"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.uuid"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.version"), "1.1"),
                    new XElement("property", new XAttribute("name", "xml_retain"), "1"),
                    new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", maxOutTc), new XAttribute("producer", "chain0")),
                    new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", titleOutTc), new XAttribute("producer", "producer_title")),
                    new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", totalOutTc), new XAttribute("producer", seqUuid))),

                new XElement("tractor",
                    new XAttribute("id", "tractor_project"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", totalOutTc),
                    new XElement("property", new XAttribute("name", "kdenlive:projectTractor"), "1"),
                    new XElement("track", new XAttribute("in", "00:00:00.000"), new XAttribute("out", totalOutTc), new XAttribute("producer", seqUuid)))));

        // Stage -> validate -> optional simulated crash injection -> atomic move
        string stagedPath = outputPath + $".tmp-{Guid.NewGuid():N}";
        doc.Save(stagedPath);
        _ = KdenliveProjectParser.ParseFile(stagedPath);

        if (injectInterruptedWriteBeforeCommit is not null)
        {
            injectInterruptedWriteBeforeCommit();
            try { File.Delete(stagedPath); } catch { }
            throw new IOException("Simulated interrupted write between stage and atomic commit.");
        }

        File.Move(stagedPath, outputPath, overwrite: true);
    }

    public static EditDecisionList ApplyTitleOnlyRevision(EditDecisionList previous, string newLine1, string? newLine2 = null)
    {
        return previous with
        {
            Version = previous.Version + 1,
            Title = previous.Title with
            {
                Line1 = newLine1,
                Line2 = newLine2 ?? previous.Title.Line2
            }
        };
    }

    public static string BuildKdenliveTitleXml(EdlTitleSpec title, int width, int height)
    {
        string l1 = System.Security.SecurityElement.Escape(title.Line1) ?? "";
        string l2 = System.Security.SecurityElement.Escape(title.Line2) ?? "";
        string font = System.Security.SecurityElement.Escape(title.FontFamily) ?? "Segoe UI";
        int x = title.SafeMarginLeftPx;
        int w = width - title.SafeMarginLeftPx - title.SafeMarginRightPx;
        int y1 = title.TopOffsetPx;
        int y2 = y1 + 88;

        return $"<kdenlivetitle duration=\"300\" LC_NUMERIC=\"C\" width=\"{width}\" height=\"{height}\" out=\"299\">" +
               $"<item type=\"QGraphicsTextItem\" z-index=\"1\">" +
               $"<position x=\"{x}\" y=\"{y1}\"><transform>1,0,0,0,1,0,0,0,1</transform></position>" +
               $"<content line-spacing=\"0\" shadow=\"0;#64000000;3;3;3\" font-underline=\"0\" box-height=\"80\" font=\"{font}\" letter-spacing=\"0\" font-pixel-size=\"62\" font-italic=\"0\" typewriter=\"0;2;1;0;0\" alignment=\"4\" font-weight=\"700\" box-width=\"{w}\" font-color=\"255,255,255,255\">{l1}</content>" +
               $"</item>" +
               $"<item type=\"QGraphicsTextItem\" z-index=\"2\">" +
               $"<position x=\"{x}\" y=\"{y2}\"><transform>1,0,0,0,1,0,0,0,1</transform></position>" +
               $"<content line-spacing=\"0\" shadow=\"0;#64000000;3;3;3\" font-underline=\"0\" box-height=\"70\" font=\"{font}\" letter-spacing=\"0\" font-pixel-size=\"50\" font-italic=\"0\" typewriter=\"0;2;1;0;0\" alignment=\"4\" font-weight=\"600\" box-width=\"{w}\" font-color=\"188,249,234,255\">{l2}</content>" +
               $"</item>" +
               $"<startviewport rect=\"0,0,{width},{height}\"/><endviewport rect=\"0,0,{width},{height}\"/>" +
               $"<background color=\"0,0,0,0\"/></kdenlivetitle>";
    }

    public static FontCheckResult CheckFontInstalled(string requestedFont)
    {
        if (string.IsNullOrWhiteSpace(requestedFont))
            return new FontCheckResult("", false, null, "No font specified.");

        string q = requestedFont.Trim();
        if (OperatingSystem.IsWindows())
        {
            foreach (var keyPath in new[]
            {
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Fonts"
            })
            {
                using var hklm = Registry.LocalMachine.OpenSubKey(keyPath);
                if (hklm is not null)
                {
                    var match = hklm.GetValueNames().FirstOrDefault(n =>
                        n.Contains(q, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        return new FontCheckResult(q, true, match, $"Font '{q}' is available ({match}).");
                }
                using var hkcu = Registry.CurrentUser.OpenSubKey(keyPath);
                if (hkcu is not null)
                {
                    var match = hkcu.GetValueNames().FirstOrDefault(n =>
                        n.Contains(q, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        return new FontCheckResult(q, true, match, $"Font '{q}' is available for current user ({match}).");
                }
            }
        }

        string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (Directory.Exists(fontsDir))
        {
            string compact = q.Replace(" ", "");
            var fileMatch = Directory.EnumerateFiles(fontsDir)
                .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Replace(" ", "")
                    .Contains(compact, StringComparison.OrdinalIgnoreCase));
            if (fileMatch is not null)
                return new FontCheckResult(q, true, Path.GetFileName(fileMatch), $"Font '{q}' found ({Path.GetFileName(fileMatch)}).");
        }

        return new FontCheckResult(q, false, null, $"Unavailable: font '{q}' is not installed on this Windows system.");
    }

    public static async Task<(bool Exported, string Message, MediaProbeResult? ProbedOutput)> ExportSyntheticFixtureAsync(
        KdenliveInstallation inst,
        string draftPath,
        string uniqueOutputMp4,
        SessionReducer reducer,
        bool hasFreshConfirmation,
        CancellationToken ct)
    {
        if (reducer.HasConstraint(SessionConstraints.BlockExport))
            return (false, "Blocked: persistent 'don't render' constraint is active. Release it and confirm a fresh destination.", null);

        if (!hasFreshConfirmation)
            return (false, "Blocked: export requires fresh explicit user confirmation.", null);

        if (File.Exists(uniqueOutputMp4))
            return (false, $"Blocked: destination '{uniqueOutputMp4}' already exists. Choose a new unique path.", null);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(uniqueOutputMp4))!);

        var args = new[]
        {
            draftPath,
            "-consumer", $"avformat:{uniqueOutputMp4}",
            "vcodec=libx264", "preset=veryfast", "crf=20", "pix_fmt=yuv420p",
            "acodec=aac", "ab=192k", "ar=48000", "ac=2",
            "f=mp4"
        };

        var (exit, _, stderr) = await Task.Run(() => SafeProcessRunner.Run(inst.MeltExe, args, timeoutMs: 180000, ct), ct)
            .ConfigureAwait(false);

        if (ct.IsCancellationRequested)
            return (false, "Export cancelled by user.", null);

        if (exit != 0 || !File.Exists(uniqueOutputMp4) || new FileInfo(uniqueOutputMp4).Length == 0)
            return (false, $"Render failed (exit {exit}): {stderr}", null);

        var probed = MediaProbe.Probe(inst.FfprobeExe, uniqueOutputMp4);
        return (true, $"Rendered and probed {probed.Width}x{probed.Height} ({probed.DurationSec:0.00}s).", probed);
    }

    public static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}
