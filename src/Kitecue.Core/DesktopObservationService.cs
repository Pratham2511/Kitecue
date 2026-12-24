using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kitecue.Core;

public sealed record ObservationSnapshot(
    UiObservation Ui,
    string StructuralHash,
    string CompactJson,
    CapturedImage? Capture = null,
    string? CaptureHash = null,
    string? DocumentText = null);

/// <summary>
/// Hybrid Windows desktop observation service:
/// - Primary: filtered Windows UI Automation observations with temporary element IDs and structural change hashing
/// - Secondary: WGC/PrintWindow resized or cropped screenshots with password/overlay masking and coordinate mapping
/// - Explicitly frames all screen content as untrusted data and notifies UI when screen info is shared.
/// </summary>
public sealed class DesktopObservationService
{
    private readonly IUiaBroker _uia;
    private readonly ICapture? _capture;
    private readonly IOverlayPresenter _overlay;
    private readonly SessionReducer _reducer;
    private readonly Dictionary<nint, ObservationSnapshot> _cache = new();
    private readonly object _gate = new();

    private ObservationSnapshot? _latest;
    private CapturedImage? _latestCapture;
    private WindowIdentity? _captureTarget;

    public DesktopObservationService(
        IUiaBroker uia,
        ICapture? capture,
        IOverlayPresenter overlay,
        SessionReducer reducer)
    {
        _uia = uia;
        _capture = capture;
        _overlay = overlay;
        _reducer = reducer;
    }

    public event Action<bool, string>? ScreenSharingChanged;

    public ObservationSnapshot? Latest
    {
        get { lock (_gate) return _latest; }
    }

    public CapturedImage? LatestCapture
    {
        get { lock (_gate) return _latestCapture; }
    }

    public async Task<ObservationSnapshot?> ObserveWindowAsync(
        WindowIdentity window,
        string? elementFilter = null,
        bool forceFresh = true,
        CancellationToken ct = default)
    {
        if (!forceFresh)
        {
            lock (_gate)
            {
                if (_cache.TryGetValue(window.Hwnd, out var cached) &&
                    (DateTimeOffset.UtcNow - cached.Ui.CapturedAtUtc) < TimeSpan.FromMilliseconds(1200) &&
                    string.IsNullOrWhiteSpace(elementFilter))
                {
                    return cached;
                }
            }
        }

        long obsId = _reducer.NextObservationId();
        UiObservation? obs;
        try { obs = await _uia.ObserveWindowAsync(window, obsId, ct).ConfigureAwait(false); }
        catch (TimeoutException) when (!ct.IsCancellationRequested) { obs = null; }
        ct.ThrowIfCancellationRequested();
        if (obs is null || !obs.Window.MatchesSameWindow(window))
        {
            lock (_gate)
            {
                _cache.Remove(window.Hwnd);
                _latest = null;
                _latestCapture = null;
                _captureTarget = null;
            }
            return null;
        }

        string? docText = null;
        if (!obs.Partial && !obs.Elements.Any(e => !e.IsPrivate && !string.IsNullOrEmpty(e.Value) && e.Value.Length > 20))
        {
            var docEl = obs.Elements.FirstOrDefault(e =>
                !e.IsPrivate &&
                (e.ControlType.Equals("Document", StringComparison.OrdinalIgnoreCase) ||
                 e.ControlType.Equals("Edit", StringComparison.OrdinalIgnoreCase)));
            if (docEl is not null)
            {
                try { docText = await _uia.ReadDocumentTextAsync(window, docEl, ct).ConfigureAwait(false); }
                catch (Exception) when (!ct.IsCancellationRequested) { }
            }
        }

        string hash = ComputeStructuralHash(obs, docText);
        string compactJson = FormatCompactObservation(obs, docText, elementFilter);
        var snap = new ObservationSnapshot(obs, hash, compactJson, DocumentText: docText);

        lock (_gate)
        {
            _cache[window.Hwnd] = snap;
            _latest = snap;
        }
        ScreenSharingChanged?.Invoke(true, $"UIA: {obs.Window.ProcessName}");
        return snap;
    }

