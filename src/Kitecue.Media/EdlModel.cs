namespace Kitecue.Media;

public sealed record EdlClipSegment(
    string SourceId,
    string SourcePath,
    int InFrameExclusiveStart,   // inclusive source start frame
    int OutFrameExclusive,       // exclusive source end frame: duration = OutFrameExclusive - InFrameExclusiveStart
    int DestStartFrame,
    Rational64 SpeedRatio,
    bool LinkedAudio,
    double AudioOffsetSec,
    string TransformMode,
    string EditorialReason,
    string EvidenceTimecodeRange)
{
    public int SourceFrameCount => OutFrameExclusive - InFrameExclusiveStart;
    public int OutputFrameCount => (int)Math.Round(SourceFrameCount / Math.Max(0.01, SpeedRatio.ToDouble()));
    public int OutFrameInclusive => Math.Max(InFrameExclusiveStart, OutFrameExclusive - 1);
}

public sealed record EdlTitleSpec(
    string Line1,
    string Line2,
    string FontFamily,
    int StartFrame,
    int EndFrameExclusive,
    int SafeMarginLeftPx = 96,
    int SafeMarginRightPx = 96,
    int TopOffsetPx = 150);

public sealed record EditDecisionList(
    string EdlId,
    int Version,
    int OutputWidth,
    int OutputHeight,
    Rational64 OutputFps,
    bool BlurredBackgroundEnabled,
    bool BackgroundAudioMuted,
    IReadOnlyList<EdlClipSegment> Segments,
    EdlTitleSpec Title,
    string SourceSummary)
{
    public int TotalOutputFrames => Segments.Sum(s => s.OutputFrameCount);
}

public sealed record EdlValidationResult(bool IsValid, IReadOnlyList<string> Errors);

public static class EdlValidator
{
    public static EdlValidationResult Validate(
        EditDecisionList edl,
        MediaProbeResult probe,
        double? forbiddenBeforeSec = null,
        int? requiredOutputFrames = null,
        IReadOnlyList<TimeSpanRange>? blackRanges = null,
        IReadOnlyList<TimeSpanRange>? freezeRanges = null)
    {
        var errors = new List<string>();
        double fps = edl.OutputFps.ToDouble();
        if (fps <= 0) errors.Add("Output frame rate must be positive.");
        if (edl.Segments.Count == 0) errors.Add("EDL has zero segments.");

        int expectedDest = 0;
        int prevOut = -1;
        for (int i = 0; i < edl.Segments.Count; i++)
        {
            var seg = edl.Segments[i];
            if (seg.InFrameExclusiveStart < 0 || seg.OutFrameExclusive <= seg.InFrameExclusiveStart)
                errors.Add($"Segment {i}: invalid frame range [{seg.InFrameExclusiveStart}, {seg.OutFrameExclusive}).");

            if (probe.TotalEstimatedFrames > 0 && seg.OutFrameExclusive > probe.TotalEstimatedFrames + 5)
                errors.Add($"Segment {i}: out frame {seg.OutFrameExclusive} exceeds source length {probe.TotalEstimatedFrames}.");

            if (seg.DestStartFrame != expectedDest)
                errors.Add($"Segment {i}: destination gap/overlap (expected start {expectedDest}, got {seg.DestStartFrame}).");
            expectedDest += seg.OutputFrameCount;

            if (seg.InFrameExclusiveStart < prevOut)
                errors.Add($"Segment {i}: overlapping or out-of-order source range.");
            prevOut = seg.OutFrameExclusive;

            double srcFps = probe.AvgFrameRate.ToDouble() > 0 ? probe.AvgFrameRate.ToDouble() : fps;
            double segStartSec = seg.InFrameExclusiveStart / srcFps;
            double segEndSec = seg.OutFrameExclusive / srcFps;
            var segRange = new TimeSpanRange(segStartSec, segEndSec);

            if (forbiddenBeforeSec.HasValue && segStartSec < forbiddenBeforeSec.Value - 0.001)
                errors.Add($"Segment {i}: starts at {segStartSec:0.00}s inside forbidden range [0, {forbiddenBeforeSec:0.00}s).");

            if (blackRanges is not null)
            {
                foreach (var b in blackRanges)
                    if (segRange.Overlaps(b))
                        errors.Add($"Segment {i} ({segStartSec:0.00}..{segEndSec:0.00}s) overlaps black range ({b.StartSec:0.00}..{b.EndSec:0.00}s).");
            }

            if (freezeRanges is not null)
            {
                foreach (var f in freezeRanges)
                    if (segRange.Overlaps(f))
                        errors.Add($"Segment {i} ({segStartSec:0.00}..{segEndSec:0.00}s) overlaps freeze range ({f.StartSec:0.00}..{f.EndSec:0.00}s).");
            }
        }

        if (requiredOutputFrames.HasValue && edl.TotalOutputFrames != requiredOutputFrames.Value)
            errors.Add($"Total output frames {edl.TotalOutputFrames} != required {requiredOutputFrames.Value}.");

        if (edl.Title.SafeMarginLeftPx < 60 || edl.Title.SafeMarginRightPx < 60)
            errors.Add("Title safe margins are too narrow (<60 px).");

        if (edl.BlurredBackgroundEnabled && !edl.BackgroundAudioMuted)
            errors.Add("Blurred background track audio must be muted.");

        return new EdlValidationResult(errors.Count == 0, errors);
    }
}
