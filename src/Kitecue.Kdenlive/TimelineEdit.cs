using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Kitecue.Kdenlive;

/// <summary>
/// Safe, XML-structural Kdenlive draft editing engine for MLT7 / Kdenlive 23-26+ project files.
/// Preserves original files untouched, writes only to a new .kdenlive file in the same folder,
/// rejects unsafe XML (DTD/XXE), preserves complex project structure, and refuses unsupported edits.
/// </summary>
public static class TimelineEdit
{
    private const long MaxInputBytes = 50L * 1024 * 1024; // 50 MB guard against pathological files
    private const long MaxXmlCharacters = 50_000_000;
    private const string DefaultFontFamily = "Segoe UI";

    private sealed record RgbaColor(byte R, byte G, byte B, byte A)
    {
        public string ToMltCsv() => $"{R},{G},{B},{A}";
        public string ToHex() => A == 255 ? $"#{R:X2}{G:X2}{B:X2}" : $"#{R:X2}{G:X2}{B:X2}{A:X2}";
    }

    private sealed record ProjectProfile(int Width, int Height, int FpsNum, int FpsDen, bool UsesTimecode)
    {
        public double Fps => (double)FpsNum / FpsDen;

        public int SecondsToFrames(double seconds)
            => (int)Math.Round(seconds * FpsNum / FpsDen, MidpointRounding.AwayFromZero);

        public double FramesToSeconds(int frames)
            => (double)frames * FpsDen / FpsNum;

        public string FormatFramePosition(int frameIndex)
        {
            if (frameIndex < 0) frameIndex = 0;
            if (!UsesTimecode)
                return frameIndex.ToString(CultureInfo.InvariantCulture);
            return FormatTimecode(frameIndex);
        }

        public string FormatFrameDuration(int frameCount)
        {
            if (frameCount < 0) frameCount = 0;
            if (!UsesTimecode)
                return frameCount.ToString(CultureInfo.InvariantCulture);
            return FormatTimecode(frameCount);
        }

        public string FormatTimecode(int frames)
        {
            long totalMs = (long)Math.Round((frames * 1000.0 * FpsDen) / FpsNum, MidpointRounding.AwayFromZero);
            if (totalMs < 0) totalMs = 0;
            long hh = totalMs / 3_600_000;
            long mm = (totalMs % 3_600_000) / 60_000;
            long ss = (totalMs % 60_000) / 1_000;
            long ms = totalMs % 1_000;
            return string.Create(CultureInfo.InvariantCulture, $"{hh:D2}:{mm:D2}:{ss:D2}.{ms:D3}");
        }

