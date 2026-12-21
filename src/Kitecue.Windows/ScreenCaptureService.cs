using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Kitecue.Core;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace Kitecue.Windows;

/// <summary>
/// Screen and window capture adapter using Windows.Graphics.Capture (WGC) as primary path
/// with PrintWindow(PW_RENDERFULLCONTENT) fallback, local masking for sensitive/overlay regions,
/// and black/blank frame detection.
/// </summary>
public sealed class ScreenCaptureService : ICapture
{
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        int CreateForWindow(nint window, ref Guid iid, out nint result);
        int CreateForMonitor(nint monitor, ref Guid iid, out nint result);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        nint adapter,
        int driverType,
        nint software,
        uint flags,
        nint featureLevels,
        uint featureLevelsCount,
        uint sdkVersion,
        out nint device,
        out int featureLevel,
        out nint immediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    public async Task<CapturedImage?> CaptureWindowAsync(
        WindowIdentity window,
        IReadOnlyList<RectD>? maskRectsPx,
        CancellationToken cancellationToken)
    {
        if (window.Hwnd == 0 || Win32Native.IsIconic(window.Hwnd) || Win32Native.IsSecureDesktopOrLocked())
            return null;

        if (!Win32Native.GetWindowRect(window.Hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0)
            return null;

        var winRect = new RectD(rect.Left, rect.Top, rect.Width, rect.Height);
        var monitors = MonitorHelpers.GetMonitors();
        var mon = CoordinateTransform.FindMonitorForPoint(winRect.Center, monitors)
                  ?? new MonitorInfo("Primary", winRect, winRect, 96, 96, true);

        Bitmap? bmp = null;
        string method = "WGC";
        try
        {
            bmp = await TryCaptureWindowWgcAsync(window.Hwnd, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            bmp = null;
        }

        if (bmp is null)
        {
            method = "PrintWindow";
            bmp = CaptureWindowPrintWindow(window.Hwnd, rect.Width, rect.Height);
        }

        if (bmp is null) return null;

        using (bmp)
        {
            if (maskRectsPx is { Count: > 0 })
            {
                ApplyLocalMasks(bmp, winRect, maskRectsPx);
            }

            bool isBlank = DetectBlackOrBlank(bmp);
            var geom = CaptureGeometry.IdentityForWindow(winRect, mon.DpiX, mon.DpiY, new PointD(mon.BoundsPx.X, mon.BoundsPx.Y));

            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return new CapturedImage(ms.ToArray(), bmp.Width, bmp.Height, geom, isBlank, method);
        }
    }

    public async Task<CapturedImage?> CaptureWindowResizedAsync(
        WindowIdentity window,
        IReadOnlyList<RectD>? maskRectsPx,
        RectD? cropRegionPx,
        int maxDimensionPx,
        CancellationToken cancellationToken)
    {
        var full = await CaptureWindowAsync(window, maskRectsPx, cancellationToken).ConfigureAwait(false);
        if (full is null) return null;

        using var srcStream = new MemoryStream(full.PngBytes);
        using var srcBmp = new Bitmap(srcStream);

        Rectangle cropRect = new(0, 0, srcBmp.Width, srcBmp.Height);
        if (cropRegionPx is { IsEmpty: false } cr)
        {
            int lx = Math.Clamp((int)Math.Round(cr.X - full.Geometry.WindowOrClientRectPx.X), 0, Math.Max(0, srcBmp.Width - 1));
            int ly = Math.Clamp((int)Math.Round(cr.Y - full.Geometry.WindowOrClientRectPx.Y), 0, Math.Max(0, srcBmp.Height - 1));
            int lw = Math.Clamp((int)Math.Round(cr.Width), 1, srcBmp.Width - lx);
            int lh = Math.Clamp((int)Math.Round(cr.Height), 1, srcBmp.Height - ly);
            cropRect = new Rectangle(lx, ly, lw, lh);
        }

        int maxDim = Math.Max(256, maxDimensionPx);
        double scale = Math.Min(1.0, Math.Min((double)maxDim / cropRect.Width, (double)maxDim / cropRect.Height));
        int outW = Math.Max(1, (int)Math.Round(cropRect.Width * scale));
        int outH = Math.Max(1, (int)Math.Round(cropRect.Height * scale));

        if (cropRect.X == 0 && cropRect.Y == 0 && cropRect.Width == srcBmp.Width && cropRect.Height == srcBmp.Height && outW == srcBmp.Width && outH == srcBmp.Height)
            return full;

        using var outBmp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(outBmp))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(srcBmp, new Rectangle(0, 0, outW, outH), cropRect, GraphicsUnit.Pixel);
        }

        var geom = new CaptureGeometry(
            WindowOrClientRectPx: full.Geometry.WindowOrClientRectPx,
            SourceWidthPx: srcBmp.Width,
            SourceHeightPx: srcBmp.Height,
            CropRectInSourcePx: new RectD(cropRect.X, cropRect.Y, cropRect.Width, cropRect.Height),
            ModelInputWidthPx: outW,
            ModelInputHeightPx: outH,
            LetterboxContentRectInModelPx: new RectD(0, 0, outW, outH),
            MonitorDpiX: full.Geometry.MonitorDpiX,
            MonitorDpiY: full.Geometry.MonitorDpiY,
            MonitorOriginPx: full.Geometry.MonitorOriginPx);

        using var outMs = new MemoryStream();
        outBmp.Save(outMs, ImageFormat.Png);
        return new CapturedImage(outMs.ToArray(), outW, outH, geom, DetectBlackOrBlank(outBmp), full.Method);
    }

