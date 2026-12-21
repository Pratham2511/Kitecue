using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Kitecue.Core;
using Kitecue.Windows;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace Kitecue.App;

/// <summary>
/// Per-monitor click-through, non-activating, capture-excluded annotation overlay.
/// Renders highlight boxes, short labels, pulse feedback, and the separate animated Kitecue pointer.
/// </summary>
public sealed class AnnotationOverlayWindow : Window
{
    private readonly Canvas _canvas;
    private readonly Border _highlightBox;
    private readonly Border _labelPill;
    private readonly TextBlock _labelText;
    private readonly Polygon _pointer;
    private readonly Ellipse _pulseRing;
    private readonly WpfRectangle _selfCaptureProbe;

    private double _pointerX = 80;
    private double _pointerY = 80;

    public MonitorInfo Monitor { get; }

    public AnnotationOverlayWindow(MonitorInfo monitor)
    {
        Monitor = monitor;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        Title = $"Kitecue Overlay ({monitor.DeviceName})";

        Left = monitor.BoundsPx.X / monitor.ScaleX;
        Top = monitor.BoundsPx.Y / monitor.ScaleY;
        Width = monitor.BoundsPx.Width / monitor.ScaleX;
        Height = monitor.BoundsPx.Height / monitor.ScaleY;

        _canvas = new Canvas { IsHitTestVisible = false };

        _highlightBox = new Border
        {
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(0x45, 0xDD, 0xBD)),
            BorderThickness = new Thickness(3),
            Background = new SolidColorBrush(WpfColor.FromArgb(0x28, 0xBC, 0xF9, 0xEA)),
            CornerRadius = new CornerRadius(6),
            Visibility = Visibility.Collapsed
        };

        _labelText = new TextBlock
        {
            Foreground = new SolidColorBrush(WpfColor.FromRgb(0x10, 0x17, 0x2A)),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable, Segoe UI"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 12
        };

