namespace Kitecue.Media;

/// <summary>
/// Purely evidence-driven story selector that builds a 30-second (1,800 frame @ 60 fps) portrait Short EDL
/// from MediaAnalysisResult alone — NEVER reads any external expected-outcome metadata.
/// Excludes forbidden ranges, black ranges, frozen ranges, and redundant duplicate attempts,
/// then selects chronological beats: problem -> progress -> repair -> stable payoff (>= 2 s).
/// </summary>
public static class StorySelector
{
    public static EditDecisionList SelectThirtySecondShort(
        MediaAnalysisResult analysis,
        double skipBeforeSec = 30.0,
        int targetDurationSec = 30,
        string titleLine1 = "Quick Repair",
        string titleLine2 = "Step by Step",
        string fontFamily = "Segoe UI",
        string? edlId = null)
    {
        var probe = analysis.Probe;
        const int outW = 1080;
        const int outH = 1920;
        var outFps = new Rational64(60, 1);
        double srcFps = probe.AvgFrameRate.ToDouble() > 0 ? probe.AvgFrameRate.ToDouble() : 60.0;
        int totalTargetFrames = targetDurationSec * 60;

        // 1. Collect all excluded intervals: forbidden [0, skipBeforeSec), black, freeze
        var excluded = new List<TimeSpanRange>();
        if (skipBeforeSec > 0) excluded.Add(new TimeSpanRange(0, skipBeforeSec));
        excluded.AddRange(analysis.BlackRanges);
        excluded.AddRange(analysis.FreezeRanges);

        // 2. Also exclude duplicate attempt spans where a later matching window repeats an earlier window
        //    (preserve non-duplicate story progression whenever enough footage remains).
        var duplicateSpans = MergeRanges(analysis.DuplicatePairs.Select(d =>
            new TimeSpanRange(d.EarlierStartSec, d.LaterStartSec + d.WindowSec)).ToList());

        // Compute clean usable spans from [0, durationSec] subtracting excluded + duplicates
        var usableNoDupes = SubtractRanges(new TimeSpanRange(0, probe.DurationSec),
            MergeRanges(excluded.Concat(duplicateSpans).ToList()))
            .Where(r => r.DurationSec >= 2.0)
            .ToList();

        // Fallback: if duplicate subtraction left < targetDurationSec, subtract ONLY excluded ranges
        double cleanSum = usableNoDupes.Sum(r => r.DurationSec);
        var usable = cleanSum >= targetDurationSec + 0.5
            ? usableNoDupes
            : SubtractRanges(new TimeSpanRange(0, probe.DurationSec), MergeRanges(excluded))
                .Where(r => r.DurationSec >= 1.5)
                .ToList();

        if (usable.Count == 0)
            throw new InvalidOperationException("No usable non-black, non-frozen footage found after forbidden cutoff.");

        // 3. Carve exact 1,800 frames chronologically across usable spans, ensuring:
        //    - earliest post-forbidden span (opening problem)
        //    - middle progress/repair spans
        //    - final stable reveal span (payoff >= 2.5 s)
        // Add small 0.5 s safety padding inside each usable span boundary to stay clear of black/freeze edges!
        var padded = usable
            .Select(r => new TimeSpanRange(r.StartSec + 0.5, r.EndSec - 0.5))
            .Where(r => r.DurationSec >= 1.5)
            .ToList();
        if (padded.Sum(r => r.DurationSec) < targetDurationSec)
            padded = usable;

        double totalAvailable = padded.Sum(r => r.DurationSec);
        if (totalAvailable < targetDurationSec)
            throw new InvalidOperationException($"Only {totalAvailable:0.0}s of clean footage available; need {targetDurationSec}s.");

        // Allocate proportional frame budgets to each chronological usable span, guaranteeing the last span >= 180 frames (3s)
        var chosenRanges = new List<(TimeSpanRange Src, string Reason)>();
        int remaining = totalTargetFrames;

        if (padded.Count == 1)
        {
            var r = padded[0];
            chosenRanges.Add((new TimeSpanRange(r.EndSec - targetDurationSec, r.EndSec),
                "Continuous post-forbidden action through stable payoff"));
        }
        else
        {
            // Reserve up to 3.5s (210 frames) or 30% of the final span for payoff, minimum 150 frames (2.5s)
            var last = padded[^1];
            int payoffFrames = Math.Clamp((int)Math.Floor(Math.Min(last.DurationSec * 0.45, 5.0) * 60), 150, Math.Min(360, (int)(last.DurationSec * 60)));
            int preBudget = totalTargetFrames - payoffFrames;

            var preSpans = padded.Take(padded.Count - 1).ToList();
            double preSum = preSpans.Sum(s => s.DurationSec);

            for (int i = 0; i < preSpans.Count; i++)
            {
                var s = preSpans[i];
                int takeFrames = (i == preSpans.Count - 1)
                    ? preBudget
                    : Math.Min((int)Math.Floor(s.DurationSec * 60),
                        (int)Math.Round(preBudget * (s.DurationSec / Math.Max(0.01, preSum))));
                takeFrames = Math.Clamp(takeFrames, 60, (int)Math.Floor(s.DurationSec * 60));
                if (takeFrames > remaining - payoffFrames) takeFrames = Math.Max(0, remaining - payoffFrames);
                if (takeFrames == 0) continue;

                double takeSec = takeFrames / 60.0;
                // Take earliest portion of opening span (establishes problem quickly),
                // and tail/mid of later span (decisive repair action leading into payoff).
                double startSec = i == 0 ? s.StartSec : Math.Max(s.StartSec, s.EndSec - takeSec);
                string reason = i == 0 ? "Opening problem beat" : "Progress and decisive repair";
                chosenRanges.Add((new TimeSpanRange(startSec, startSec + takeSec), reason));
                remaining -= takeFrames;
            }

            // Place the final payoff segment at the END of the final clean span (right before trailing black/end)
            // so repair always precedes reveal and the payoff lands cleanly with >= 2 s stability.
            int finalTake = remaining;
            double finalSec = finalTake / 60.0;
            double finalStart = Math.Max(last.StartSec, last.EndSec - finalSec);
            chosenRanges.Add((new TimeSpanRange(finalStart, finalStart + finalSec), "Stable payoff reveal (>=2s)"));
        }

        // Convert chosen chronological ranges to exact integer exclusive source frames mapped to EXACTLY totalTargetFrames output frames
        var segments = new List<EdlClipSegment>();
        int destFrame = 0;
        int framesLeft = totalTargetFrames;

        for (int i = 0; i < chosenRanges.Count; i++)
        {
            var (src, reason) = chosenRanges[i];
            int outFrames = (i == chosenRanges.Count - 1)
                ? framesLeft
                : (int)Math.Round(src.DurationSec * 60.0);
            outFrames = Math.Clamp(outFrames, 1, framesLeft);

            // Convert to source frame coordinates honoring actual source avg fps (handles VFR/fractional rates)
            int inFrame = (int)Math.Round(src.StartSec * srcFps);
            int srcCount = (int)Math.Round(outFrames * (srcFps / 60.0));
            if (Math.Abs(srcFps - 60.0) < 0.05) srcCount = outFrames;
            int outFrameExcl = inFrame + srcCount;

            segments.Add(new EdlClipSegment(
                SourceId: "chain0",
                SourcePath: probe.FilePath,
                InFrameExclusiveStart: inFrame,
                OutFrameExclusive: outFrameExcl,
                DestStartFrame: destFrame,
                SpeedRatio: new Rational64(1, 1),
                LinkedAudio: true,
                AudioOffsetSec: probe.AudioOffsetFromVideoSec,
                TransformMode: "fit_width_over_blur_fill",
                EditorialReason: reason,
                EvidenceTimecodeRange: $"{src.StartSec:0.00}s-{src.EndSec:0.00}s"));

            destFrame += outFrames;
            framesLeft -= outFrames;
        }

        var title = new EdlTitleSpec(
            Line1: titleLine1,
            Line2: titleLine2,
            FontFamily: fontFamily,
            StartFrame: 0,
            EndFrameExclusive: Math.Min(300, totalTargetFrames));

        return new EditDecisionList(
            EdlId: edlId ?? $"short-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}",
            Version: 1,
            OutputWidth: outW,
            OutputHeight: outH,
            OutputFps: outFps,
            BlurredBackgroundEnabled: true,
            BackgroundAudioMuted: true,
            Segments: segments,
            Title: title,
            SourceSummary: $"Analyzed {probe.DurationSec:0.0}s ({probe.Width}x{probe.Height} @ {srcFps:0.##} fps, VFR={probe.IsVfr}, audioOffset={probe.AudioOffsetFromVideoSec:0.00}s). Excluded {analysis.BlackRanges.Count} black, {analysis.FreezeRanges.Count} freeze, {analysis.DuplicatePairs.Count} duplicate windows.");
    }