    public Task<CapturedImage?> CaptureMonitorAsync(MonitorInfo monitor, CancellationToken cancellationToken)
    {
        if (Win32Native.IsSecureDesktopOrLocked() || monitor.BoundsPx.IsEmpty)
            return Task.FromResult<CapturedImage?>(null);

        int x = (int)Math.Round(monitor.BoundsPx.X);
        int y = (int)Math.Round(monitor.BoundsPx.Y);
        int w = Math.Max(1, (int)Math.Round(monitor.BoundsPx.Width));
        int h = Math.Max(1, (int)Math.Round(monitor.BoundsPx.Height));

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }

        bool isBlank = DetectBlackOrBlank(bmp);
        var geom = CaptureGeometry.IdentityForWindow(monitor.BoundsPx, monitor.DpiX, monitor.DpiY, new PointD(monitor.BoundsPx.X, monitor.BoundsPx.Y));
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return Task.FromResult<CapturedImage?>(new CapturedImage(ms.ToArray(), w, h, geom, isBlank, "CopyFromScreen"));
    }

    private static async Task<Bitmap?> TryCaptureWindowWgcAsync(nint hwnd, CancellationToken ct)
    {
        if (!GraphicsCaptureSession.IsSupported()) return null;

        // Create D3D11 device + WinRT IDirect3DDevice
        const int D3D_DRIVER_TYPE_HARDWARE = 1;
        const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        const uint D3D11_SDK_VERSION = 7;

        int hr = D3D11CreateDevice(0, D3D_DRIVER_TYPE_HARDWARE, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT, 0, 0, D3D11_SDK_VERSION,
            out nint d3dDevPtr, out _, out nint d3dCtxPtr);
        if (hr < 0 || d3dDevPtr == 0) return null;

        nint dxgiPtr = 0;
        nint winrtDevPtr = 0;
        nint itemPtr = 0;
        try
        {
            Guid dxgiIid = IidDxgiDevice;
            hr = Marshal.QueryInterface(d3dDevPtr, in dxgiIid, out dxgiPtr);
            if (hr < 0 || dxgiPtr == 0) return null;

            hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiPtr, out winrtDevPtr);
            if (hr < 0 || winrtDevPtr == 0) return null;

            var d3dDevice = MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevPtr);
            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            Guid itemIid = IidGraphicsCaptureItem;
            hr = interop.CreateForWindow(hwnd, ref itemIid, out itemPtr);
            if (hr < 0 || itemPtr == 0) return null;

            var item = GraphicsCaptureItem.FromAbi(itemPtr);
            if (item.Size.Width <= 0 || item.Size.Height <= 0) return null;

            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                d3dDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
            using var session = pool.CreateCaptureSession(item);
            try { session.IsCursorCaptureEnabled = false; } catch { }
            try { session.IsBorderRequired = false; } catch { }

            var frameTcs = new TaskCompletionSource<SoftwareBitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
            pool.FrameArrived += async (sender, _) =>
            {
                try
                {
                    using var frame = sender.TryGetNextFrame();
                    if (frame is null) return;
                    var sb = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
                    frameTcs.TrySetResult(sb);
                }
                catch (Exception ex)
                {
                    frameTcs.TrySetException(ex);
                }
            };

            session.StartCapture();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));

            using var softwareBmp = await frameTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (softwareBmp is null) return null;

            using var bgra = SoftwareBitmap.Convert(softwareBmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            var pixels = new byte[w * h * 4];
            bgra.CopyToBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(pixels));

            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(pixels, 0, bd.Scan0, pixels.Length);
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
            return bmp;
        }
        finally
        {
            if (itemPtr != 0) Marshal.Release(itemPtr);
            if (winrtDevPtr != 0) Marshal.Release(winrtDevPtr);
            if (dxgiPtr != 0) Marshal.Release(dxgiPtr);
            if (d3dCtxPtr != 0) Marshal.Release(d3dCtxPtr);
            if (d3dDevPtr != 0) Marshal.Release(d3dDevPtr);
        }
    }

    private static Bitmap? CaptureWindowPrintWindow(nint hwnd, int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        nint hdc = g.GetHdc();
        try
        {
            bool ok = Win32Native.PrintWindow(hwnd, hdc, Win32Native.PW_RENDERFULLCONTENT);
            if (!ok) ok = Win32Native.PrintWindow(hwnd, hdc, 0);
            if (!ok)
            {
                bmp.Dispose();
                return null;
            }
        }
        finally
        {
            g.ReleaseHdc(hdc);
        }
        return bmp;
    }

    private static void ApplyLocalMasks(Bitmap bmp, RectD captureOriginRectPx, IReadOnlyList<RectD> maskRectsPx)
    {
        using var g = Graphics.FromImage(bmp);
        using var brush = new SolidBrush(Color.FromArgb(255, 16, 23, 42));
        foreach (var m in maskRectsPx)
        {
            float lx = (float)(m.X - captureOriginRectPx.X);
            float ly = (float)(m.Y - captureOriginRectPx.Y);
            if (lx + m.Width > 0 && ly + m.Height > 0 && lx < bmp.Width && ly < bmp.Height)
            {
                g.FillRectangle(brush, lx, ly, (float)m.Width, (float)m.Height);
            }
        }
    }

    public static bool DetectBlackOrBlank(Bitmap bmp)
    {
        int stepX = Math.Max(1, bmp.Width / 24);
        int stepY = Math.Max(1, bmp.Height / 24);
        Color first = bmp.GetPixel(0, 0);
        int nonBlack = 0;
        int distinct = 0;
        for (int y = 0; y < bmp.Height; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                var c = bmp.GetPixel(x, y);
                if (c.R > 8 || c.G > 8 || c.B > 8) nonBlack++;
                if (Math.Abs(c.R - first.R) > 5 || Math.Abs(c.G - first.G) > 5 || Math.Abs(c.B - first.B) > 5)
                    distinct++;
            }
        }
        return nonBlack == 0 || distinct == 0;
    }

    /// <summary>
    /// Checks whether a specific unique marker RGB color appears in a captured PNG
    /// (used for the SetWindowDisplayAffinity WDA_EXCLUDEFROMCAPTURE self-capture test).
    /// </summary>
    public static int CountMarkerColorPixels(byte[] pngBytes, byte r, byte g, byte b, int tolerance = 12)
    {
        using var ms = new MemoryStream(pngBytes);
        using var bmp = new Bitmap(ms);
        int hits = 0;
        for (int y = 0; y < bmp.Height; y += 2)
        {
            for (int x = 0; x < bmp.Width; x += 2)
            {
                var c = bmp.GetPixel(x, y);
                if (Math.Abs(c.R - r) <= tolerance && Math.Abs(c.G - g) <= tolerance && Math.Abs(c.B - b) <= tolerance)
                    hits++;
            }
        }
        return hits;
    }
}
