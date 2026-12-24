using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Kitecue.Kdenlive;
using Xunit;

namespace Kitecue.Tests.Media;

public sealed class TimelineEditTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kitecue_timeline_edit_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static XDocument LoadXml(string path)
    {
        using var fs = File.OpenRead(path);
        using var xr = XmlReader.Create(fs, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(xr);
    }

    /// <summary>
    /// Builds a realistic modern Kdenlive MLT7 project (60 fps, 1920x1080) with:
    /// - Audio track A1: 3s blank + 15s clip (aligned 3.0s..18.0s)
    /// - Video track V1: Clip A (0.0s..10.0s, source 30.0s..40.0s) + Clip B (10.0s..20.0s, source 60.0s..70.0s)
    /// - Track filter, audio mix transition, video qtblend transition, guides, main_bin, projectTractor.
    /// </summary>
    private static string WriteSyntheticModernProject(
        string dir,
        string fileName = "synthetic-project.kdenlive",
        bool lockVideoTrack = false,
        bool addExternalSubtitles = false,
        bool addKeyframedTransition = false,
        bool addTimedTransition = false,
        bool addExistingTitle = false)
    {
        string path = Path.Combine(dir, fileName);
        const string seqUuid = "{11111111-2222-3333-4444-555555555555}";

        var existingTitleProducer = addExistingTitle
            ? new XElement("producer",
                new XAttribute("id", "producer_existing_title"),
                new XAttribute("in", "00:00:00.000"),
                new XAttribute("out", "00:00:04.983"),
                new XElement("property", new XAttribute("name", "length"), "300"),
                new XElement("property", new XAttribute("name", "eof"), "pause"),
                new XElement("property", new XAttribute("name", "mlt_service"), "kdenlivetitle"),
                new XElement("property", new XAttribute("name", "kdenlive:clipname"), "Intro Title"),
                new XElement("property", new XAttribute("name", "kdenlive:clip_type"), "2"),
                new XElement("property", new XAttribute("name", "kdenlive:id"), "5"),
                new XElement("property", new XAttribute("name", "xmldata"),
                    "<kdenlivetitle duration=\"300\" LC_NUMERIC=\"C\" width=\"1920\" height=\"1080\" out=\"299\">" +
                    "<item type=\"QGraphicsTextItem\" z-index=\"1\"><position x=\"100\" y=\"100\"><transform>1,0,0,0,1,0,0,0,1</transform></position>" +
                    "<content font=\"Segoe UI\" font-pixel-size=\"64\" font-color=\"255,255,255,255\">Jason&apos;s Roof &amp; Co</content></item>" +
                    "<item type=\"QGraphicsTextItem\" z-index=\"2\"><position x=\"100\" y=\"200\"><transform>1,0,0,0,1,0,0,0,1</transform></position>" +
                    "<content font=\"Segoe UI\" font-pixel-size=\"44\" font-color=\"200,200,200,255\">Subtitle Unchanged</content></item>" +
                    "<startviewport rect=\"0,0,1920,1080\"/><endviewport rect=\"0,0,1920,1080\"/><background color=\"0,0,0,0\"/></kdenlivetitle>"))
            : null;

        var seqTractor = new XElement("tractor",
            new XAttribute("id", seqUuid),
            new XAttribute("in", "00:00:00.000"),
            new XAttribute("out", "00:00:19.983"),
            new XElement("property", new XAttribute("name", "kdenlive:uuid"), seqUuid),
            new XElement("property", new XAttribute("name", "kdenlive:clipname"), "Sequence 1"),
            new XElement("property", new XAttribute("name", "kdenlive:id"), "3"),
            new XElement("property", new XAttribute("name", "kdenlive:producer_type"), "17"),
            new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.tracksCount"), "2"),
            new XElement("property", new XAttribute("name", "kdenlive:sequenceproperties.groups"),
                "[{\"children\":[{\"data\":\"1:180\",\"leaf\":\"clip\",\"type\":\"Leaf\"},{\"data\":\"2:180\",\"leaf\":\"clip\",\"type\":\"Leaf\"}],\"type\":\"AVSplit\"}]"),
            new XElement("track", new XAttribute("producer", "producer0")),
            new XElement("track", new XAttribute("producer", "tractor_a1")),
            new XElement("track", new XAttribute("producer", "tractor_v1")),
            new XElement("transition",
                new XAttribute("id", "tr_audio_mix"),
                new XElement("property", new XAttribute("name", "a_track"), "0"),
                new XElement("property", new XAttribute("name", "b_track"), "1"),
                new XElement("property", new XAttribute("name", "mlt_service"), "mix"),
                new XElement("property", new XAttribute("name", "internal_added"), "237"),
                new XElement("property", new XAttribute("name", "always_active"), "1")),
            new XElement("transition",
                new XAttribute("id", "tr_v1_blend"),
                new XElement("property", new XAttribute("name", "a_track"), "0"),
                new XElement("property", new XAttribute("name", "b_track"), "2"),
                new XElement("property", new XAttribute("name", "mlt_service"), "qtblend"),
                new XElement("property", new XAttribute("name", "internal_added"), "237"),
                new XElement("property", new XAttribute("name", "always_active"), "1")));

        if (addExternalSubtitles)
        {
            seqTractor.Add(new XElement("filter",
                new XAttribute("id", "filter_subs"),
                new XElement("property", new XAttribute("name", "mlt_service"), "avfilter.subtitles"),
                new XElement("property", new XAttribute("name", "av.filename"), "captions.srt")));
        }

        if (addKeyframedTransition)
        {
            seqTractor.Add(new XElement("transition",
                new XAttribute("id", "tr_user_keyframed"),
                new XAttribute("in", "00:00:01.000"),
                new XAttribute("out", "00:00:06.000"),
                new XElement("property", new XAttribute("name", "a_track"), "0"),
                new XElement("property", new XAttribute("name", "b_track"), "2"),
                new XElement("property", new XAttribute("name", "mlt_service"), "qtblend"),
                new XElement("property", new XAttribute("name", "rect"), "00:00:01.000=0 0 1920 1080 0;00:00:05.000=0 0 1920 1080 1")));
        }

        if (addTimedTransition)
        {
            seqTractor.Add(new XElement("transition",
                new XAttribute("id", "tr_user_dissolve"),
                new XAttribute("in", "00:00:04.000"),
                new XAttribute("out", "00:00:08.000"),
                new XElement("property", new XAttribute("name", "a_track"), "0"),
                new XElement("property", new XAttribute("name", "b_track"), "2"),
                new XElement("property", new XAttribute("name", "mlt_service"), "luma")));
        }

        var v1Tractor = new XElement("tractor",
            new XAttribute("id", "tractor_v1"),
            new XAttribute("in", "00:00:00.000"),
            new XAttribute("out", "00:00:19.983"),
            new XElement("property", new XAttribute("name", "kdenlive:track_name"), "V1"),
            lockVideoTrack ? new XElement("property", new XAttribute("name", "kdenlive:locked_track"), "1") : null,
            new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v1_a")),
            new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", "playlist_v1_b")),
            new XElement("filter",
                new XAttribute("id", "filter_v1_color"),
                new XElement("property", new XAttribute("name", "mlt_service"), "brightness"),
                new XElement("property", new XAttribute("name", "level"), "1.05")));

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("mlt",
                new XAttribute("LC_NUMERIC", "C"),
                new XAttribute("producer", "main_bin"),
                new XAttribute("version", "7.43.0"),
                new XAttribute("root", dir.Replace('\\', '/')),
                new XElement("profile",
                    new XAttribute("colorspace", "709"),
                    new XAttribute("description", "HD 1080p 60 fps"),
                    new XAttribute("display_aspect_den", "9"),
                    new XAttribute("display_aspect_num", "16"),
                    new XAttribute("frame_rate_den", "1"),
                    new XAttribute("frame_rate_num", "60"),
                    new XAttribute("height", "1080"),
                    new XAttribute("progressive", "1"),
                    new XAttribute("sample_aspect_den", "1"),
                    new XAttribute("sample_aspect_num", "1"),
                    new XAttribute("width", "1920")),
                new XElement("chain",
                    new XAttribute("id", "chain0"),
                    new XAttribute("out", "00:01:39.983"),
                    new XElement("property", new XAttribute("name", "length"), "6000"),
                    new XElement("property", new XAttribute("name", "eof"), "pause"),
                    new XElement("property", new XAttribute("name", "resource"), "synthetic-clip.mp4"),
                    new XElement("property", new XAttribute("name", "mlt_service"), "avformat-novalidate"),
                    new XElement("property", new XAttribute("name", "kdenlive:clipname"), "synthetic-clip.mp4"),
                    new XElement("property", new XAttribute("name", "kdenlive:id"), "4")),
                existingTitleProducer,
                new XElement("producer",
                    new XAttribute("id", "producer0"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", "00:05:19.983"), // realistic Kdenlive padded black track!
                    new XElement("property", new XAttribute("name", "length"), "2147483647"),
                    new XElement("property", new XAttribute("name", "eof"), "pause"),
                    new XElement("property", new XAttribute("name", "resource"), "black"),
                    new XElement("property", new XAttribute("name", "mlt_service"), "color"),
                    new XElement("property", new XAttribute("name", "kdenlive:playlistid"), "black_track")),
                new XElement("playlist",
                    new XAttribute("id", "playlist_a1_a"),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1"),
                    new XElement("blank", new XAttribute("length", "00:00:03.000")),
                    new XElement("entry",
                        new XAttribute("in", "00:00:33.000"),
                        new XAttribute("out", "00:00:47.983"),
                        new XAttribute("producer", "chain0"),
                        new XElement("property", new XAttribute("name", "kdenlive:id"), "4"))),
                new XElement("playlist",
                    new XAttribute("id", "playlist_a1_b"),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1")),
                new XElement("tractor",
                    new XAttribute("id", "tractor_a1"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", "00:00:19.983"),
                    new XElement("property", new XAttribute("name", "kdenlive:audio_track"), "1"),
                    new XElement("property", new XAttribute("name", "kdenlive:track_name"), "A1"),
                    new XElement("track", new XAttribute("hide", "video"), new XAttribute("producer", "playlist_a1_a")),
                    new XElement("track", new XAttribute("hide", "video"), new XAttribute("producer", "playlist_a1_b"))),
                new XElement("playlist",
                    new XAttribute("id", "playlist_v1_a"),
                    new XElement("entry",
                        new XAttribute("in", "00:00:30.000"),
                        new XAttribute("out", "00:00:39.983"),
                        new XAttribute("producer", "chain0"),
                        new XElement("property", new XAttribute("name", "kdenlive:id"), "4"),
                        new XElement("filter",
                            new XAttribute("id", "filter_entry_gain"),
                            new XAttribute("in", "00:00:30.000"),
                            new XAttribute("out", "00:00:39.983"),
                            new XElement("property", new XAttribute("name", "mlt_service"), "volume"),
                            new XElement("property", new XAttribute("name", "gain"), "0.9"))),
                    new XElement("entry",
                        new XAttribute("in", "00:01:00.000"),
                        new XAttribute("out", "00:01:09.983"),
                        new XAttribute("producer", "chain0"),
                        new XElement("property", new XAttribute("name", "kdenlive:id"), "4"))),
                new XElement("playlist", new XAttribute("id", "playlist_v1_b")),
                v1Tractor,
                seqTractor,
                new XElement("playlist",
                    new XAttribute("id", "main_bin"),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.activetimeline"), seqUuid),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.documentid"), "1797840000001"),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.version"), "1.1"),
                    new XElement("property", new XAttribute("name", "kdenlive:docproperties.guides"),
                        "[{\"comment\":\"Early\",\"pos\":60,\"type\":0},{\"comment\":\"Mid\",\"pos\":300,\"type\":0},{\"comment\":\"Late\",\"pos\":1000,\"type\":0}]"),
                    new XElement("property", new XAttribute("name", "xml_retain"), "1"),
                    new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", "00:01:39.983"), new XAttribute("producer", "chain0")),
                    addExistingTitle ? new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", "00:00:04.983"), new XAttribute("producer", "producer_existing_title")) : null,
                    new XElement("entry", new XAttribute("in", "00:00:00.000"), new XAttribute("out", "00:00:19.983"), new XAttribute("producer", seqUuid))),
                new XElement("tractor",
                    new XAttribute("id", "tractor_project"),
                    new XAttribute("in", "00:00:00.000"),
                    new XAttribute("out", "00:00:19.983"),
                    new XElement("property", new XAttribute("name", "kdenlive:projectTractor"), "1"),
                    new XElement("track", new XAttribute("in", "00:00:00.000"), new XAttribute("out", "00:00:19.983"), new XAttribute("producer", seqUuid)))));

        doc.Save(path);
        return path;
    }

    [Fact]
    public void Apply_CompositeTrimTitleCardRecolor_ProducesValidEditableDraft_AndPreservesOriginal()
    {
        string dir = CreateTempDir();
        try
        {
            string src = WriteSyntheticModernProject(dir, addTimedTransition: true);
            string dst = Path.Combine(dir, "synthetic-project-draft.kdenlive");
            string srcHashBefore = Sha256(src);

            string opsJson = """
                [
                  {"op":"trim","start":2.0,"end":14.5},
                  {"op":"title","text":"New title","start":0,"end":3,"color":"#FFCC00"},
                  {"op":"card","text":"Chapter 2","start":4,"end":6,"color":"#FFFFFF","background":"#222244"},
                  {"op":"recolor","text":"New title","color":"#00FF00"}
                ]
                """;

            string summary = TimelineEdit.Apply(src, dst, opsJson, TestContext.Current.CancellationToken);

            // Original file must remain byte-for-byte unchanged
            Assert.Equal(srcHashBefore, Sha256(src));
            Assert.True(File.Exists(dst));

            // Summary is human-readable and covers every step
            Assert.Contains("synthetic-project-draft.kdenlive", summary);
            Assert.Contains("12.5s", summary);
            Assert.Contains("trimmed timeline", summary);
            Assert.Contains("New title", summary);
            Assert.Contains("Chapter 2", summary);
            Assert.Contains("recolored", summary);
            Assert.Contains("#00FF00", summary);

            // Draft parses cleanly with existing KdenliveProjectParser
            var parsed = KdenliveProjectParser.ParseFile(dst);
            Assert.Equal(1920, parsed.Width);
            Assert.Equal(1080, parsed.Height);
            Assert.Equal(60, parsed.FpsNum);
            Assert.True(parsed.HasMainBin);
            Assert.True(parsed.HasDocProperties);

            var doc = LoadXml(dst);
            var root = doc.Root!;

            // 1. Project duration updated consistently to 12.5s (750 frames -> inclusive out 749 -> 00:00:12.483)
            var seq = root.Elements("tractor").Single(t => t.Attribute("id")?.Value == "{11111111-2222-3333-4444-555555555555}");
            Assert.Equal("00:00:12.483", seq.Attribute("out")?.Value);
            Assert.Equal("00:00:12.483", root.Elements("producer").Single(p => p.Attribute("id")?.Value == "producer0").Attribute("out")?.Value);
            Assert.Equal("00:00:12.483", root.Elements("tractor").Single(t => t.Attribute("id")?.Value == "tractor_project").Attribute("out")?.Value);

            // 2. Video track V1 trimmed accurately:
            //    Clip A was 0..10s (source 30..40s) -> retained 2..10s (source 32.000..39.983)
            //    Clip B was 10..20s (source 60..70s) -> retained 10..14.5s (source 60.000..64.483)
            var v1 = root.Elements("playlist").Single(p => p.Attribute("id")?.Value == "playlist_v1_a");
            var v1Entries = v1.Elements("entry").ToList();
            Assert.Equal(2, v1Entries.Count);
            Assert.Equal("00:00:32.000", v1Entries[0].Attribute("in")?.Value);
            Assert.Equal("00:00:39.983", v1Entries[0].Attribute("out")?.Value);
            Assert.Equal("00:01:00.000", v1Entries[1].Attribute("in")?.Value);
            Assert.Equal("00:01:04.483", v1Entries[1].Attribute("out")?.Value);

            // Entry-level filter preserved and clamped to new clipped range
            var entryFilter = v1Entries[0].Element("filter");
            Assert.NotNull(entryFilter);
            Assert.Equal("00:00:32.000", entryFilter!.Attribute("in")?.Value);
            Assert.Equal("00:00:39.983", entryFilter.Attribute("out")?.Value);

            // Track-level filter on V1 preserved
            var v1Tractor = root.Elements("tractor").Single(t => t.Attribute("id")?.Value == "tractor_v1");
            Assert.Contains(v1Tractor.Elements("filter"), f => f.Attribute("id")?.Value == "filter_v1_color");

            // 3. Audio track A1 aligned accurately:
            //    Was 3.0s blank + clip (source 33..48s) -> after trimming 2.0..14.5s:
            //    1.0s blank (00:00:01.000) + clip (source 33.000..44.483, duration 11.5s; 1.0 + 11.5 = 12.5s!)
            var a1 = root.Elements("playlist").Single(p => p.Attribute("id")?.Value == "playlist_a1_a");
            var a1Blank = Assert.Single(a1.Elements("blank"));
            Assert.Equal("00:00:01.000", a1Blank.Attribute("length")?.Value);
            var a1Entry = Assert.Single(a1.Elements("entry"));
            Assert.Equal("00:00:33.000", a1Entry.Attribute("in")?.Value);
            Assert.Equal("00:00:44.483", a1Entry.Attribute("out")?.Value);

            // 4. Timed transition (was 4s..8s) shifted cleanly to 2s..6s
            var timedTr = seq.Elements("transition").Single(t => t.Attribute("id")?.Value == "tr_user_dissolve");
            Assert.Equal("00:00:02.000", timedTr.Attribute("in")?.Value);
            Assert.Equal("00:00:06.000", timedTr.Attribute("out")?.Value);

            // 5. Guides in main_bin shifted & pruned (pos 60 dropped, pos 300 -> 180, pos 1000 dropped)
            var mainBin = root.Elements("playlist").Single(p => p.Attribute("id")?.Value == "main_bin");
            string guidesJson = mainBin.Elements("property").Single(p => p.Attribute("name")?.Value == "kdenlive:docproperties.guides").Value;
            Assert.DoesNotContain("\"Early\"", guidesJson);
            Assert.Contains("\"Mid\"", guidesJson);
            Assert.Contains("180", guidesJson);
            Assert.DoesNotContain("\"Late\"", guidesJson);

            // 6. Editable kdenlivetitle producers:
            //    "New title": transparent background (0,0,0,0), recolored to #00FF00 -> font-color="0,255,0,255"
            var titleProd = root.Elements("producer").Single(p =>
                p.Elements("property").Any(pr => pr.Attribute("name")?.Value == "kdenlive:clipname" && pr.Value == "New title"));
            Assert.Equal("kdenlivetitle", titleProd.Elements("property").Single(p => p.Attribute("name")?.Value == "mlt_service").Value);
            string titleXmlRaw = titleProd.Elements("property").Single(p => p.Attribute("name")?.Value == "xmldata").Value;
            var titleDoc = XDocument.Parse(titleXmlRaw);
            Assert.Equal("0,0,0,0", titleDoc.Root!.Element("background")?.Attribute("color")?.Value);
            var titleContent = titleDoc.Root!.Elements("item").Single(i => i.Attribute("type")?.Value == "QGraphicsTextItem").Element("content")!;
            Assert.Equal("New title", titleContent.Value);
            Assert.Equal("0,255,0,255", titleContent.Attribute("font-color")?.Value);

            //    "Chapter 2": solid background #222244 -> 34,34,68,255 + QGraphicsRectItem, text #FFFFFF -> 255,255,255,255
            var cardProd = root.Elements("producer").Single(p =>
                p.Elements("property").Any(pr => pr.Attribute("name")?.Value == "kdenlive:clipname" && pr.Value == "Card: Chapter 2"));
            string cardXmlRaw = cardProd.Elements("property").Single(p => p.Attribute("name")?.Value == "xmldata").Value;
            var cardDoc = XDocument.Parse(cardXmlRaw);
            Assert.Equal("34,34,68,255", cardDoc.Root!.Element("background")?.Attribute("color")?.Value);
            var cardRect = cardDoc.Root!.Elements("item").Single(i => i.Attribute("type")?.Value == "QGraphicsRectItem").Element("content")!;
            Assert.Equal("34,34,68,255", cardRect.Attribute("brushcolor")?.Value);
            var cardContent = cardDoc.Root!.Elements("item").Single(i => i.Attribute("type")?.Value == "QGraphicsTextItem").Element("content")!;
            Assert.Equal("Chapter 2", cardContent.Value);
            Assert.Equal("255,255,255,255", cardContent.Attribute("font-color")?.Value);

            // 7. Overlay video track created with qtblend compositing, both non-overlapping graphics placed with 1.0s blank between them
            var overlayPl = root.Elements("playlist").Single(p => (p.Attribute("id")?.Value ?? "").StartsWith("playlist_overlay_a_", StringComparison.Ordinal));
            var overlayChildren = overlayPl.Elements().Where(e => e.Name.LocalName is "blank" or "entry").ToList();
            Assert.Equal(3, overlayChildren.Count); // entry(0..3s), blank(1s), entry(4..6s)
            Assert.Equal("entry", overlayChildren[0].Name.LocalName);
            Assert.Equal("00:00:02.983", overlayChildren[0].Attribute("out")?.Value);
            Assert.Equal("blank", overlayChildren[1].Name.LocalName);
            Assert.Equal("00:00:01.000", overlayChildren[1].Attribute("length")?.Value);
            Assert.Equal("entry", overlayChildren[2].Name.LocalName);
            Assert.Equal("00:00:01.983", overlayChildren[2].Attribute("out")?.Value);

            // Both new producers appear BEFORE any playlist/tractor in <mlt> and are registered in main_bin
            var rootChildren = root.Elements().ToList();
            int firstPlaylistIdx = rootChildren.FindIndex(e => e.Name.LocalName is "playlist" or "tractor");
            Assert.True(rootChildren.IndexOf(titleProd) < firstPlaylistIdx);
            Assert.True(rootChildren.IndexOf(cardProd) < firstPlaylistIdx);
            Assert.Contains(mainBin.Elements("entry"), e => e.Attribute("producer")?.Value == titleProd.Attribute("id")?.Value);
            Assert.Contains(mainBin.Elements("entry"), e => e.Attribute("producer")?.Value == cardProd.Attribute("id")?.Value);
            Assert.Contains(seq.Elements("transition"), t =>
                t.Elements("property").Any(p => p.Attribute("name")?.Value == "mlt_service" && p.Value == "qtblend") &&
                t.Elements("property").Any(p => p.Attribute("name")?.Value == "b_track" && p.Value == "3"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Apply_OverlappingTitles_AllocateStackedOverlayTracks_AndExtendTimelineWhenNeeded()
    {
        string dir = CreateTempDir();
        try
        {
            string src = WriteSyntheticModernProject(dir);
            string dst = Path.Combine(dir, "stacked-overlays.kdenlive");

            string opsJson = """
                [
                  {"op":"title","text":"Lower Third","start":1.0,"end":5.0,"color":"#FFFFFF"},
                  {"op":"title","text":"Badge Top","start":3.0,"end":22.0,"color":"#00FFFF"}
                ]
                """;

            TimelineEdit.Apply(src, dst, opsJson, TestContext.Current.CancellationToken);

            var doc = LoadXml(dst);
            var root = doc.Root!;
            var overlayPlaylists = root.Elements("playlist")
                .Where(p => (p.Attribute("id")?.Value ?? "").StartsWith("playlist_overlay_a_", StringComparison.Ordinal))
                .ToList();

            // Overlapping intervals [1..5] and [3..22] MUST use two distinct overlay tracks
            Assert.Equal(2, overlayPlaylists.Count);
            Assert.Equal("00:00:01.000", overlayPlaylists[0].Elements("blank").Single().Attribute("length")?.Value);
            Assert.Equal("00:00:03.000", overlayPlaylists[1].Elements("blank").Single().Attribute("length")?.Value);

            // Project duration expanded to 22.0s (out 00:00:21.983)
            var seq = root.Elements("tractor").Single(t => t.Attribute("id")?.Value == "{11111111-2222-3333-4444-555555555555}");
            Assert.Equal("00:00:21.983", seq.Attribute("out")?.Value);
            Assert.Equal("4", seq.Elements("property").Single(p => p.Attribute("name")?.Value == "kdenlive:sequenceproperties.tracksCount").Value);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Apply_RecolorsExistingTitleWithXmlEntities_WithoutAlteringOtherTextItems()
    {
        string dir = CreateTempDir();
        try
        {
            string src = WriteSyntheticModernProject(dir, addExistingTitle: true);
            string dst = Path.Combine(dir, "recolored-existing.kdenlive");

            string opsJson = """[{"op":"recolor","text":"Jason's Roof & Co","color":"#123456"}]""";
            TimelineEdit.Apply(src, dst, opsJson, TestContext.Current.CancellationToken);

            var doc = LoadXml(dst);
            var prod = doc.Root!.Elements("producer").Single(p => p.Attribute("id")?.Value == "producer_existing_title");
            var titleDoc = XDocument.Parse(prod.Elements("property").Single(p => p.Attribute("name")?.Value == "xmldata").Value);
            var contents = titleDoc.Root!.Elements("item").Select(i => i.Element("content")!).ToList();

            Assert.Equal("Jason's Roof & Co", contents[0].Value);
            Assert.Equal("18,52,86,255", contents[0].Attribute("font-color")?.Value);
            Assert.Equal("Subtitle Unchanged", contents[1].Value);
            Assert.Equal("200,200,200,255", contents[1].Attribute("font-color")?.Value);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Apply_IntegerFrameAndNtscProject_PreservesFrameConventionAndExactTiming()
    {
        string dir = CreateTempDir();
        try
        {
            // Legacy/integer-frame 30000/1001 NTSC project using integer frame numbers
            string src = Path.Combine(dir, "ntsc-frames.kdenlive");
            string dst = Path.Combine(dir, "ntsc-frames-v2.kdenlive");
            var ntscDoc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement("mlt",
                    new XAttribute("LC_NUMERIC", "C"),
                    new XAttribute("producer", "main_bin"),
                    new XAttribute("version", "7.30.0"),
                    new XElement("profile",
                        new XAttribute("width", "1280"),
                        new XAttribute("height", "720"),
                        new XAttribute("frame_rate_num", "30000"),
                        new XAttribute("frame_rate_den", "1001")),
                    new XElement("producer",
                        new XAttribute("id", "black_track"),
                        new XAttribute("in", "0"),
                        new XAttribute("out", "599"),
                        new XElement("property", new XAttribute("name", "mlt_service"), "color"),
                        new XElement("property", new XAttribute("name", "resource"), "black"),
                        new XElement("property", new XAttribute("name", "kdenlive:playlistid"), "black_track")),
                    new XElement("chain",
                        new XAttribute("id", "chain0"),
                        new XAttribute("out", "899"),
                        new XElement("property", new XAttribute("name", "resource"), "clip.mp4"),
                        new XElement("property", new XAttribute("name", "mlt_service"), "avformat")),
                    new XElement("playlist",
                        new XAttribute("id", "playlist0"),
                        new XElement("entry", new XAttribute("in", "100"), new XAttribute("out", "699"), new XAttribute("producer", "chain0"))),
                    new XElement("tractor",
                        new XAttribute("id", "maintractor"),
                        new XAttribute("in", "0"),
                        new XAttribute("out", "599"),
                        new XElement("track", new XAttribute("producer", "black_track")),
                        new XElement("track", new XAttribute("producer", "playlist0"))),
                    new XElement("playlist",
                        new XAttribute("id", "main_bin"),
                        new XElement("entry", new XAttribute("in", "0"), new XAttribute("out", "899"), new XAttribute("producer", "chain0")))));
            ntscDoc.Save(src);

            string opsJson = """[{"op":"trim","start":2.0,"end":12.0}]""";
            TimelineEdit.Apply(src, dst, opsJson, TestContext.Current.CancellationToken);

            var outDoc = LoadXml(dst);
            var pl = outDoc.Root!.Elements("playlist").Single(p => p.Attribute("id")?.Value == "playlist0");
            var entry = Assert.Single(pl.Elements("entry"));

            // At 30000/1001 fps: 2.0s = 60 frames, 12.0s = 360 frames -> retained 300 frames -> in=160, out=459 (integer format preserved!)
            Assert.Equal("160", entry.Attribute("in")?.Value);
            Assert.Equal("459", entry.Attribute("out")?.Value);
            Assert.Equal("299", outDoc.Root!.Elements("tractor").Single(t => t.Attribute("id")?.Value == "maintractor").Attribute("out")?.Value);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Apply_ExistingSyntheticRepoFixture_RoundTrip2Clip_EditsSafelyInTempCopy()
    {
        string repoRoot = FindRepoRoot();
        string fixture = Path.Combine(repoRoot, ".work", "evidence", "kdenlive-roundtrip", "roundtrip-2clip.kdenlive");
        if (!File.Exists(fixture)) return; // Skip cleanly if synthetic roundtrip artifact wasn't generated

        string dir = CreateTempDir();
        try
        {
            string copySrc = Path.Combine(dir, "roundtrip-copy.kdenlive");
            string dst = Path.Combine(dir, "roundtrip-edited.kdenlive");
            File.Copy(fixture, copySrc);

            string opsJson = """
                [
                  {"op":"trim","start":1.0,"end":10.0},
                  {"op":"title","text":"Fixture Title","start":0.5,"end":3.5,"color":"#FFEE00"}
                ]
                """;
            string summary = TimelineEdit.Apply(copySrc, dst, opsJson, TestContext.Current.CancellationToken);
            Assert.Contains("roundtrip-edited.kdenlive", summary);
            Assert.Contains("9s", summary);

            var outDoc = LoadXml(dst);
            // Verify qtblend added for BOTH existing V1 (track index 2) and new V2 overlay (track index 3)
            var seq = outDoc.Root!.Elements("tractor").Single(t => t.Elements("property").Any(p => p.Attribute("name")?.Value == "kdenlive:producer_type" && p.Value == "17"));
            Assert.Contains(seq.Elements("transition"), t => t.Elements("property").Any(p => p.Attribute("name")?.Value == "b_track" && p.Value == "2"));
            Assert.Contains(seq.Elements("transition"), t => t.Elements("property").Any(p => p.Attribute("name")?.Value == "b_track" && p.Value == "3"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Apply_EnforcesPathSafety_NoOverwrite_SameFolderOnly_AndCancellation()
    {
        string dir = CreateTempDir();
        string otherDir = CreateTempDir();
        try
        {
            string src = WriteSyntheticModernProject(dir);
            string existingOther = WriteSyntheticModernProject(dir, "already-exists.kdenlive");
            string srcHash = Sha256(src);
            string existingHash = Sha256(existingOther);
            string ops = """[{"op":"trim","start":0,"end":5}]""";

            // Same filename (overwrite original) -> refused
            Assert.Throws<InvalidOperationException>(() => TimelineEdit.Apply(src, src, ops, TestContext.Current.CancellationToken));
            Assert.Equal(srcHash, Sha256(src));

            // Existing destination file -> refused
            Assert.Throws<IOException>(() => TimelineEdit.Apply(src, existingOther, ops, TestContext.Current.CancellationToken));
            Assert.Equal(existingHash, Sha256(existingOther));

            // Different folder -> refused
            Assert.Throws<ArgumentException>(() => TimelineEdit.Apply(src, Path.Combine(otherDir, "out.kdenlive"), ops, TestContext.Current.CancellationToken));

            // Wrong extension -> refused
            Assert.Throws<ArgumentException>(() => TimelineEdit.Apply(src, Path.Combine(dir, "out.mp4"), ops, TestContext.Current.CancellationToken));

            // Cancelled token -> throws OperationCanceledException and writes nothing
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            string cancelledDst = Path.Combine(dir, "cancelled.kdenlive");
            Assert.Throws<OperationCanceledException>(() => TimelineEdit.Apply(src, cancelledDst, ops, cts.Token));
            Assert.False(File.Exists(cancelledDst));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(otherDir, true); } catch { }
        }
    }

    [Fact]
    public void Apply_RefusesUnsafeXmlDtdXxe_AndUnsupportedComplexConstructs()
    {
        string dir = CreateTempDir();
        try
        {
            // 1. Unsafe DTD / XXE payload in source XML
            string xxePath = Path.Combine(dir, "unsafe-xxe.kdenlive");
            File.WriteAllText(xxePath, """
                <?xml version="1.0" encoding="utf-8"?>
                <!DOCTYPE mlt [ <!ENTITY leak SYSTEM "file:///C:/Windows/win.ini"> ]>
                <mlt><profile width="1920" height="1080" frame_rate_num="60" frame_rate_den="1"/>&leak;</mlt>
                """);
            Assert.Throws<InvalidDataException>(() =>
                TimelineEdit.Apply(xxePath, Path.Combine(dir, "xxe-out.kdenlive"), """[{"op":"trim","start":0,"end":5}]""", TestContext.Current.CancellationToken));

            // 2. Locked track refused on trim
            string lockedPath = WriteSyntheticModernProject(dir, "locked.kdenlive", lockVideoTrack: true);
            Assert.Throws<InvalidOperationException>(() =>
                TimelineEdit.Apply(lockedPath, Path.Combine(dir, "locked-out.kdenlive"), """[{"op":"trim","start":1,"end":5}]""", TestContext.Current.CancellationToken));

            // 3. External subtitle track refused on trim with start > 0
            string subsPath = WriteSyntheticModernProject(dir, "subs.kdenlive", addExternalSubtitles: true);
            Assert.Throws<NotSupportedException>(() =>
                TimelineEdit.Apply(subsPath, Path.Combine(dir, "subs-out.kdenlive"), """[{"op":"trim","start":2,"end":10}]""", TestContext.Current.CancellationToken));

            // 4. Keyframed timeline transition refused on trim with start > 0
            string kfPath = WriteSyntheticModernProject(dir, "keyframed.kdenlive", addKeyframedTransition: true);
            Assert.Throws<NotSupportedException>(() =>
                TimelineEdit.Apply(kfPath, Path.Combine(dir, "kf-out.kdenlive"), """[{"op":"trim","start":2,"end":10}]""", TestContext.Current.CancellationToken));

            // 5. Unsupported operations & invalid arguments
            string normalPath = WriteSyntheticModernProject(dir, "normal.kdenlive");
            Assert.Throws<NotSupportedException>(() =>
                TimelineEdit.Apply(normalPath, Path.Combine(dir, "bad-op.kdenlive"), """[{"op":"render","target":"out.mp4"}]""", TestContext.Current.CancellationToken));
            Assert.Throws<ArgumentException>(() =>
                TimelineEdit.Apply(normalPath, Path.Combine(dir, "bad-json.kdenlive"), """{"op":"trim","start":0,"end":5}""", TestContext.Current.CancellationToken));
            Assert.Throws<ArgumentException>(() =>
                TimelineEdit.Apply(normalPath, Path.Combine(dir, "empty-ops.kdenlive"), "[]", TestContext.Current.CancellationToken));
            Assert.Throws<ArgumentException>(() =>
                TimelineEdit.Apply(normalPath, Path.Combine(dir, "bad-color.kdenlive"), """[{"op":"title","text":"Hi","start":0,"end":2,"color":"yellow"}]""", TestContext.Current.CancellationToken));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                TimelineEdit.Apply(normalPath, Path.Combine(dir, "bad-range.kdenlive"), """[{"op":"trim","start":5,"end":2}]""", TestContext.Current.CancellationToken));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                TimelineEdit.Apply(normalPath, Path.Combine(dir, "past-end.kdenlive"), """[{"op":"trim","start":99,"end":120}]""", TestContext.Current.CancellationToken));
            Assert.Throws<InvalidOperationException>(() =>
                TimelineEdit.Apply(normalPath, Path.Combine(dir, "missing-title.kdenlive"), """[{"op":"recolor","text":"Does Not Exist","color":"#00FF00"}]""", TestContext.Current.CancellationToken));

            // 6. Unsafe inner xmldata containing DTD refused on recolor
            string innerXxePath = WriteSyntheticModernProject(dir, "inner-xxe.kdenlive", addExistingTitle: true);
            var innerDoc = LoadXml(innerXxePath);
            var xmlProp = innerDoc.Root!.Elements("producer")
                .Single(p => p.Attribute("id")?.Value == "producer_existing_title")
                .Elements("property").Single(p => p.Attribute("name")?.Value == "xmldata");
            xmlProp.Value = "<!DOCTYPE kdenlivetitle [ <!ENTITY x SYSTEM \"file:///c:/windows/win.ini\"> ]><kdenlivetitle>&x;</kdenlivetitle>";
            innerDoc.Save(innerXxePath);
            Assert.Throws<InvalidDataException>(() =>
                TimelineEdit.Apply(innerXxePath, Path.Combine(dir, "inner-xxe-out.kdenlive"), """[{"op":"recolor","text":"Intro Title","color":"#00FF00"}]""", TestContext.Current.CancellationToken));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Apply_TitleBeforeTrim_AndRecolorCardTextAndBackground_AndTractorIdWithUuidProperty()
    {
        string dir = CreateTempDir();
        try
        {
            // Simulate modern Kdenlive 24+ where sequence tractor id="tractor4" and kdenlive:uuid="{uuid}"
            string src = WriteSyntheticModernProject(dir, "kdenlive24-seq.kdenlive");
            var rawDoc = LoadXml(src);
            const string uuid = "{11111111-2222-3333-4444-555555555555}";
            var seq = rawDoc.Root!.Elements("tractor").Single(t => t.Attribute("id")?.Value == uuid);
            seq.SetAttributeValue("id", "tractor4");
            rawDoc.Root!.Elements("playlist").Single(p => p.Attribute("id")?.Value == "main_bin")
                .Elements("entry").Single(e => e.Attribute("producer")?.Value == uuid)
                .SetAttributeValue("producer", "tractor4");
            rawDoc.Root!.Elements("tractor").Single(t => t.Attribute("id")?.Value == "tractor_project")
                .Elements("track").Single(t => t.Attribute("producer")?.Value == uuid)
                .SetAttributeValue("producer", "tractor4");
            rawDoc.Save(src);

            string dst = Path.Combine(dir, "kdenlive24-seq-edited.kdenlive");
            string opsJson = """
                [
                  {"op":"title","text":"Persistent Banner","start":1.0,"end":8.0,"color":"#FF0000"},
                  {"op":"trim","start":2.0,"end":6.0},
                  {"op":"card","text":"End Card","start":2.5,"end":4.0,"color":"#EEEEEE","background":"#112233"},
                  {"op":"recolor","text":"End Card","color":"#00CCFF","background":"#331122"}
                ]
                """;

            string summary = TimelineEdit.Apply(src, dst, opsJson, TestContext.Current.CancellationToken);
            Assert.Contains("4s", summary);

            var outDoc = LoadXml(dst);
            var outSeq = outDoc.Root!.Elements("tractor").Single(t => t.Attribute("id")?.Value == "tractor4");
            Assert.Equal("00:00:03.983", outSeq.Attribute("out")?.Value);

            // Banner was 1..8s, trimmed to 2..6s -> now 0..4s on overlay track with in=00:00:01.000, out=00:00:04.983!
            var overlayPlaylists = outDoc.Root!.Elements("playlist")
                .Where(p => (p.Attribute("id")?.Value ?? "").StartsWith("playlist_overlay_a_", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, overlayPlaylists.Count); // End Card at 2.5..4.0 overlaps Banner 0..4.0 -> stacked track!

            var bannerEntry = Assert.Single(overlayPlaylists[0].Elements("entry"));
            Assert.Equal("00:00:01.000", bannerEntry.Attribute("in")?.Value);
            Assert.Equal("00:00:04.983", bannerEntry.Attribute("out")?.Value);

            // End Card recolored both text (#00CCFF -> 0,204,255,255) and background (#331122 -> 51,17,34,255)
            var cardProd = outDoc.Root!.Elements("producer").Single(p =>
                p.Elements("property").Any(pr => pr.Attribute("name")?.Value == "kdenlive:clipname" && pr.Value == "Card: End Card"));
            var cardTitleDoc = XDocument.Parse(cardProd.Elements("property").Single(p => p.Attribute("name")?.Value == "xmldata").Value);
            Assert.Equal("51,17,34,255", cardTitleDoc.Root!.Element("background")?.Attribute("color")?.Value);
            Assert.Equal("51,17,34,255", cardTitleDoc.Root!.Elements("item").Single(i => i.Attribute("type")?.Value == "QGraphicsRectItem").Element("content")?.Attribute("brushcolor")?.Value);
            Assert.Equal("0,204,255,255", cardTitleDoc.Root!.Elements("item").Single(i => i.Attribute("type")?.Value == "QGraphicsTextItem").Element("content")?.Attribute("font-color")?.Value);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kitecue.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root.");
    }
}
