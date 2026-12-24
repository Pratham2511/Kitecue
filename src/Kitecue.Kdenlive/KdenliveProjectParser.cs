using System.Xml;
using System.Xml.Linq;

namespace Kitecue.Kdenlive;

public sealed record ParsedClipEntry(
    string ProducerId,
    string Resource,
    string InRaw,
    string OutRaw,
    double InSeconds,
    double OutSeconds);

public sealed record ParsedKdenliveProject(
    string FilePath,
    int Width,
    int Height,
    int FpsNum,
    int FpsDen,
    string? KdenliveVersion,
    IReadOnlyList<string> TrackIds,
    IReadOnlyList<ParsedClipEntry> Clips,
    bool HasMainBin,
    bool HasDocProperties);

/// <summary>
/// Safe XML parser for Kdenlive / MLT project files.
/// Strictly disables DTD processing and external entity resolution (no XXE).
/// Never uses blind regex replacement.
/// </summary>
public static class KdenliveProjectParser
{
    public static ParsedKdenliveProject ParseFile(string path)
    {
        using var fs = File.OpenRead(path);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = false
        };
        using var xr = XmlReader.Create(fs, settings);
        var doc = XDocument.Load(xr);
        var root = doc.Root ?? throw new InvalidDataException("Empty Kdenlive XML document.");

        int width = 1920, height = 1080, fpsNum = 60, fpsDen = 1;
        var profile = root.Element("profile");
        if (profile is not null)
        {
            int.TryParse(profile.Attribute("width")?.Value, out width);
            int.TryParse(profile.Attribute("height")?.Value, out height);
            int.TryParse(profile.Attribute("frame_rate_num")?.Value, out fpsNum);
            int.TryParse(profile.Attribute("frame_rate_den")?.Value, out fpsDen);
        }
        double fps = fpsDen > 0 ? (double)fpsNum / fpsDen : 60.0;

        // Map producer/chain id -> resource path
        var resources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var el in root.Elements().Where(e => e.Name.LocalName is "producer" or "chain"))
        {
            string? id = el.Attribute("id")?.Value;
            if (string.IsNullOrEmpty(id)) continue;
            string? res = el.Elements("property")
                .FirstOrDefault(p => p.Attribute("name")?.Value == "resource")?.Value;
            if (res is not null) resources[id] = res;
        }

        // Check main_bin and docproperties
        var mainBin = root.Elements("playlist")
            .FirstOrDefault(p => p.Attribute("id")?.Value == "main_bin");
        bool hasDocProps = mainBin?.Elements("property")
            .Any(p => (p.Attribute("name")?.Value ?? "").StartsWith("kdenlive:docproperties", StringComparison.Ordinal)) == true;
        string? kVer = mainBin?.Elements("property")
            .FirstOrDefault(p => p.Attribute("name")?.Value == "kdenlive:docproperties.version")?.Value;

        var trackIds = new List<string>();
        var clips = new List<ParsedClipEntry>();

        // Read all timeline entries from non-bin playlists (exclude main_bin and empty/black tracks)
        foreach (var pl in root.Elements("playlist"))
        {
            string plId = pl.Attribute("id")?.Value ?? "";
            if (plId == "main_bin" || string.IsNullOrEmpty(plId)) continue;
            trackIds.Add(plId);

            foreach (var entry in pl.Elements("entry"))
            {
                string prodId = entry.Attribute("producer")?.Value ?? "";
                if (!resources.TryGetValue(prodId, out var res)) res = prodId;
                if (res is "black" or "color") continue;

                string inRaw = entry.Attribute("in")?.Value ?? "0";
                string outRaw = entry.Attribute("out")?.Value ?? "0";
                double inSec = ParseMltTimeToSeconds(inRaw, fps);
                double outSec = ParseMltTimeToSeconds(outRaw, fps);
                clips.Add(new ParsedClipEntry(prodId, res, inRaw, outRaw, inSec, outSec));
            }
        }

        return new ParsedKdenliveProject(
            path, width, height, fpsNum, fpsDen, kVer, trackIds, clips, mainBin is not null, hasDocProps);
    }

    public static double ParseMltTimeToSeconds(string raw, double fps)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        raw = raw.Trim();
        if (raw.Contains(':'))
        {
            // HH:MM:SS.mmm or HH:MM:SS,mmm
            var parts = raw.Replace(',', '.').Split(':');
            if (parts.Length == 3 &&
                double.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out double h) &&
                double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out double m) &&
                double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out double s))
            {
                return h * 3600 + m * 60 + s;
            }
        }
        if (double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out double frames))
        {
            return fps > 0 ? frames / fps : frames;
        }
        return 0;
    }

    public static string FramesToMltTimecode(int frameIndex, int fpsNum, int fpsDen)
    {
        double fps = fpsDen > 0 ? (double)fpsNum / fpsDen : 60.0;
        double totalSec = frameIndex / fps;
        int hh = (int)(totalSec / 3600);
        int mm = (int)((totalSec % 3600) / 60);
        double ss = totalSec % 60;
        return $"{hh:D2}:{mm:D2}:{ss:00.000}";
    }
}