        public int ParseTimeToFrames(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return 0;
            string s = raw.Trim();
            if (s.Contains(':'))
            {
                string[] parts = s.Replace(',', '.').Replace(';', ':').Split(':');
                if (parts.Length == 3 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double h) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double m) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                {
                    double totalSec = h * 3600.0 + m * 60.0 + sec;
                    return SecondsToFrames(totalSec);
                }
                if (parts.Length == 4 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hh) &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mm) &&
                    int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ss) &&
                    int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ff))
                {
                    int wholeSecFrames = SecondsToFrames(hh * 3600.0 + mm * 60.0 + ss);
                    return wholeSecFrames + ff;
                }
                throw new InvalidDataException($"Malformed MLT timecode '{raw}'.");
            }

            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double frameNum))
                return (int)Math.Round(frameNum, MidpointRounding.AwayFromZero);

            throw new InvalidDataException($"Malformed MLT frame value '{raw}'.");
        }
    }

    private sealed record SequenceTrackInfo(
        int TrackIndex,
        XElement TrackRefElement,
        string ProducerId,
        bool IsBlackTrack,
        bool IsAudioTrack,
        XElement? TrackTractor,
        IReadOnlyList<XElement> Playlists);

    private sealed record PlaylistSegment(
        bool IsBlank,
        int StartFrame,
        int DurationFrames,
        XElement? EntryElement,
        int EntryInFrame,
        int EntryOutFrame);

    private abstract record TimelineOp;
    private sealed record TrimOp(double StartSec, double EndSec) : TimelineOp;
    private sealed record TitleOp(string Text, double StartSec, double EndSec, RgbaColor Color, string? FontFamily, int? FontSizePx) : TimelineOp;
    private sealed record CardOp(string Text, double StartSec, double EndSec, RgbaColor Color, RgbaColor Background, string? FontFamily, int? FontSizePx) : TimelineOp;
    private sealed record RecolorOp(string Text, RgbaColor? Color, RgbaColor? Background) : TimelineOp;

    /// <summary>
    /// Applies a JSON array of timeline operations to a Kdenlive project XML file and writes a new
    /// same-folder .kdenlive draft without modifying or overwriting the source project.
    /// </summary>
    public static string Describe(string path)
    {
        var source = new FileInfo(path);
        if(!source.Exists || source.Length>MaxInputBytes || !source.Extension.Equals(".kdenlive",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a saved Kdenlive project under 50 MB.");
        var root=LoadSafeXmlDocument(source.FullName).Root ?? throw new InvalidDataException("No project data.");
        var profile=ReadProfile(root);
        var frames=ComputeSequenceDurationFrames(root,FindActiveSequenceTractor(root),profile);
        return FormattableString.Invariant($"{profile.Width}×{profile.Height}, {profile.Fps:0.###} fps, {profile.FramesToSeconds(frames):0.###} seconds");
    }

    public static string Apply(string sourcePath, string outputPath, string operationsJson, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var (fullSource, fullOutput) = ValidatePaths(sourcePath, outputPath);
        var operations = ParseOperations(operationsJson);

        ct.ThrowIfCancellationRequested();
        XDocument doc = LoadSafeXmlDocument(fullSource);
        XElement root = doc.Root ?? throw new InvalidDataException("Kdenlive project XML is empty.");
        if (!string.Equals(root.Name.LocalName, "mlt", StringComparison.Ordinal))
            throw new InvalidDataException($"Expected root <mlt> element, found <{root.Name.LocalName}>.");

        ProjectProfile profile = ReadProfile(root);
        XElement sequenceTractor = FindActiveSequenceTractor(root);

        var summaryParts = new List<string>(operations.Count);
        foreach (var op in operations)
        {
            ct.ThrowIfCancellationRequested();
            string stepSummary = op switch
            {
                TrimOp trim => ApplyTrim(root, sequenceTractor, profile, trim),
                TitleOp title => ApplyTitleOrCard(root, sequenceTractor, profile, title.Text, title.StartSec, title.EndSec, title.Color, background: null, title.FontFamily, title.FontSizePx, isCard: false),
                CardOp card => ApplyTitleOrCard(root, sequenceTractor, profile, card.Text, card.StartSec, card.EndSec, card.Color, card.Background, card.FontFamily, card.FontSizePx, isCard: true),
                RecolorOp recolor => ApplyRecolor(root, recolor),
                _ => throw new NotSupportedException($"Unsupported operation type '{op.GetType().Name}'.")
            };
            summaryParts.Add(stepSummary);
        }

        ct.ThrowIfCancellationRequested();
        WriteDraftAtomically(doc, fullOutput, ct);

        int finalFrames = ComputeSequenceDurationFrames(root, sequenceTractor, profile);
        double finalSec = profile.FramesToSeconds(finalFrames);
        string outFileName = Path.GetFileName(fullOutput);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Created draft '{outFileName}' ({finalSec:0.##}s at {profile.Fps:0.##} fps): {string.Join("; ", summaryParts)}.");
    }

    private static (string FullSource, string FullOutput) ValidatePaths(string sourcePath, string outputPath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("Source Kdenlive project path is required.", nameof(sourcePath));
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Output draft path is required.", nameof(outputPath));

        string fullSource = Path.GetFullPath(sourcePath);
        string fullOutput = Path.GetFullPath(outputPath);

        if (!File.Exists(fullSource))
            throw new FileNotFoundException($"Source Kdenlive project not found: '{fullSource}'.", fullSource);

        if (!fullSource.EndsWith(".kdenlive", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Source file must have a .kdenlive extension: '{sourcePath}'.", nameof(sourcePath));

        if (!fullOutput.EndsWith(".kdenlive", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Output draft must have a .kdenlive extension: '{outputPath}'.", nameof(outputPath));

        string? sourceDir = Path.GetDirectoryName(fullSource);
        string? outputDir = Path.GetDirectoryName(fullOutput);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (string.IsNullOrEmpty(sourceDir) || string.IsNullOrEmpty(outputDir) ||
            !string.Equals(sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                outputDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                pathComparison))
        {
            throw new ArgumentException(
                $"Output draft must be in the same folder as the source project ('{sourceDir}'), not '{outputDir}'.",
                nameof(outputPath));
        }

        if (string.Equals(fullSource, fullOutput, pathComparison))
            throw new InvalidOperationException("Refused to overwrite the original Kdenlive project. Provide a new .kdenlive filename.");

        if (File.Exists(fullOutput))
            throw new IOException($"Output draft already exists and will not be overwritten: '{fullOutput}'.");

        var fi = new FileInfo(fullSource);
        if (fi.Length == 0)
            throw new InvalidDataException($"Source Kdenlive project is empty: '{fullSource}'.");
        if (fi.Length > MaxInputBytes)
            throw new InvalidDataException($"Source Kdenlive project exceeds safe XML size limit ({MaxInputBytes / (1024 * 1024)} MB).");

        return (fullSource, fullOutput);
    }

    private static XmlReaderSettings CreateSafeXmlReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxXmlCharacters,
        MaxCharactersFromEntities = 0,
        IgnoreWhitespace = false
    };

    private static XDocument LoadSafeXmlDocument(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var xr = XmlReader.Create(fs, CreateSafeXmlReaderSettings());
            return XDocument.Load(xr, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Refused unsafe or malformed Kdenlive XML: {ex.Message}", ex);
        }
    }

    private static XDocument ParseSafeInnerXml(string xml, string context)
    {
        try
        {
            using var sr = new StringReader(xml);
            using var xr = XmlReader.Create(sr, CreateSafeXmlReaderSettings());
            return XDocument.Load(xr, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Refused unsafe or malformed XML in {context}: {ex.Message}", ex);
        }
    }

    private static List<TimelineOp> ParseOperations(string operationsJson)
    {
        if (string.IsNullOrWhiteSpace(operationsJson))
            throw new ArgumentException("operationsJson must be a non-empty JSON array of operations.", nameof(operationsJson));

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(operationsJson);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid operationsJson syntax: {ex.Message}", nameof(operationsJson), ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("operationsJson must be a JSON array of operation objects.", nameof(operationsJson));

            var ops = new List<TimelineOp>();
            int index = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"Operation at index {index} must be a JSON object.", nameof(operationsJson));

                if (!item.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"Operation at index {index} is missing a string 'op' field.", nameof(operationsJson));

                string opName = (opEl.GetString() ?? "").Trim().ToLowerInvariant();
                switch (opName)
                {
                    case "trim":
                    {
                        double start = GetRequiredFiniteDouble(item, "start", index, "trim");
                        double end = GetRequiredFiniteDouble(item, "end", index, "trim");
                        if (start < 0)
                            throw new ArgumentOutOfRangeException(nameof(operationsJson), $"Operation {index} (trim): 'start' ({start}) cannot be negative.");
                        if (end <= start)
                            throw new ArgumentOutOfRangeException(nameof(operationsJson), $"Operation {index} (trim): 'end' ({end}) must be greater than 'start' ({start}).");
                        ops.Add(new TrimOp(start, end));
                        break;
                    }
                    case "title":
                    {
                        string text = GetRequiredNonEmptyString(item, "text", index, "title");
                        double start = GetRequiredFiniteDouble(item, "start", index, "title");
                        double end = GetRequiredFiniteDouble(item, "end", index, "title");
                        ValidateInterval(start, end, index, "title");
                        string colorRaw = GetOptionalString(item, "color") ?? "#FFFFFF";
                        var color = ParseHexColor(colorRaw, $"Operation {index} (title) color");
                        string? font = GetOptionalString(item, "font");
                        int? size = GetOptionalPositiveInt(item, "size", index, "title");
                        ops.Add(new TitleOp(text, start, end, color, font, size));
                        break;
                    }
                    case "card":
                    {
                        string text = GetRequiredNonEmptyString(item, "text", index, "card");
                        double start = GetRequiredFiniteDouble(item, "start", index, "card");
                        double end = GetRequiredFiniteDouble(item, "end", index, "card");
                        ValidateInterval(start, end, index, "card");
                        string colorRaw = GetOptionalString(item, "color") ?? "#FFFFFF";
                        string bgRaw = GetOptionalString(item, "background") ?? "#101420";
                        var color = ParseHexColor(colorRaw, $"Operation {index} (card) color");
                        var bg = ParseHexColor(bgRaw, $"Operation {index} (card) background");
                        string? font = GetOptionalString(item, "font");
                        int? size = GetOptionalPositiveInt(item, "size", index, "card");
                        ops.Add(new CardOp(text, start, end, color, bg, font, size));
                        break;
                    }
                    case "recolor":
                    {
                        string text = GetRequiredNonEmptyString(item, "text", index, "recolor");
                        string? colorRaw = GetOptionalString(item, "color");
                        string? bgRaw = GetOptionalString(item, "background");
                        if (string.IsNullOrWhiteSpace(colorRaw) && string.IsNullOrWhiteSpace(bgRaw))
                            throw new ArgumentException($"Operation {index} (recolor) must specify 'color' and/or 'background'.", nameof(operationsJson));
                        RgbaColor? color = string.IsNullOrWhiteSpace(colorRaw) ? null : ParseHexColor(colorRaw, $"Operation {index} (recolor) color");
                        RgbaColor? bg = string.IsNullOrWhiteSpace(bgRaw) ? null : ParseHexColor(bgRaw, $"Operation {index} (recolor) background");
                        ops.Add(new RecolorOp(text, color, bg));
                        break;
                    }
                    default:
                        throw new NotSupportedException(
                            $"Unsupported operation '{opName}' at index {index}. Supported operations are: trim, title, card, recolor.");
                }

                index++;
            }

            if (ops.Count == 0)
                throw new ArgumentException("operationsJson must contain at least one operation.", nameof(operationsJson));

            return ops;
        }
    }

    private static void ValidateInterval(double start, double end, int index, string opName)
    {
        if (start < 0)
            throw new ArgumentOutOfRangeException(nameof(start), $"Operation {index} ({opName}): 'start' ({start}) cannot be negative.");
        if (end <= start)
            throw new ArgumentOutOfRangeException(nameof(end), $"Operation {index} ({opName}): 'end' ({end}) must be greater than 'start' ({start}).");
    }

    private static double GetRequiredFiniteDouble(JsonElement obj, string prop, int index, string opName)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double val) ||
            double.IsNaN(val) || double.IsInfinity(val))
        {
            throw new ArgumentException($"Operation {index} ({opName}) requires a finite numeric '{prop}' field.");
        }
        return val;
    }

    private static string GetRequiredNonEmptyString(JsonElement obj, string prop, int index, string opName)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
            throw new ArgumentException($"Operation {index} ({opName}) requires a non-empty string '{prop}' field.");
        return el.GetString()!;
    }

    private static string? GetOptionalString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"Optional property '{prop}' must be a string.");
        return el.GetString();
    }

    private static int? GetOptionalPositiveInt(JsonElement obj, string prop, int index, string opName)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int v) || v <= 0)
            throw new ArgumentException($"Operation {index} ({opName}): optional '{prop}' must be a positive integer.");
        return v;
    }

    private static RgbaColor ParseHexColor(string raw, string label)
    {
        string s = raw.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3)
        {
            s = string.Create(6, s, (span, src) =>
            {
                span[0] = src[0]; span[1] = src[0];
                span[2] = src[1]; span[3] = src[1];
                span[4] = src[2]; span[5] = src[2];
            });
        }
        if (s.Length is not (6 or 8))
            throw new ArgumentException($"Invalid {label} '{raw}'. Expected hex color like '#FFCC00' or '#FFCC00FF'.");

        if (!byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            throw new ArgumentException($"Invalid {label} '{raw}'. Expected hex color like '#FFCC00'.");
        }

        byte a = 255;
        if (s.Length == 8 && !byte.TryParse(s.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a))
            throw new ArgumentException($"Invalid {label} '{raw}'. Invalid alpha hex digits.");

        return new RgbaColor(r, g, b, a);
    }

    private static ProjectProfile ReadProfile(XElement root)
    {
        var profile = root.Element("profile")
            ?? throw new InvalidDataException("Kdenlive project is missing a <profile> element.");

        if (!int.TryParse(profile.Attribute("width")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) || width <= 0 ||
            !int.TryParse(profile.Attribute("height")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height) || height <= 0 ||
            !int.TryParse(profile.Attribute("frame_rate_num")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fpsNum) || fpsNum <= 0 ||
            !int.TryParse(profile.Attribute("frame_rate_den")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fpsDen) || fpsDen <= 0)
        {
            throw new InvalidDataException("Kdenlive <profile> has invalid width, height, or frame rate attributes.");
        }

        bool usesTimecode = DetectTimecodeConvention(root);
        return new ProjectProfile(width, height, fpsNum, fpsDen, usesTimecode);
    }

    private static bool DetectTimecodeConvention(XElement root)
    {
        foreach (var attr in root.Descendants().SelectMany(e => new[] { e.Attribute("out"), e.Attribute("in"), e.Attribute("length") }))
        {
            if (attr is null || string.IsNullOrWhiteSpace(attr.Value)) continue;
            if (attr.Value.Contains(':')) return true;
            if (int.TryParse(attr.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return false;
        }
        return true; // Modern Kdenlive default
    }

    private static XElement FindActiveSequenceTractor(XElement root)
    {
        var tractors = root.Elements("tractor").ToList();
        if (tractors.Count == 0)
            throw new InvalidDataException("Kdenlive project contains no timeline <tractor> elements.");

        var mainBin = FindMainBin(root);
        string? activeUuid = GetPropertyValue(mainBin, "kdenlive:docproperties.activetimeline")
                             ?? GetPropertyValue(mainBin, "kdenlive:docproperties.openSequence")
                             ?? GetPropertyValue(mainBin, "kdenlive:docproperties.uuid");

        if (!string.IsNullOrWhiteSpace(activeUuid))
        {
            var match = tractors.FirstOrDefault(t =>
                string.Equals(t.Attribute("id")?.Value, activeUuid, StringComparison.Ordinal) ||
                string.Equals(GetPropertyValue(t, "kdenlive:uuid"), activeUuid, StringComparison.Ordinal));
            if (match is not null) return match;
        }

        // Fallback 1: follow projectTractor -> track producer
        var projectTractor = tractors.FirstOrDefault(t => GetPropertyValue(t, "kdenlive:projectTractor") == "1");
        if (projectTractor is not null)
        {
            string? seqId = projectTractor.Elements("track").FirstOrDefault()?.Attribute("producer")?.Value;
            if (!string.IsNullOrWhiteSpace(seqId))
            {
                var match = tractors.FirstOrDefault(t => string.Equals(t.Attribute("id")?.Value, seqId, StringComparison.Ordinal));
                if (match is not null) return match;
            }
        }

        // Fallback 2: tractor with producer_type=17 or sequenceproperties
        var seqByProp = tractors.FirstOrDefault(t =>
            GetPropertyValue(t, "kdenlive:producer_type") == "17" ||
            t.Elements("property").Any(p => (p.Attribute("name")?.Value ?? "").StartsWith("kdenlive:sequenceproperties.", StringComparison.Ordinal)));
        if (seqByProp is not null) return seqByProp;

        // Fallback 3: legacy maintractor
        var legacy = tractors.FirstOrDefault(t => string.Equals(t.Attribute("id")?.Value, "maintractor", StringComparison.OrdinalIgnoreCase));
        if (legacy is not null) return legacy;

        throw new InvalidDataException("Could not identify the active timeline sequence <tractor> in the Kdenlive project.");
    }

    private static List<SequenceTrackInfo> InspectSequenceTracks(XElement root, XElement sequenceTractor)
    {
        var byId = root.Elements()
            .Where(e => !string.IsNullOrEmpty(e.Attribute("id")?.Value))
            .GroupBy(e => e.Attribute("id")!.Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var tracks = new List<SequenceTrackInfo>();
        int idx = 0;
        foreach (var trkRef in sequenceTractor.Elements("track"))
        {
            string prodId = trkRef.Attribute("producer")?.Value ?? "";
            if (!byId.TryGetValue(prodId, out var target))
                throw new InvalidDataException($"Active sequence track {idx} references missing producer '{prodId}'.");

            if (target.Name.LocalName == "producer" &&
                (GetPropertyValue(target, "kdenlive:playlistid") == "black_track" ||
                 (GetPropertyValue(target, "mlt_service") == "color" && GetPropertyValue(target, "resource") == "black")))
            {
                tracks.Add(new SequenceTrackInfo(idx++, trkRef, prodId, IsBlackTrack: true, IsAudioTrack: false, null, Array.Empty<XElement>()));
                continue;
            }

            if (target.Name.LocalName == "tractor")
            {
                bool isAudio = GetPropertyValue(target, "kdenlive:audio_track") == "1" ||
                               target.Elements("track").Any(t => string.Equals(t.Attribute("hide")?.Value, "video", StringComparison.OrdinalIgnoreCase));

                var pls = new List<XElement>();
                foreach (var sub in target.Elements("track"))
                {
                    string subId = sub.Attribute("producer")?.Value ?? "";
                    if (byId.TryGetValue(subId, out var subEl) && subEl.Name.LocalName == "playlist")
                        pls.Add(subEl);
                    else
                        throw new NotSupportedException($"Track '{prodId}' contains unsupported nested element '{subId}' ({subEl?.Name.LocalName ?? "missing"}).");
                }
                tracks.Add(new SequenceTrackInfo(idx++, trkRef, prodId, IsBlackTrack: false, IsAudioTrack: isAudio, target, pls));
                continue;
            }

            if (target.Name.LocalName == "playlist")
            {
                bool isAudio = GetPropertyValue(target, "kdenlive:audio_track") == "1" ||
                               string.Equals(trkRef.Attribute("hide")?.Value, "video", StringComparison.OrdinalIgnoreCase);
                tracks.Add(new SequenceTrackInfo(idx++, trkRef, prodId, IsBlackTrack: false, IsAudioTrack: isAudio, null, [target]));
                continue;
            }

            throw new NotSupportedException($"Sequence track {idx} references unsupported element type <{target.Name.LocalName} id=\"{prodId}\">.");
        }

        return tracks;
    }

    private static string ApplyTrim(XElement root, XElement sequenceTractor, ProjectProfile profile, TrimOp trim)
    {
        var tracks = InspectSequenceTracks(root, sequenceTractor);
        int currentDurationFrames = ComputeSequenceDurationFrames(root, sequenceTractor, profile);
        if (currentDurationFrames <= 0)
            throw new InvalidOperationException("Cannot trim an empty timeline (current duration is 0 frames).");

        int trimStartFrame = profile.SecondsToFrames(trim.StartSec);
        int trimEndFrame = profile.SecondsToFrames(trim.EndSec);
        if (trimStartFrame >= currentDurationFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(trim),
                string.Create(CultureInfo.InvariantCulture,
                    $"Trim start ({trim.StartSec:0.##}s) is at or beyond the current timeline duration ({profile.FramesToSeconds(currentDurationFrames):0.##}s)."));
        }

        // Clamp end to current timeline duration if user asks slightly past end, or ensure >= 1 frame
        if (trimEndFrame > currentDurationFrames)
            trimEndFrame = currentDurationFrames;

        int newDurationFrames = trimEndFrame - trimStartFrame;
        if (newDurationFrames <= 0)
            throw new ArgumentOutOfRangeException(nameof(trim), "Trim interval retains 0 frames at the project frame rate.");

        // Safety checks for unsupported complex structures before mutating anything
        ValidateTrimSafety(sequenceTractor, tracks, trimStartFrame);

        int clipsRetained = 0;
        int tracksTrimmed = 0;

        foreach (var track in tracks)
        {
            if (track.IsBlackTrack) continue;
            tracksTrimmed++;

            foreach (var playlist in track.Playlists)
            {
                int retained = TrimPlaylistInPlace(root, playlist, profile, trimStartFrame, trimEndFrame);
                clipsRetained += retained;
            }

            // Shift/clip any timed transitions on the track tractor (e.g. same-track mixes)
            if (track.TrackTractor is not null)
                TrimTimedTransitions(track.TrackTractor, profile, trimStartFrame, trimEndFrame);
        }

        // Shift/clip any timed transitions on the sequence tractor
        TrimTimedTransitions(sequenceTractor, profile, trimStartFrame, trimEndFrame);

        // Shift timeline guides in main_bin if present, and prune/shift stale A/V group positions if trimStart > 0
        ShiftGuidesIfPresent(root, profile, trimStartFrame, trimEndFrame);
        if (trimStartFrame > 0)
            ShiftSequenceGroupsIfPresent(sequenceTractor, trimStartFrame, trimEndFrame);

        // Update all duration/out attributes consistently across black_track, track tractors, sequence tractor, main_bin, and project tractor
        UpdateProjectDuration(root, sequenceTractor, tracks, profile, newDurationFrames);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"trimmed timeline to {profile.FramesToSeconds(trimStartFrame):0.##}s–{profile.FramesToSeconds(trimEndFrame):0.##}s ({profile.FramesToSeconds(newDurationFrames):0.##}s, {clipsRetained} clip(s) across {tracksTrimmed} track(s))");
    }

    private static void ValidateTrimSafety(XElement sequenceTractor, IReadOnlyList<SequenceTrackInfo> tracks, int trimStartFrame)
    {
        // Refuse external subtitle filter shift when trimStart > 0 (external .srt/.ass would desync)
        if (trimStartFrame > 0)
        {
            foreach (var filter in sequenceTractor.Elements("filter"))
            {
                string? svc = GetPropertyValue(filter, "mlt_service");
                if (string.Equals(svc, "avfilter.subtitles", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException(
                        "Refused trim with start > 0: active sequence has an external subtitle filter ('avfilter.subtitles') whose sidecar file cannot be safely re-timed.");
                }
            }
        }

        // Refuse locked non-empty tracks
        foreach (var track in tracks)
        {
            if (track.IsBlackTrack) continue;
            bool isLocked = (track.TrackTractor is not null && GetPropertyValue(track.TrackTractor, "kdenlive:locked_track") == "1") ||
                            track.Playlists.Any(p => GetPropertyValue(p, "kdenlive:locked_track") == "1");
            if (isLocked && track.Playlists.Any(p => p.Elements("entry").Any()))
            {
                string name = GetPropertyValue(track.TrackTractor, "kdenlive:track_name") ?? track.ProducerId;
                throw new InvalidOperationException($"Refused trim: track '{name}' is locked (kdenlive:locked_track=1). Unlock the track before trimming.");
            }

            if (trimStartFrame > 0 && track.TrackTractor is not null)
            {
                CheckNoKeyframedTimelineElements(track.TrackTractor, $"track '{track.ProducerId}'");
            }
        }

        if (trimStartFrame > 0)
            CheckNoKeyframedTimelineElements(sequenceTractor, "active sequence");
    }

    private static void CheckNoKeyframedTimelineElements(XElement container, string scopeName)
    {
        foreach (var child in container.Elements().Where(e => e.Name.LocalName is "transition" or "filter"))
        {
            if (GetPropertyValue(child, "internal_added") is not null) continue;
            foreach (var prop in child.Elements("property"))
            {
                string val = prop.Value;
                // Animated MLT keyframe strings look like "00:00:01.000=0.5;00:00:03.000=1.0" or "0=0 0 1920 1080 1;120=..."
                if (val.Contains('=') && val.Contains(';'))
                {
                    string svc = GetPropertyValue(child, "mlt_service") ?? child.Attribute("id")?.Value ?? child.Name.LocalName;
                    throw new NotSupportedException(
                        $"Refused trim with start > 0: {scopeName} contains keyframed {child.Name.LocalName} '{svc}' (property '{prop.Attribute("name")?.Value}') whose timeline keyframes cannot be safely re-timed.");
                }
            }
        }
    }

    private static int TrimPlaylistInPlace(
        XElement root,
        XElement playlist,
        ProjectProfile profile,
        int trimStartFrame,
        int trimEndFrame)
    {
        var segments = ParsePlaylistSegments(root, playlist, profile);
        var preservedNonTimelineChildren = playlist.Elements()
            .Where(e => e.Name.LocalName is not ("entry" or "blank"))
            .ToList();

        var newItems = new List<XElement>();
        int pendingBlankFrames = 0;
        int retainedEntries = 0;

        foreach (var seg in segments)
        {
            int segStart = seg.StartFrame;
            int segEnd = seg.StartFrame + seg.DurationFrames;
            int ovStart = Math.Max(segStart, trimStartFrame);
            int ovEnd = Math.Min(segEnd, trimEndFrame);
            if (ovEnd <= ovStart) continue;

            int ovLen = ovEnd - ovStart;
            if (seg.IsBlank)
            {
                pendingBlankFrames += ovLen;
            }
            else if (seg.EntryElement is not null)
            {
                if (pendingBlankFrames > 0)
                {
                    newItems.Add(new XElement("blank", new XAttribute("length", profile.FormatFrameDuration(pendingBlankFrames))));
                    pendingBlankFrames = 0;
                }

                int deltaStart = ovStart - segStart;
                int newIn = seg.EntryInFrame + deltaStart;
                int newOut = newIn + ovLen - 1;

                var clonedEntry = new XElement(seg.EntryElement);
                clonedEntry.SetAttributeValue("in", profile.FormatFramePosition(newIn));
                clonedEntry.SetAttributeValue("out", profile.FormatFramePosition(newOut));

                // Clamp explicit entry-level filter in/out bounds to the new clipped source range
                foreach (var filter in clonedEntry.Elements("filter").ToList())
                {
                    var fInAttr = filter.Attribute("in");
                    var fOutAttr = filter.Attribute("out");
                    if (fInAttr is not null || fOutAttr is not null)
                    {
                        int fIn = fInAttr is not null ? profile.ParseTimeToFrames(fInAttr.Value) : seg.EntryInFrame;
                        int fOut = fOutAttr is not null ? profile.ParseTimeToFrames(fOutAttr.Value) : seg.EntryOutFrame;
                        int clampedIn = Math.Max(fIn, newIn);
                        int clampedOut = Math.Min(fOut, newOut);
                        if (clampedOut < clampedIn)
                        {
                            filter.Remove();
                        }
                        else
                        {
                            if (fInAttr is not null) filter.SetAttributeValue("in", profile.FormatFramePosition(clampedIn));
                            if (fOutAttr is not null) filter.SetAttributeValue("out", profile.FormatFramePosition(clampedOut));
                        }
                    }
                }

                newItems.Add(clonedEntry);
                retainedEntries++;
            }
        }

        // Trailing blanks after the last clip on a track are unnecessary in Kdenlive playlists
        playlist.RemoveNodes();
        foreach (var prop in preservedNonTimelineChildren) playlist.Add(prop);
        foreach (var item in newItems) playlist.Add(item);

        return retainedEntries;
    }

    private static void TrimTimedTransitions(XElement tractor, ProjectProfile profile, int trimStartFrame, int trimEndFrame)
    {
        int trimOutInclusive = trimEndFrame - 1;
        foreach (var tr in tractor.Elements("transition").ToList())
        {
            if (GetPropertyValue(tr, "always_active") == "1") continue;
            var inAttr = tr.Attribute("in");
            var outAttr = tr.Attribute("out");
            if (inAttr is null && outAttr is null) continue;

            int tIn = inAttr is not null ? profile.ParseTimeToFrames(inAttr.Value) : 0;
            int tOut = outAttr is not null ? profile.ParseTimeToFrames(outAttr.Value) : trimOutInclusive;

            int ovStart = Math.Max(tIn, trimStartFrame);
            int ovEndInclusive = Math.Min(tOut, trimOutInclusive);
            if (ovEndInclusive < ovStart)
            {
                tr.Remove();
                continue;
            }

            tr.SetAttributeValue("in", profile.FormatFramePosition(ovStart - trimStartFrame));
            tr.SetAttributeValue("out", profile.FormatFramePosition(ovEndInclusive - trimStartFrame));
        }
    }

    private static void ShiftGuidesIfPresent(XElement root, ProjectProfile profile, int trimStartFrame, int trimEndFrame)
    {
        var mainBin = FindMainBin(root);
        var guidesProp = mainBin?.Elements("property")
            .FirstOrDefault(p => p.Attribute("name")?.Value == "kdenlive:docproperties.guides");
        if (guidesProp is null || string.IsNullOrWhiteSpace(guidesProp.Value)) return;

        try
        {
            using var jdoc = JsonDocument.Parse(guidesProp.Value);
            if (jdoc.RootElement.ValueKind != JsonValueKind.Array) return;

            var kept = new List<Dictionary<string, object?>>();
            foreach (var g in jdoc.RootElement.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("pos", out var posEl) || !posEl.TryGetInt32(out int pos))
                    continue;
                if (pos < trimStartFrame || pos >= trimEndFrame) continue;

                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in g.EnumerateObject())
                {
                    dict[prop.Name] = prop.Name == "pos"
                        ? pos - trimStartFrame
                        : JsonSerializer.Deserialize<object>(prop.Value.GetRawText());
                }
                kept.Add(dict);
            }
            guidesProp.Value = JsonSerializer.Serialize(kept);
        }
        catch
        {
            // Leave non-JSON guide format untouched
        }
    }

    private static void ShiftSequenceGroupsIfPresent(XElement sequenceTractor, int trimStartFrame, int trimEndFrame)
    {
        var groupsProp = sequenceTractor.Elements("property")
            .FirstOrDefault(p => p.Attribute("name")?.Value == "kdenlive:sequenceproperties.groups");
        if (groupsProp is null || string.IsNullOrWhiteSpace(groupsProp.Value)) return;

        try
        {
            using var jdoc = JsonDocument.Parse(groupsProp.Value);
            if (jdoc.RootElement.ValueKind != JsonValueKind.Array) return;

            var updated = new List<object>();
            foreach (var grp in jdoc.RootElement.EnumerateArray())
            {
                if (grp.ValueKind != JsonValueKind.Object || !grp.TryGetProperty("children", out var chEl) || chEl.ValueKind != JsonValueKind.Array)
                    continue;

                var keptChildren = new List<Dictionary<string, object?>>();
                foreach (var child in chEl.EnumerateArray())
                {
                    if (child.ValueKind != JsonValueKind.Object || !child.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.String)
                        continue;

                    string data = dataEl.GetString() ?? "";
                    int colon = data.IndexOf(':');
                    if (colon <= 0 || !int.TryParse(data[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int framePos))
                        continue;

                    if (framePos < trimStartFrame || framePos >= trimEndFrame) continue;
                    string shiftedData = string.Create(CultureInfo.InvariantCulture, $"{data[..colon]}:{framePos - trimStartFrame}");

                    var childDict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var p in child.EnumerateObject())
                    {
                        childDict[p.Name] = p.Name == "data"
                            ? shiftedData
                            : JsonSerializer.Deserialize<object>(p.Value.GetRawText());
                    }
                    keptChildren.Add(childDict);
                }

                if (keptChildren.Count >= 2)
                {
                    var grpDict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var p in grp.EnumerateObject())
                    {
                        grpDict[p.Name] = p.Name == "children"
                            ? keptChildren
                            : JsonSerializer.Deserialize<object>(p.Value.GetRawText());
                    }
                    updated.Add(grpDict);
                }
            }
            groupsProp.Value = JsonSerializer.Serialize(updated);
        }
        catch
        {
            // Leave non-JSON group format untouched
        }
    }

    private static string ApplyTitleOrCard(
        XElement root,
        XElement sequenceTractor,
        ProjectProfile profile,
        string text,
        double startSec,
        double endSec,
        RgbaColor textColor,
        RgbaColor? background,
        string? fontFamily,
        int? fontSizePx,
        bool isCard)
    {
        int startFrame = profile.SecondsToFrames(startSec);
        int endFrame = profile.SecondsToFrames(endSec);
        int durationFrames = endFrame - startFrame;
        if (durationFrames <= 0)
            throw new ArgumentOutOfRangeException(nameof(endSec), $"{(isCard ? "Card" : "Title")} duration is 0 frames at the project frame rate.");

        int outFrameInclusive = durationFrames - 1;
        string prodId = AllocateUniqueId(root, isCard ? "producer_card_" : "producer_title_");
        int kdenliveId = AllocateNextKdenliveId(root);
        string controlUuid = $"{{{Guid.NewGuid()}}}";
        string font = string.IsNullOrWhiteSpace(fontFamily) ? DefaultFontFamily : fontFamily.Trim();

        string titleXml = BuildKdenliveTitleXml(
            text: text,
            width: profile.Width,
            height: profile.Height,
            durationFrames: durationFrames,
            textColor: textColor,
            background: background,
            fontFamily: font,
            fontSizeOverridePx: fontSizePx,
            isCard: isCard);

        string clipName = BuildClipName(text, isCard);

        var producer = new XElement("producer",
            new XAttribute("id", prodId),
            new XAttribute("in", profile.FormatFramePosition(0)),
            new XAttribute("out", profile.FormatFramePosition(outFrameInclusive)),
            new XElement("property", new XAttribute("name", "length"), durationFrames.ToString(CultureInfo.InvariantCulture)),
            new XElement("property", new XAttribute("name", "eof"), "pause"),
            new XElement("property", new XAttribute("name", "resource")),
            new XElement("property", new XAttribute("name", "progressive"), "1"),
            new XElement("property", new XAttribute("name", "aspect_ratio"), "1"),
            new XElement("property", new XAttribute("name", "seekable"), "1"),
            new XElement("property", new XAttribute("name", "mlt_service"), "kdenlivetitle"),
            new XElement("property", new XAttribute("name", "kdenlive:duration"), durationFrames.ToString(CultureInfo.InvariantCulture)),
            new XElement("property", new XAttribute("name", "kdenlive:clipname"), clipName),
            new XElement("property", new XAttribute("name", "kdenlive:clip_type"), "2"),
            new XElement("property", new XAttribute("name", "kdenlive:id"), kdenliveId.ToString(CultureInfo.InvariantCulture)),
            new XElement("property", new XAttribute("name", "kdenlive:folderid"), "-1"),
            new XElement("property", new XAttribute("name", "kdenlive:control_uuid"), controlUuid),
            new XElement("property", new XAttribute("name", "xmldata"), titleXml));

        // Insert producer BEFORE first playlist/tractor (MLT requires definitions before references)
        var firstTimelineContainer = root.Elements().FirstOrDefault(e => e.Name.LocalName is "playlist" or "tractor");
        if (firstTimelineContainer is not null) firstTimelineContainer.AddBeforeSelf(producer);
        else root.Add(producer);

        // Register in main_bin if present
        var mainBin = FindMainBin(root);
        if (mainBin is not null)
        {
            var binEntry = new XElement("entry",
                new XAttribute("in", profile.FormatFramePosition(0)),
                new XAttribute("out", profile.FormatFramePosition(outFrameInclusive)),
                new XAttribute("producer", prodId));

            // Insert before sequence entry if present, otherwise append
            string? seqId = sequenceTractor.Attribute("id")?.Value;
            var seqBinEntry = mainBin.Elements("entry").FirstOrDefault(e => e.Attribute("producer")?.Value == seqId);
            if (seqBinEntry is not null) seqBinEntry.AddBeforeSelf(binEntry);
            else mainBin.Add(binEntry);
        }

        // Place clip on a suitable top overlay video track (reuse if clean & non-overlapping, else create a new overlay track)
        var tracks = InspectSequenceTracks(root, sequenceTractor);
        SequenceTrackInfo? targetTrack = FindReusableOverlayVideoTrack(root, tracks, profile, startFrame, endFrame);
        if (targetTrack is null)
        {
            targetTrack = CreateOverlayVideoTrack(root, sequenceTractor, tracks, profile);
            tracks = InspectSequenceTracks(root, sequenceTractor);
        }

        EnsureVideoTrackComposited(sequenceTractor, tracks, profile);

        XElement targetPlaylist = targetTrack.Playlists[0];
        InsertEntryIntoPlaylist(root, targetPlaylist, profile, prodId, kdenliveId, startFrame, durationFrames);

        int existingDuration = ComputeSequenceDurationFrames(root, sequenceTractor, profile);
        int newDuration = Math.Max(existingDuration, endFrame);
        UpdateProjectDuration(root, sequenceTractor, tracks, profile, newDuration);

        return isCard
            ? string.Create(CultureInfo.InvariantCulture,
                $"added card \"{text}\" ({profile.FramesToSeconds(startFrame):0.##}s–{profile.FramesToSeconds(endFrame):0.##}s, {textColor.ToHex()} on {background!.ToHex()})")
            : string.Create(CultureInfo.InvariantCulture,
                $"added title \"{text}\" ({profile.FramesToSeconds(startFrame):0.##}s–{profile.FramesToSeconds(endFrame):0.##}s, {textColor.ToHex()})");
    }

    private static SequenceTrackInfo? FindReusableOverlayVideoTrack(
        XElement root,
        IReadOnlyList<SequenceTrackInfo> tracks,
        ProjectProfile profile,
        int startFrame,
        int endFrame)
    {
        // Only consider the topmost video track so overlay graphics ALWAYS appear above underlying video!
        var topVideo = tracks.LastOrDefault(t => !t.IsBlackTrack && !t.IsAudioTrack);
        if (topVideo is null || topVideo.Playlists.Count == 0) return null;

        // Do not place titles/cards onto a track that carries visual filters (e.g. background blur) or is locked
        if (topVideo.TrackTractor is not null)
        {
            if (GetPropertyValue(topVideo.TrackTractor, "kdenlive:locked_track") == "1") return null;
            if (topVideo.TrackTractor.Elements("filter").Any(f => GetPropertyValue(f, "internal_added") is null))
                return null;
        }

        // Only reuse if this track is already an overlay/title track (either empty or containing only kdenlivetitle clips)
        var playlist = topVideo.Playlists[0];
        var segments = ParsePlaylistSegments(root, playlist, profile);
        bool hasNonTitleClips = false;
        foreach (var seg in segments)
        {
            if (seg.IsBlank || seg.EntryElement is null) continue;
            string? prodId = seg.EntryElement.Attribute("producer")?.Value;
            var prod = root.Elements().FirstOrDefault(e => e.Attribute("id")?.Value == prodId);
            if (!string.Equals(GetPropertyValue(prod, "mlt_service"), "kdenlivetitle", StringComparison.OrdinalIgnoreCase))
            {
                hasNonTitleClips = true;
                break;
            }
            // Check overlap
            int segEnd = seg.StartFrame + seg.DurationFrames;
            if (seg.StartFrame < endFrame && segEnd > startFrame)
                return null;
        }

        if (hasNonTitleClips) return null;
        return topVideo;
    }

    private static SequenceTrackInfo CreateOverlayVideoTrack(
        XElement root,
        XElement sequenceTractor,
        IReadOnlyList<SequenceTrackInfo> existingTracks,
        ProjectProfile profile)
    {
        int existingVideoCount = existingTracks.Count(t => !t.IsBlackTrack && !t.IsAudioTrack);
        string plAId = AllocateUniqueId(root, "playlist_overlay_a_");
        string plBId = AllocateUniqueId(root, "playlist_overlay_b_");
        string tractorId = AllocateUniqueId(root, "tractor_overlay_");
        string trackName = $"V{existingVideoCount + 1}";

        var plA = new XElement("playlist", new XAttribute("id", plAId));
        var plB = new XElement("playlist", new XAttribute("id", plBId));
        string currentOut = sequenceTractor.Attribute("out")?.Value ?? profile.FormatFramePosition(0);

        var trackTractor = new XElement("tractor",
            new XAttribute("id", tractorId),
            new XAttribute("in", profile.FormatFramePosition(0)),
            new XAttribute("out", currentOut),
            new XElement("property", new XAttribute("name", "kdenlive:trackheight"), "67"),
            new XElement("property", new XAttribute("name", "kdenlive:timeline_active"), "1"),
            new XElement("property", new XAttribute("name", "kdenlive:track_name"), trackName),
            new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", plAId)),
            new XElement("track", new XAttribute("hide", "audio"), new XAttribute("producer", plBId)));

        // Insert definitions immediately before the sequence tractor
        sequenceTractor.AddBeforeSelf(plA);
        sequenceTractor.AddBeforeSelf(plB);
        sequenceTractor.AddBeforeSelf(trackTractor);

        // Append <track> after the last <track> inside sequenceTractor (before transitions/filters)
        var newTrackRef = new XElement("track", new XAttribute("producer", tractorId));
        var lastTrack = sequenceTractor.Elements("track").LastOrDefault();
        if (lastTrack is not null) lastTrack.AddAfterSelf(newTrackRef);
        else sequenceTractor.Add(newTrackRef);

        // Update tracksCount property if present
        var tracksCountProp = sequenceTractor.Elements("property")
            .FirstOrDefault(p => p.Attribute("name")?.Value == "kdenlive:sequenceproperties.tracksCount");
        if (tracksCountProp is not null)
        {
            int nonBlackCount = existingTracks.Count(t => !t.IsBlackTrack) + 1;
            tracksCountProp.Value = nonBlackCount.ToString(CultureInfo.InvariantCulture);
        }

        return new SequenceTrackInfo(existingTracks.Count, newTrackRef, tractorId, IsBlackTrack: false, IsAudioTrack: false, trackTractor, [plA, plB]);
    }

    private static void EnsureVideoTrackComposited(
        XElement sequenceTractor,
        IReadOnlyList<SequenceTrackInfo> tracks,
        ProjectProfile profile)
    {
        var existingBTracks = new HashSet<int>();
        foreach (var tr in sequenceTractor.Elements("transition"))
        {
            if (int.TryParse(GetPropertyValue(tr, "b_track"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int b))
                existingBTracks.Add(b);
        }

        var root = sequenceTractor.Parent!;
        foreach (var track in tracks)
        {
            if (track.IsBlackTrack || track.IsAudioTrack) continue;
            if (existingBTracks.Contains(track.TrackIndex)) continue;

            string trId = AllocateUniqueId(root, "transition_qtblend_");
            var qtblend = new XElement("transition",
                new XAttribute("id", trId),
                new XElement("property", new XAttribute("name", "a_track"), "0"),
                new XElement("property", new XAttribute("name", "b_track"), track.TrackIndex.ToString(CultureInfo.InvariantCulture)),
                new XElement("property", new XAttribute("name", "compositing"), "0"),
                new XElement("property", new XAttribute("name", "distort"), "0"),
                new XElement("property", new XAttribute("name", "rotate_center"), "1"),
                new XElement("property", new XAttribute("name", "mlt_service"), "qtblend"),
                new XElement("property", new XAttribute("name", "kdenlive_id"), "qtblend"),
                new XElement("property", new XAttribute("name", "internal_added"), "237"),
                new XElement("property", new XAttribute("name", "always_active"), "1"));

            sequenceTractor.Add(qtblend);
            existingBTracks.Add(track.TrackIndex);
        }
    }

    private static void InsertEntryIntoPlaylist(
        XElement root,
        XElement playlist,
        ProjectProfile profile,
        string producerId,
        int kdenliveId,
        int startFrame,
        int durationFrames)
    {
        var segments = ParsePlaylistSegments(root, playlist, profile);
        var preservedNonTimelineChildren = playlist.Elements()
            .Where(e => e.Name.LocalName is not ("entry" or "blank"))
            .ToList();

        int endFrame = startFrame + durationFrames;
        var entries = segments
            .Where(s => !s.IsBlank && s.EntryElement is not null)
            .Select(s => (Start: s.StartFrame, Duration: s.DurationFrames, Element: new XElement(s.EntryElement!)))
            .ToList();

        // Double-check no overlap
        foreach (var ex in entries)
        {
            if (ex.Start < endFrame && ex.Start + ex.Duration > startFrame)
                throw new InvalidOperationException($"Internal overlap detected while placing clip at frames {startFrame}..{endFrame}.");
        }

        var newEntry = new XElement("entry",
            new XAttribute("in", profile.FormatFramePosition(0)),
            new XAttribute("out", profile.FormatFramePosition(durationFrames - 1)),
            new XAttribute("producer", producerId),
            new XElement("property", new XAttribute("name", "kdenlive:id"), kdenliveId.ToString(CultureInfo.InvariantCulture)));

        entries.Add((startFrame, durationFrames, newEntry));
        entries.Sort((a, b) => a.Start.CompareTo(b.Start));

        playlist.RemoveNodes();
        foreach (var prop in preservedNonTimelineChildren) playlist.Add(prop);

        int cursor = 0;
        foreach (var item in entries)
        {
            int gap = item.Start - cursor;
            if (gap > 0)
            {
                playlist.Add(new XElement("blank", new XAttribute("length", profile.FormatFrameDuration(gap))));
                cursor += gap;
            }
            playlist.Add(item.Element);
            cursor += item.Duration;
        }
    }

    private static string ApplyRecolor(XElement root, RecolorOp recolor)
    {
        var titleProducers = root.Elements("producer")
            .Where(p => string.Equals(GetPropertyValue(p, "mlt_service"), "kdenlivetitle", StringComparison.OrdinalIgnoreCase))
            .ToList();

        int matchedProducers = 0;
        int matchedTextItems = 0;
        string targetText = recolor.Text.Trim();

        foreach (var prod in titleProducers)
        {
            var xmlProp = prod.Elements("property").FirstOrDefault(p => p.Attribute("name")?.Value == "xmldata");
            if (xmlProp is null || string.IsNullOrWhiteSpace(xmlProp.Value)) continue;

            var titleDoc = ParseSafeInnerXml(xmlProp.Value, $"producer '{prod.Attribute("id")?.Value}' xmldata");
            var titleRoot = titleDoc.Root;
            if (titleRoot is null || !string.Equals(titleRoot.Name.LocalName, "kdenlivetitle", StringComparison.Ordinal))
                continue;

            string clipName = (GetPropertyValue(prod, "kdenlive:clipname") ?? "").Trim();
            var textItems = titleRoot.Elements("item")
                .Where(i => string.Equals(i.Attribute("type")?.Value, "QGraphicsTextItem", StringComparison.Ordinal))
                .ToList();

            var matchingItems = textItems
                .Where(i =>
                {
                    var content = i.Element("content");
                    return content is not null &&
                           string.Equals(content.Value.Trim(), targetText, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            bool matchedByClipName = matchingItems.Count == 0 &&
                                     !string.IsNullOrEmpty(clipName) &&
                                     string.Equals(clipName, targetText, StringComparison.OrdinalIgnoreCase);

            if (matchingItems.Count == 0 && !matchedByClipName) continue;

            var itemsToUpdate = matchingItems.Count > 0 ? matchingItems : textItems;
            if (recolor.Color is not null)
            {
                foreach (var item in itemsToUpdate)
                {
                    var content = item.Element("content");
                    if (content is not null)
                    {
                        content.SetAttributeValue("font-color", recolor.Color.ToMltCsv());
                        matchedTextItems++;
                    }
                }
            }

            if (recolor.Background is not null)
            {
                var bgEl = titleRoot.Element("background");
                if (bgEl is not null) bgEl.SetAttributeValue("color", recolor.Background.ToMltCsv());
                else titleRoot.Add(new XElement("background", new XAttribute("color", recolor.Background.ToMltCsv())));

                foreach (var rectItem in titleRoot.Elements("item")
                    .Where(i => string.Equals(i.Attribute("type")?.Value, "QGraphicsRectItem", StringComparison.Ordinal)))
                {
                    var content = rectItem.Element("content");
                    if (content is not null && content.Attribute("brushcolor") is not null)
                        content.SetAttributeValue("brushcolor", recolor.Background.ToMltCsv());
                }
            }

            xmlProp.Value = titleRoot.ToString(SaveOptions.DisableFormatting);
            matchedProducers++;
        }

        if (matchedProducers == 0)
        {
            throw new InvalidOperationException(
                $"Recolor failed: no editable Kdenlive title clip matching text \"{recolor.Text}\" was found in the project.");
        }

        var parts = new List<string>();
        if (recolor.Color is not null) parts.Add($"text to {recolor.Color.ToHex()}");
        if (recolor.Background is not null) parts.Add($"background to {recolor.Background.ToHex()}");
        return $"recolored \"{recolor.Text}\" ({string.Join(", ", parts)}; {matchedProducers} clip(s), {matchedTextItems} text item(s))";
    }

    private static string BuildKdenliveTitleXml(
        string text,
        int width,
        int height,
        int durationFrames,
        RgbaColor textColor,
        RgbaColor? background,
        string fontFamily,
        int? fontSizeOverridePx,
        bool isCard)
    {
        int outFrame = Math.Max(0, durationFrames - 1);
        int marginX = Math.Max(48, (int)Math.Round(width * 0.08));
        int boxWidth = Math.Max(120, width - marginX * 2);
        int lines = Math.Max(1, text.Replace("\r\n", "\n").Split('\n').Length);
        int defaultFontPx = isCard
            ? Math.Clamp((int)Math.Round(Math.Min(width, height) * 0.075), 36, 128)
            : Math.Clamp((int)Math.Round(Math.Min(width, height) * 0.06), 30, 104);
        int fontPx = fontSizeOverridePx ?? defaultFontPx;
        int boxHeight = Math.Max(fontPx + 24, (int)Math.Round(lines * fontPx * 1.35) + 16);

        // Card centers text vertically; transparent title sits cleanly in the lower-third safe zone
        int posY = isCard
            ? Math.Max(24, (height - boxHeight) / 2)
            : Math.Max(24, height - boxHeight - Math.Max(64, (int)Math.Round(height * 0.10)));

        var titleRoot = new XElement("kdenlivetitle",
            new XAttribute("duration", durationFrames.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("LC_NUMERIC", "C"),
            new XAttribute("width", width.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("height", height.ToString(CultureInfo.InvariantCulture)),
            new XAttribute("out", outFrame.ToString(CultureInfo.InvariantCulture)));

        if (isCard && background is not null)
        {
            // Full-frame solid rectangle ensures opaque card background across all MLT/Kdenlive builds
            titleRoot.Add(
                new XElement("item",
                    new XAttribute("type", "QGraphicsRectItem"),
                    new XAttribute("z-index", "0"),
                    new XElement("position",
                        new XAttribute("x", "0"),
                        new XAttribute("y", "0"),
                        new XElement("transform", "1,0,0,0,1,0,0,0,1")),
                    new XElement("content",
                        new XAttribute("brushcolor", background.ToMltCsv()),
                        new XAttribute("pencolor", "0,0,0,0"),
                        new XAttribute("penwidth", "0"),
                        new XAttribute("rect", $"0,0,{width},{height}"))));
        }

        string normalizedText = text.Replace("\r\n", "\n");
        titleRoot.Add(
            new XElement("item",
                new XAttribute("type", "QGraphicsTextItem"),
                new XAttribute("z-index", "1"),
                new XElement("position",
                    new XAttribute("x", marginX.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("y", posY.ToString(CultureInfo.InvariantCulture)),
                    new XElement("transform", "1,0,0,0,1,0,0,0,1")),
                new XElement("content",
                    new XAttribute("line-spacing", "0"),
                    new XAttribute("shadow", isCard ? "0;#64000000;3;3;3" : "1;#80000000;3;3;3"),
                    new XAttribute("font-underline", "0"),
                    new XAttribute("box-height", boxHeight.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("font", fontFamily),
                    new XAttribute("letter-spacing", "0"),
                    new XAttribute("font-pixel-size", fontPx.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("font-italic", "0"),
                    new XAttribute("typewriter", "0;2;1;0;0"),
                    new XAttribute("alignment", "4"),
                    new XAttribute("font-weight", "700"),
                    new XAttribute("box-width", boxWidth.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("font-color", textColor.ToMltCsv()),
                    normalizedText)));

        titleRoot.Add(new XElement("startviewport", new XAttribute("rect", $"0,0,{width},{height}")));
        titleRoot.Add(new XElement("endviewport", new XAttribute("rect", $"0,0,{width},{height}")));
        titleRoot.Add(new XElement("background", new XAttribute("color", isCard && background is not null ? background.ToMltCsv() : "0,0,0,0")));

        return titleRoot.ToString(SaveOptions.DisableFormatting);
    }

    private static List<PlaylistSegment> ParsePlaylistSegments(XElement root, XElement playlist, ProjectProfile profile)
    {
        var list = new List<PlaylistSegment>();
        int cursor = 0;

        foreach (var node in playlist.Elements())
        {
            if (node.Name.LocalName == "blank")
            {
                string? lenRaw = node.Attribute("length")?.Value;
                int len = profile.ParseTimeToFrames(lenRaw);
                if (len < 0)
                    throw new InvalidDataException($"Playlist '{playlist.Attribute("id")?.Value}' contains negative blank length '{lenRaw}'.");
                if (len > 0)
                {
                    list.Add(new PlaylistSegment(IsBlank: true, cursor, len, null, 0, 0));
                    cursor += len;
                }
            }
            else if (node.Name.LocalName == "entry")
            {
                string? inRaw = node.Attribute("in")?.Value;
                string? outRaw = node.Attribute("out")?.Value;
                int inFrame = inRaw is not null ? profile.ParseTimeToFrames(inRaw) : 0;
                int outFrame;
                if (outRaw is not null)
                {
                    outFrame = profile.ParseTimeToFrames(outRaw);
                }
                else
                {
                    outFrame = ResolveProducerOutFrame(root, node.Attribute("producer")?.Value, profile);
                }

                if (outFrame < inFrame)
                    throw new InvalidDataException($"Playlist '{playlist.Attribute("id")?.Value}' has invalid entry bounds in='{inRaw}' out='{outRaw}'.");

                int dur = outFrame - inFrame + 1;
                list.Add(new PlaylistSegment(IsBlank: false, cursor, dur, node, inFrame, outFrame));
                cursor += dur;
            }
        }

        return list;
    }

    private static int ResolveProducerOutFrame(XElement root, string? producerId, ProjectProfile profile)
    {
        if (string.IsNullOrWhiteSpace(producerId))
            throw new InvalidDataException("Timeline <entry> is missing a producer attribute.");

        var prod = root.Elements().FirstOrDefault(e => string.Equals(e.Attribute("id")?.Value, producerId, StringComparison.Ordinal));
        if (prod is null)
            throw new InvalidDataException($"Timeline <entry> references missing producer '{producerId}'.");

        if (prod.Attribute("out")?.Value is { Length: > 0 } outVal)
            return profile.ParseTimeToFrames(outVal);

        if (GetPropertyValue(prod, "length") is { Length: > 0 } lenVal)
            return Math.Max(0, profile.ParseTimeToFrames(lenVal) - 1);

        throw new InvalidDataException($"Could not determine duration for producer '{producerId}'.");
    }

    private static int ComputeSequenceDurationFrames(XElement root, XElement sequenceTractor, ProjectProfile profile)
    {
        var tracks = InspectSequenceTracks(root, sequenceTractor);
        int maxFrames = 0;

        foreach (var track in tracks)
        {
            if (track.IsBlackTrack) continue;
            foreach (var pl in track.Playlists)
            {
                var segs = ParsePlaylistSegments(root, pl, profile);
                if (segs.Count > 0)
                {
                    var last = segs[^1];
                    int end = last.StartFrame + last.DurationFrames;
                    if (end > maxFrames) maxFrames = end;
                }
            }
        }

        if (maxFrames == 0 && sequenceTractor.Attribute("out")?.Value is { Length: > 0 } seqOut)
        {
            int parsed = profile.ParseTimeToFrames(seqOut);
            if (parsed > 0) maxFrames = parsed + 1;
        }

        return maxFrames;
    }

    private static void UpdateProjectDuration(
        XElement root,
        XElement sequenceTractor,
        IReadOnlyList<SequenceTrackInfo> tracks,
        ProjectProfile profile,
        int newDurationFrames)
    {
        int outInclusive = Math.Max(0, newDurationFrames - 1);
        string outFormatted = profile.FormatFramePosition(outInclusive);
        string zeroFormatted = profile.FormatFramePosition(0);
        string seqId = sequenceTractor.Attribute("id")?.Value ?? "";

        // 1. Update black_track producer out
        foreach (var track in tracks.Where(t => t.IsBlackTrack))
        {
            var blackProd = root.Elements("producer").FirstOrDefault(p => p.Attribute("id")?.Value == track.ProducerId);
            if (blackProd is not null)
            {
                blackProd.SetAttributeValue("in", zeroFormatted);
                blackProd.SetAttributeValue("out", outFormatted);
            }
        }

        // 2. Update each track tractor out
        foreach (var track in tracks.Where(t => t.TrackTractor is not null))
        {
            track.TrackTractor!.SetAttributeValue("in", zeroFormatted);
            track.TrackTractor!.SetAttributeValue("out", outFormatted);
        }

        // 3. Update active sequence tractor out & optional kdenlive:duration property
        sequenceTractor.SetAttributeValue("in", zeroFormatted);
        sequenceTractor.SetAttributeValue("out", outFormatted);
        var seqDurProp = sequenceTractor.Elements("property").FirstOrDefault(p => p.Attribute("name")?.Value == "kdenlive:duration");
        if (seqDurProp is not null)
            seqDurProp.Value = profile.FormatFrameDuration(newDurationFrames);

        // 4. Update sequence entry inside main_bin
        var mainBin = FindMainBin(root);
        if (mainBin is not null && !string.IsNullOrEmpty(seqId))
        {
            foreach (var entry in mainBin.Elements("entry").Where(e => e.Attribute("producer")?.Value == seqId))
            {
                entry.SetAttributeValue("in", zeroFormatted);
                entry.SetAttributeValue("out", outFormatted);
            }
        }

        // 5. Update projectTractor and its sequence track reference if present
        foreach (var projTractor in root.Elements("tractor").Where(t => GetPropertyValue(t, "kdenlive:projectTractor") == "1"))
        {
            projTractor.SetAttributeValue("in", zeroFormatted);
            projTractor.SetAttributeValue("out", outFormatted);
            foreach (var trk in projTractor.Elements("track").Where(t => t.Attribute("producer")?.Value == seqId))
            {
                trk.SetAttributeValue("in", zeroFormatted);
                trk.SetAttributeValue("out", outFormatted);
            }
        }
    }

    private static void WriteDraftAtomically(XDocument doc, string fullOutput, CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(fullOutput)!;
        string stagedPath = Path.Combine(dir, $".kitecue-draft-{Guid.NewGuid():N}.tmp");
        try
        {
            ct.ThrowIfCancellationRequested();
            var writerSettings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                Indent = true,
                IndentChars = "  ",
                NewLineChars = "\n"
            };
            using (var fs = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var xw = XmlWriter.Create(fs, writerSettings))
            {
                doc.Save(xw);
            }

            ct.ThrowIfCancellationRequested();
            // Validate staged output with strict XML reader + existing KdenliveProjectParser before committing
            _ = LoadSafeXmlDocument(stagedPath);
            _ = KdenliveProjectParser.ParseFile(stagedPath);

            ct.ThrowIfCancellationRequested();
            File.Move(stagedPath, fullOutput, overwrite: false);
        }
        catch
        {
            try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
            throw;
        }
    }

    private static XElement? FindMainBin(XElement root)
        => root.Elements("playlist").FirstOrDefault(p => p.Attribute("id")?.Value == "main_bin");

    private static string? GetPropertyValue(XElement? element, string propertyName)
        => element?.Elements("property")
            .FirstOrDefault(p => string.Equals(p.Attribute("name")?.Value, propertyName, StringComparison.Ordinal))
            ?.Value;

    private static string AllocateUniqueId(XElement root, string prefix)
    {
        var existing = new HashSet<string>(
            root.DescendantsAndSelf()
                .Select(e => e.Attribute("id")?.Value)
                .Where(s => !string.IsNullOrEmpty(s))!,
            StringComparer.Ordinal);

        int n = 1;
        while (existing.Contains($"{prefix}{n}")) n++;
        return $"{prefix}{n}";
    }

    private static int AllocateNextKdenliveId(XElement root)
    {
        int maxId = 3;
        foreach (var prop in root.Descendants("property").Where(p => p.Attribute("name")?.Value == "kdenlive:id"))
        {
            if (int.TryParse(prop.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) && id > maxId)
                maxId = id;
        }
        return maxId + 1;
    }

    private static string BuildClipName(string text, bool isCard)
    {
        string singleLine = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        if (singleLine.Length > 48) singleLine = singleLine[..48] + "...";
        return isCard ? $"Card: {singleLine}" : singleLine;
    }
}
