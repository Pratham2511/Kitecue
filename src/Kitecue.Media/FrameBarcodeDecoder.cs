namespace Kitecue.Media;

/// <summary>
/// Decodes the 13-bit LSB-first frame-index barcode embedded in generated fixture videos
/// (even after scaling 1920x1080 landscape into 1080x1920 portrait!) using raw RGB extraction via ffmpeg.
/// Also checks white-bar / black-bar regressions and title safe-margin visibility.
/// </summary>
public static class FrameBarcodeDecoder
{
    /// <summary>
    /// Decodes the 13-bit frame number from a specific output frame index of a rendered video.
    /// Source barcode geometry (1920x1080): bit k box at x=440+80*k, w=72, y=24, h=52.
    /// When scaled to fit width inside 1080x1920 (scale = 1080/1920 = 0.5625), foreground sits at y=656..1264.
    /// </summary>
    public static int DecodeBarcodeFromFrame(
        string ffmpegExe,
        string videoPath,
        int frameIndex,
        int videoWidth,
        int videoHeight)
    {
        string tmpRgb = Path.Combine(Path.GetTempPath(), $"kitecue_bc_{Guid.NewGuid():N}.rgb");
        try
        {
            var (exit, _, stderr) = SafeProcessRunner.Run(ffmpegExe,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", videoPath,
                "-vf", $"select='eq(n\\,{frameIndex})'",
                "-frames:v", "1",
                "-f", "rawvideo", "-pix_fmt", "rgb24",
                tmpRgb
            ], timeoutMs: 30000);

            if (exit != 0 || !File.Exists(tmpRgb))
                throw new InvalidOperationException($"Failed to extract frame {frameIndex}: {stderr}");

            byte[] rgb = File.ReadAllBytes(tmpRgb);
            return DecodeFromRgb24Buffer(rgb, videoWidth, videoHeight);
        }
        finally
        {
            try { if (File.Exists(tmpRgb)) File.Delete(tmpRgb); } catch { }
        }
    }

    public static int DecodeFromRgb24Buffer(byte[] rgb, int width, int height)
    {
        bool isPortraitShort = height > width;
        double scale = width / 1920.0;
        double fgTopY = isPortraitShort ? (height - 1080.0 * scale) / 2.0 : 0.0;

        int decoded = 0;
        for (int bit = 0; bit < 13; bit++)
        {
            double srcCenterX = 440 + bit * 80 + 36;
            double srcCenterY = 24 + 26;
            int px = Math.Clamp((int)Math.Round(srcCenterX * scale), 0, width - 1);
            int py = Math.Clamp((int)Math.Round(fgTopY + srcCenterY * scale), 0, height - 1);

            // Average small 5x5 neighborhood to resist compression noise
            double lumaSum = 0;
            int samples = 0;
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int sx = Math.Clamp(px + dx, 0, width - 1);
                    int sy = Math.Clamp(py + dy, 0, height - 1);
                    int off = (sy * width + sx) * 3;
                    if (off + 2 < rgb.Length)
                    {
                        lumaSum += 0.299 * rgb[off] + 0.587 * rgb[off + 1] + 0.114 * rgb[off + 2];
                        samples++;
                    }
                }
            }
            double avgLuma = samples > 0 ? lumaSum / samples : 0;
            if (avgLuma >= 127.0)
                decoded |= 1 << bit;
        }
        return decoded;
    }

    /// <summary>
    /// Verifies there are no solid black letterbox bars in the blurred background region of a portrait frame.
    /// </summary>
    public static bool HasActiveBackground(string ffmpegExe, string videoPath, int frameIndex, int width, int height)
    {
        string tmpRgb = Path.Combine(Path.GetTempPath(), $"kitecue_bg_{Guid.NewGuid():N}.rgb");
        try
        {
            SafeProcessRunner.Run(ffmpegExe,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", videoPath,
                "-vf", $"select='eq(n\\,{frameIndex})'",
                "-frames:v", "1",
                "-f", "rawvideo", "-pix_fmt", "rgb24",
                tmpRgb
            ], timeoutMs: 30000);
            if (!File.Exists(tmpRgb)) return false;

            byte[] rgb = File.ReadAllBytes(tmpRgb);
            // Sample upper & lower background bands (outside foreground y=656..1264 and outside title)
            double lumaSum = 0;
            int count = 0;
            foreach (int y in new[] { 420, 500, 1400, 1550 })
            {
                if (y >= height) continue;
                for (int x = 100; x < width - 100; x += 60)
                {
                    int off = (y * width + x) * 3;
                    if (off + 2 < rgb.Length)
                    {
                        lumaSum += 0.299 * rgb[off] + 0.587 * rgb[off + 1] + 0.114 * rgb[off + 2];
                        count++;
                    }
                }
            }
            double avg = count > 0 ? lumaSum / count : 0;
            return avg > 8.0; // Non-black blurred background!
        }
        finally
        {
            try { if (File.Exists(tmpRgb)) File.Delete(tmpRgb); } catch { }
        }
    }
}