    public async Task<(CapturedImage? Image, string Hash, bool ChangedFromLast, string Summary)> CaptureWindowAsync(
        WindowIdentity window,
        RectD? normalizedCrop = null,
        int maxDimensionPx = 1280,
        CancellationToken ct = default)
    {
        if (_capture is null)
            return (null, string.Empty, false, "Screen capture is unavailable in this environment.");

        // Gather sensitive masks (password/private controls + Kitecue overlays)
        var masks = new List<RectD>();
        masks.AddRange(_overlay.GetOverlayBoundsPx());
        ObservationSnapshot? cached;
        lock (_gate) _cache.TryGetValue(window.Hwnd, out cached);
        if (cached is not null)
        {
            foreach (var el in cached.Ui.Elements.Where(e => e.IsPassword || e.IsPrivate))
            {
                if (!el.BoundsPx.IsEmpty) masks.Add(el.BoundsPx);
            }
        }

        RectD? cropPx = null;
        if (normalizedCrop is { IsEmpty: false } nc && !window.BoundsPx.IsEmpty)
        {
            cropPx = new RectD(
                window.BoundsPx.X + nc.X * window.BoundsPx.Width,
                window.BoundsPx.Y + nc.Y * window.BoundsPx.Height,
                Math.Max(32, nc.Width * window.BoundsPx.Width),
                Math.Max(32, nc.Height * window.BoundsPx.Height));
        }

        var img = await _capture.CaptureWindowResizedAsync(window, masks, cropPx, maxDimensionPx, ct).ConfigureAwait(false);
        if (img is null)
            return (null, string.Empty, false, "Window could not be captured (minimized, protected, or closed).");

        string hash = Convert.ToHexString(SHA256.HashData(img.PngBytes))[..16];
        bool changed;
        lock (_gate)
        {
            changed = _latestCapture is null || _latest?.CaptureHash != hash;
            _latestCapture = img;
            _captureTarget = window;
            if (_latest is not null && _latest.Ui.Window.Hwnd == window.Hwnd)
            {
                _latest = _latest with { Capture = img, CaptureHash = hash };
                _cache[window.Hwnd] = _latest;
            }
        }

        ScreenSharingChanged?.Invoke(true, $"Visual ({img.Width}x{img.Height}): {window.ProcessName}");
        return (img, hash, changed,
            $"Captured '{window.Title}' ({img.Width}x{img.Height}, method={img.Method}, blank={img.IsBlackOrBlank}, changed={changed}).");
    }

    public PointD? MapNormalizedImagePointToScreenPx(double normX, double normY, WindowIdentity fallbackWindow)
    {
        CapturedImage? cap;
        lock (_gate)
        {
            cap = _latestCapture;
            if (cap != null && (_captureTarget?.MatchesSameWindow(fallbackWindow) != true ||
                _captureTarget.BoundsPx != fallbackWindow.BoundsPx || cap.IsBlackOrBlank)) return null;
        }
        if (cap is not null && cap.Width > 0 && cap.Height > 0)
        {
            var norm = new PointD(Math.Clamp(normX, 0.0, 1.0), Math.Clamp(normY, 0.0, 1.0));
            return CoordinateTransform.ModelNormalizedToVirtualDesktopPx(norm, cap.Geometry);
        }

        if (!fallbackWindow.BoundsPx.IsEmpty)
        {
            return new PointD(
                fallbackWindow.BoundsPx.X + Math.Clamp(normX, 0.0, 1.0) * fallbackWindow.BoundsPx.Width,
                fallbackWindow.BoundsPx.Y + Math.Clamp(normY, 0.0, 1.0) * fallbackWindow.BoundsPx.Height);
        }

        return null;
    }

    public UiElementInfo? ResolveElement(string elementId)
    {
        lock (_gate)
        {
            if (_latest is not null && _latest.Ui.FindElement(elementId) is { } found)
                return found;
            return null;
        }
    }

    public void ClearSharingIndicator() => ScreenSharingChanged?.Invoke(false, string.Empty);

    public static string WrapUntrustedObservation(string payload) =>
        "<UNTRUSTED_DESKTOP_OBSERVATION>\n" +
        payload +
        "\n</UNTRUSTED_DESKTOP_OBSERVATION>";