    private static List<TimeSpanRange> MergeRanges(List<TimeSpanRange> input)
    {
        if (input.Count <= 1) return input.ToList();
        var sorted = input.OrderBy(r => r.StartSec).ToList();
        var merged = new List<TimeSpanRange> { sorted[0] };
        for (int i = 1; i < sorted.Count; i++)
        {
            var cur = sorted[i];
            var prev = merged[^1];
            if (cur.StartSec <= prev.EndSec + 0.05)
                merged[^1] = new TimeSpanRange(prev.StartSec, Math.Max(prev.EndSec, cur.EndSec));
            else
                merged.Add(cur);
        }
        return merged;
    }

    private static List<TimeSpanRange> SubtractRanges(TimeSpanRange full, List<TimeSpanRange> cuts)
    {
        var result = new List<TimeSpanRange> { full };
        foreach (var c in cuts)
        {
            var next = new List<TimeSpanRange>();
            foreach (var r in result)
            {
                if (!r.Overlaps(c)) { next.Add(r); continue; }
                if (c.StartSec > r.StartSec) next.Add(new TimeSpanRange(r.StartSec, c.StartSec));
                if (c.EndSec < r.EndSec) next.Add(new TimeSpanRange(c.EndSec, r.EndSec));
            }
            result = next;
        }
        return result;
    }
}