        _labelPill = new Border
        {
            Background = new SolidColorBrush(WpfColor.FromRgb(0xBC, 0xF9, 0xEA)),
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(0x10, 0x17, 0x2A)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 3, 8, 3),
            Child = _labelText,
            Visibility = Visibility.Collapsed
        };

        _pulseRing = new Ellipse
        {
            Width = 28,
            Height = 28,
            Stroke = new SolidColorBrush(WpfColor.FromRgb(0xFF, 0xA4, 0x77)),
            StrokeThickness = 3,
            Visibility = Visibility.Collapsed
        };

        // Folded kite pointer silhouette
        _pointer = new Polygon
        {
            Points = new PointCollection
            {
                new WpfPoint(0, 0),
                new WpfPoint(22, 10),
                new WpfPoint(12, 13),
                new WpfPoint(9, 24)
            },
            Fill = new SolidColorBrush(WpfColor.FromRgb(0x45, 0xDD, 0xBD)),
            Stroke = new SolidColorBrush(WpfColor.FromRgb(0x10, 0x17, 0x2A)),
            StrokeThickness = 1.6,
            Visibility = Visibility.Collapsed
        };

        _selfCaptureProbe = new WpfRectangle
        {
            Width = 120,
            Height = 120,
            Visibility = Visibility.Collapsed
        };

        _canvas.Children.Add(_highlightBox);
        _canvas.Children.Add(_labelPill);
        _canvas.Children.Add(_pulseRing);
        _canvas.Children.Add(_pointer);
        _canvas.Children.Add(_selfCaptureProbe);
        Content = _canvas;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            MonitorHelpers.ApplyNonActivatingStyles(hwnd, clickThrough: true);
            ExcludeFromCaptureSucceeded = MonitorHelpers.ExcludeWindowFromCapture(hwnd);
        };
    }

    public bool ExcludeFromCaptureSucceeded { get; private set; }

    public void ShowTarget(RectD localRectDips, string label, bool animatePointer, PointerSpeed speed, bool pulse)
    {
        _highlightBox.Width = Math.Max(12, localRectDips.Width + 8);
        _highlightBox.Height = Math.Max(12, localRectDips.Height + 8);
        Canvas.SetLeft(_highlightBox, localRectDips.X - 4);
        Canvas.SetTop(_highlightBox, localRectDips.Y - 4);
        _highlightBox.Visibility = Visibility.Visible;

        _labelText.Text = label;
        Canvas.SetLeft(_labelPill, Math.Max(8, localRectDips.X));
        Canvas.SetTop(_labelPill, Math.Max(8, localRectDips.Y - 28));
        _labelPill.Visibility = Visibility.Visible;

        double targetX = localRectDips.Center.X;
        double targetY = localRectDips.Center.Y;
        MovePointer(targetX, targetY, animatePointer, speed);

        if (pulse)
        {
            Canvas.SetLeft(_pulseRing, targetX - 14);
            Canvas.SetTop(_pulseRing, targetY - 14);
            _pulseRing.Visibility = Visibility.Visible;
            if (SystemParameters.ClientAreaAnimation)
            {
                var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(260));
                _pulseRing.BeginAnimation(OpacityProperty, fade);
            }
        }
        else
        {
            _pulseRing.Visibility = Visibility.Collapsed;
        }
    }

    private void MovePointer(double targetX, double targetY, bool animate, PointerSpeed speed)
    {
        _pointer.Visibility = Visibility.Visible;
        bool reducedMotion = !SystemParameters.ClientAreaAnimation;
        if (!animate || reducedMotion)
        {
            _pointer.BeginAnimation(Canvas.LeftProperty, null);
            _pointer.BeginAnimation(Canvas.TopProperty, null);
            Canvas.SetLeft(_pointer, targetX);
            Canvas.SetTop(_pointer, targetY);
            _pointerX = targetX;
            _pointerY = targetY;
            return;
        }

        double dist = Math.Sqrt(Math.Pow(targetX - _pointerX, 2) + Math.Pow(targetY - _pointerY, 2));
        double normDist = Math.Clamp(dist / 1200.0, 0.0, 1.0);
        double durationMs = speed switch
        {
            PointerSpeed.Fast => 60 + normDist * 60,
            PointerSpeed.Deliberate => 300 + normDist * 200,
            _ => 120 + normDist * 140
        };

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animX = new DoubleAnimation(_pointerX, targetX, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease };
        var animY = new DoubleAnimation(_pointerY, targetY, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease };
        _pointer.BeginAnimation(Canvas.LeftProperty, animX);
        _pointer.BeginAnimation(Canvas.TopProperty, animY);
        _pointerX = targetX;
        _pointerY = targetY;
    }

    public void ShowSelfCaptureProbe(byte r, byte g, byte b)
    {
        _selfCaptureProbe.Fill = new SolidColorBrush(WpfColor.FromRgb(r, g, b));
        Canvas.SetLeft(_selfCaptureProbe, 60);
        Canvas.SetTop(_selfCaptureProbe, 60);
        _selfCaptureProbe.Visibility = Visibility.Visible;
    }

    public void HideSelfCaptureProbe()
    {
        _selfCaptureProbe.Visibility = Visibility.Collapsed;
    }

    public void Clear()
    {
        _pointer.BeginAnimation(Canvas.LeftProperty, null);
        _pointer.BeginAnimation(Canvas.TopProperty, null);
        _pulseRing.BeginAnimation(OpacityProperty, null);
        _highlightBox.Visibility = Visibility.Collapsed;
        _labelPill.Visibility = Visibility.Collapsed;
        _pulseRing.Visibility = Visibility.Collapsed;
        _pointer.Visibility = Visibility.Collapsed;
        _selfCaptureProbe.Visibility = Visibility.Collapsed;
    }
}

public sealed class OverlayManager : IOverlayPresenter, IDisposable
{
    private readonly List<AnnotationOverlayWindow> _overlays = new();
    private readonly Func<IReadOnlyList<RectD>> _getControlBoundsPx;
    private readonly System.Windows.Threading.Dispatcher _dispatcher;
    private volatile bool _allExcludedFromCapture;
    private volatile bool _disposed;

    public OverlayManager(Func<IReadOnlyList<RectD>> getControlBoundsPx, System.Windows.Threading.Dispatcher? dispatcher = null)
    {
        _getControlBoundsPx = getControlBoundsPx;
        _dispatcher = dispatcher
                      ?? System.Windows.Application.Current?.Dispatcher
                      ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
        RebuildMonitors();
    }

    public bool AllExcludedFromCapture => _allExcludedFromCapture;

    private bool CanDispatch => !_disposed && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished;