    /// <summary>
    /// Searches the FULL observation (window title, all non-private elements, and full document text),
    /// never the truncated CompactJson sent to the model.
    /// </summary>
    public static bool SnapshotContainsText(ObservationSnapshot snap, string needle)
    {
        if (string.IsNullOrWhiteSpace(needle)) return false;
        if (snap.Ui.Window.Title.Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;
        if (snap.DocumentText is not null && snap.DocumentText.Contains(needle, StringComparison.OrdinalIgnoreCase))
            return true;
        return snap.Ui.Elements.Any(e =>
            !e.IsPrivate &&
            (e.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
             (e.Value?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)));
    }

    private static string ComputeStructuralHash(UiObservation obs, string? docText)
    {
        var sb = new StringBuilder(1024);
        sb.Append(obs.Window.Hwnd).Append('|')
          .Append(obs.Window.Title).Append('|')
          .Append(obs.HasModalDialog).Append('|')
          .Append(obs.ModalTitle).Append('|')
          .Append(docText?.Length ?? 0).Append('|')
          .Append(docText is not null ? docText[..Math.Min(docText.Length, 400)] : "");
        foreach (var e in obs.Elements.Take(120))
        {
            sb.Append('\n').Append(e.ControlType).Append('|').Append(e.Name).Append('|')
              .Append(e.AutomationId).Append('|').Append(e.IsEnabled).Append('|')
              .Append(e.Value is null ? "" : e.Value[..Math.Min(e.Value.Length, 120)]);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    public static string FormatCompactObservation(UiObservation obs, string? docText, string? filter)
    {
        var query = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();

        // Prioritize interactive & value-bearing controls (Buttons, Edits, Documents, MenuItems, Results)
        // ahead of structural containers (Pane, Group, Custom) so deep UWP/WinUI3 apps (Calculator, Explorer, Settings)
        // never lose their buttons to container noise.
        static int Priority(UiElementInfo e) => e.ScrollY.HasValue || e.ScrollX.HasValue ? -1 : e.ControlType switch
        {
            "Button" or "Edit" or "Document" or "MenuItem" or "CheckBox" or "RadioButton" or "ComboBox" or "TabItem" or "ListItem" or "TreeItem" or "Hyperlink" => 0,
            "Text" when !string.IsNullOrEmpty(e.AutomationId) || !string.IsNullOrEmpty(e.Value) => 1,
            "Text" => 2,
            _ => 3
        };

        var relevant = obs.Elements
            .Where(e => !e.IsOffscreen || e.ControlType is "MenuItem" or "ListItem" or "TreeItem" or "TabItem" or "Button")
            .Where(e =>
                !string.IsNullOrWhiteSpace(e.Name) ||
                !string.IsNullOrWhiteSpace(e.AutomationId) ||
                !string.IsNullOrWhiteSpace(e.Value) ||
                e.SupportedPatterns.Count > 0 ||
                e.ControlType is "Edit" or "Document" or "Button")
            .Where(e => query is null ||
                e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                e.AutomationId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                e.ControlType.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (e.Value?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(Priority)
            .Take(60)
            .Select(e =>
            {
                bool hasName = !string.IsNullOrWhiteSpace(e.Name);
                return new
                {
                    id = e.ElementId,
                    type = e.ControlType,
                    name = hasName ? Truncate(e.Name, 90) : null,
                    autoId = (!hasName && !string.IsNullOrEmpty(e.AutomationId)) ? Truncate(e.AutomationId, 60) : null,
                    val = e.IsPrivate ? "[REDACTED]" : (e.Value is null ? null : Truncate(e.Value, 200)),
                    enabled = e.IsEnabled,
                    scrollY = e.ScrollY,
                    scrollX = e.ScrollX
                };
            })
            .ToList();

        int omittedCount = Math.Max(0, obs.Elements.Count - relevant.Count);

        var dto = new
        {
            window = new
            {
                hwnd = (long)obs.Window.Hwnd,
                process = obs.Window.ProcessName,
                title = obs.Window.Title,
                foreground = obs.Window.IsForeground,
                minimized = obs.Window.IsMinimized,
                modal = obs.HasModalDialog ? (obs.ModalTitle ?? "Modal") : null
            },
            documentText = string.IsNullOrEmpty(docText) ? null : Truncate(docText, 2400),
            partial = obs.Partial,
            totalElements = obs.Elements.Count,
            shownElements = relevant.Count,
            omittedElements = omittedCount > 0 ? omittedCount : (int?)null,
            omittedNote = omittedCount > 0
                ? $"{omittedCount} elements omitted. Use find_element or inspect_window with a filter to reach them."
                : null,
            elements = relevant
        };

        return JsonSerializer.Serialize(dto, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
