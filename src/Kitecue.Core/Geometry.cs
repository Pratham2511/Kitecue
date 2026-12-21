namespace Kitecue.Core;

public readonly record struct PointD(double X, double Y);

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public PointD Center => new(X + Width / 2.0, Y + Height / 2.0);
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(PointD pt)
        => !IsEmpty && pt.X >= X && pt.X <= Right && pt.Y >= Y && pt.Y <= Bottom;

    public bool Intersects(RectD other)
        => !IsEmpty && !other.IsEmpty
           && X < other.Right && Right > other.X
           && Y < other.Bottom && Bottom > other.Y;

    public RectD Intersect(RectD other)
    {
        double l = Math.Max(X, other.X);
        double t = Math.Max(Y, other.Y);
        double r = Math.Min(Right, other.Right);
        double b = Math.Min(Bottom, other.Bottom);
        return r > l && b > t ? new RectD(l, t, r - l, b - t) : default;
    }

    public double Area => IsEmpty ? 0.0 : Width * Height;

    public double IoU(RectD other)
    {
        double inter = Intersect(other).Area;
        if (inter <= 0) return 0.0;
        double union = Area + other.Area - inter;
        return union > 0 ? inter / union : 0.0;
    }
}

public sealed record MonitorInfo(
    string DeviceName,
    RectD BoundsPx,
    RectD WorkAreaPx,
    double DpiX,
    double DpiY,
    bool IsPrimary)
{
    public double ScaleX => DpiX / 96.0;
    public double ScaleY => DpiY / 96.0;
}

/// <summary>
/// Captures the exact geometric chain between a captured window/client buffer,
/// any crop/letterbox applied before sending to a vision model, and the virtual desktop.
/// </summary>
public sealed record CaptureGeometry(
    RectD WindowOrClientRectPx,
    int SourceWidthPx,
    int SourceHeightPx,
    RectD CropRectInSourcePx,
    int ModelInputWidthPx,
    int ModelInputHeightPx,
    RectD LetterboxContentRectInModelPx,
    double MonitorDpiX,
    double MonitorDpiY,
    PointD MonitorOriginPx)
{
    public static CaptureGeometry IdentityForWindow(
        RectD windowRectPx,
        double monitorDpiX,
        double monitorDpiY,
        PointD monitorOriginPx)
    {
        int w = Math.Max(1, (int)Math.Round(windowRectPx.Width));
        int h = Math.Max(1, (int)Math.Round(windowRectPx.Height));
        var full = new RectD(0, 0, w, h);
        return new CaptureGeometry(
            windowRectPx,
            w,
            h,
            full,
            w,
            h,
            full,
            monitorDpiX,
            monitorDpiY,
            monitorOriginPx);
    }
}

/// <summary>
/// Explicit coordinate conversion pipeline:
/// model-normalized [0..1] -> model pixels -> letterbox removal -> crop offset ->
/// source capture pixels -> window/client virtual desktop pixels -> per-monitor WPF DIPs.
/// </summary>
public static class CoordinateTransform
{
    public static PointD ModelNormalizedToVirtualDesktopPx(PointD norm, CaptureGeometry geom)
    {
        ArgumentNullException.ThrowIfNull(geom);
        if (geom.LetterboxContentRectInModelPx.IsEmpty || geom.CropRectInSourcePx.IsEmpty)
            throw new InvalidOperationException("Capture geometry has empty letterbox or crop rect.");

        double modelX = norm.X * geom.ModelInputWidthPx;
        double modelY = norm.Y * geom.ModelInputHeightPx;

        double lbRelX = (modelX - geom.LetterboxContentRectInModelPx.X) / geom.LetterboxContentRectInModelPx.Width;
        double lbRelY = (modelY - geom.LetterboxContentRectInModelPx.Y) / geom.LetterboxContentRectInModelPx.Height;

        double srcX = geom.CropRectInSourcePx.X + lbRelX * geom.CropRectInSourcePx.Width;
        double srcY = geom.CropRectInSourcePx.Y + lbRelY * geom.CropRectInSourcePx.Height;

        double scaleWinX = geom.WindowOrClientRectPx.Width / Math.Max(1, geom.SourceWidthPx);
        double scaleWinY = geom.WindowOrClientRectPx.Height / Math.Max(1, geom.SourceHeightPx);

        double desktopX = geom.WindowOrClientRectPx.X + srcX * scaleWinX;
        double desktopY = geom.WindowOrClientRectPx.Y + srcY * scaleWinY;

        return new PointD(desktopX, desktopY);
    }

    public static RectD ModelNormalizedRectToVirtualDesktopPx(RectD normRect, CaptureGeometry geom)
    {
        var tl = ModelNormalizedToVirtualDesktopPx(new PointD(normRect.X, normRect.Y), geom);
        var br = ModelNormalizedToVirtualDesktopPx(new PointD(normRect.Right, normRect.Bottom), geom);
        return new RectD(tl.X, tl.Y, Math.Max(0, br.X - tl.X), Math.Max(0, br.Y - tl.Y));
    }

    public static PointD VirtualDesktopPxToMonitorLocalDips(PointD desktopPx, MonitorInfo monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        double localPxX = desktopPx.X - monitor.BoundsPx.X;
        double localPxY = desktopPx.Y - monitor.BoundsPx.Y;
        return new PointD(localPxX / monitor.ScaleX, localPxY / monitor.ScaleY);
    }

    public static RectD VirtualDesktopPxRectToMonitorLocalDips(RectD desktopRectPx, MonitorInfo monitor)
    {
        var tl = VirtualDesktopPxToMonitorLocalDips(new PointD(desktopRectPx.X, desktopRectPx.Y), monitor);
        var br = VirtualDesktopPxToMonitorLocalDips(new PointD(desktopRectPx.Right, desktopRectPx.Bottom), monitor);
        return new RectD(tl.X, tl.Y, Math.Max(0, br.X - tl.X), Math.Max(0, br.Y - tl.Y));
    }

    public static PointD MonitorLocalDipsToVirtualDesktopPx(PointD localDips, MonitorInfo monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        return new PointD(
            monitor.BoundsPx.X + localDips.X * monitor.ScaleX,
            monitor.BoundsPx.Y + localDips.Y * monitor.ScaleY);
    }

    public static MonitorInfo? FindMonitorForPoint(PointD desktopPx, IReadOnlyList<MonitorInfo> monitors)
    {
        foreach (var m in monitors)
        {
            if (m.BoundsPx.Contains(desktopPx))
                return m;
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
    }

    public static bool IsRectVisibleOnAnyMonitor(RectD rectPx, IReadOnlyList<MonitorInfo> monitors)
    {
        if (rectPx.IsEmpty) return false;
        foreach (var m in monitors)
        {
            if (m.BoundsPx.Intersects(rectPx))
                return true;
        }
        return false;
    }
}