    private void DispatchNonBlocking(Action uiAction)
    {
        if (!CanDispatch) return;
        if (_dispatcher.CheckAccess())
        {
            uiAction();
            return;
        }
        try
        {
            _dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, () =>
            {
                if (!CanDispatch) return;
                uiAction();
            });
        }
        catch (InvalidOperationException) when (!CanDispatch) { }
    }

    private void DispatchSyncIfSafe(Action uiAction)
    {
        if (!CanDispatch) return;
        if (_dispatcher.CheckAccess())
        {
            uiAction();
            return;
        }
        try
        {
            var op = _dispatcher.InvokeAsync(() =>
            {
                if (!CanDispatch) return;
                uiAction();
            }, System.Windows.Threading.DispatcherPriority.Send);
            op.Task.Wait(TimeSpan.FromMilliseconds(1500));
        }
        catch (Exception) when (!CanDispatch) { }
    }

    public void RebuildMonitors()
    {
        DispatchSyncIfSafe(() =>
        {
            foreach (var old in _overlays)
            {
                try { old.Close(); } catch { }
            }
            _overlays.Clear();

            foreach (var mon in MonitorHelpers.GetMonitors())
            {
                var w = new AnnotationOverlayWindow(mon);
                w.Show();
                _overlays.Add(w);
            }
            _allExcludedFromCapture = _overlays.Count > 0 && _overlays.All(o => o.ExcludeFromCaptureSucceeded);
        });
    }

    public void ShowHighlight(RectD targetRectPx, string label, bool animatePointer, PointerSpeed speed)
    {
        DispatchNonBlocking(() =>
        {
            foreach (var ov in _overlays)
            {
                if (ov.Monitor.BoundsPx.Intersects(targetRectPx))
                {
                    var localDips = CoordinateTransform.VirtualDesktopPxRectToMonitorLocalDips(targetRectPx, ov.Monitor);
                    ov.ShowTarget(localDips, label, animatePointer, speed, pulse: false);
                }
                else
                {
                    ov.Clear();
                }
            }
        });
    }

    public void PulseTarget(RectD targetRectPx, string label)
    {
        DispatchNonBlocking(() =>
        {
            foreach (var ov in _overlays)
            {
                if (ov.Monitor.BoundsPx.Intersects(targetRectPx))
                {
                    var localDips = CoordinateTransform.VirtualDesktopPxRectToMonitorLocalDips(targetRectPx, ov.Monitor);
                    ov.ShowTarget(localDips, label, animatePointer: true, PointerSpeed.Fast, pulse: true);
                }
            }
        });
    }

    public void ClearAnnotations()
    {
        DispatchNonBlocking(() =>
        {
            foreach (var ov in _overlays) ov.Clear();
        });
    }

    public void SetCaptureExclusionForVisualProof(bool excludeFromCapture)
    {
        DispatchSyncIfSafe(() =>
        {
            foreach (var ov in _overlays)
            {
                nint hwnd = new WindowInteropHelper(ov).Handle;
                MonitorHelpers.SetWindowCaptureAffinity(hwnd, excludeFromCapture);
            }
        });
    }

    public void SetSelfCaptureProbe(bool visible, byte r = 255, byte g = 0, byte b = 255)
    {
        DispatchSyncIfSafe(() =>
        {
            var primary = _overlays.FirstOrDefault(o => o.Monitor.IsPrimary) ?? _overlays.FirstOrDefault();
            if (primary is null) return;
            if (visible) primary.ShowSelfCaptureProbe(r, g, b);
            else primary.HideSelfCaptureProbe();
        });
    }

    /// <summary>
    /// Thread-safe from any background worker thread (never touches DispatcherObject directly).
    /// </summary>
    public IReadOnlyList<RectD> GetOverlayBoundsPx()
    {
        if (_disposed) return Array.Empty<RectD>();
        return _getControlBoundsPx();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
            if (_dispatcher.CheckAccess())
            {
                foreach (var ov in _overlays) { try { ov.Close(); } catch { } }
                _overlays.Clear();
            }
            else
            {
                _dispatcher.BeginInvoke(() =>
                {
                    foreach (var ov in _overlays) { try { ov.Close(); } catch { } }
                    _overlays.Clear();
                });
            }
        }
        catch { /* shutting down */ }
    }
}
