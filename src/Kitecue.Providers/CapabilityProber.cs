using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kitecue.Core;

namespace Kitecue.Providers;

/// <summary>
/// Live & contract-testable capability probes matching section 5 of BUILD-PROMPT.md:
/// - Chat: random nonce echo
/// - Planner: strict schema tool call with nonce + tool result round-trip + completion
/// - Vision: randomized target square PNG -> bounding box score
/// </summary>
public static class CapabilityProber
{
    public static async Task<CapabilityProbeResult> RunProbeAsync(
        IModelProvider provider,
        string modelId,
        ModelRole role,
        IClock clock,
        CancellationToken cancellationToken,
        string? routeOverride = null)
    {
        var start = clock.MonotonicNow;
        string nonce = "KC-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4));

        return role switch
        {
            ModelRole.Chat => await ProbeChatAsync(provider, modelId, nonce, start, clock, routeOverride, cancellationToken).ConfigureAwait(false),
            ModelRole.Planner => await ProbePlannerAsync(provider, modelId, nonce, start, clock, routeOverride, cancellationToken).ConfigureAwait(false),
            ModelRole.Vision => await ProbeVisionAsync(provider, modelId, start, clock, routeOverride, cancellationToken).ConfigureAwait(false),
            _ => new CapabilityProbeResult(role, CapabilityStatus.Unknown, $"Automated probe not applicable for role '{role}'.", 0)
        };
    }

    private static async Task<CapabilityProbeResult> ProbeChatAsync(
        IModelProvider provider, string modelId, string nonce, TimeSpan start, IClock clock, string? routeOverride, CancellationToken ct)
    {
        var req = new ProviderTurnRequest(
            modelId,
            "Reply with ONLY the exact token provided by the user.",
            [new ProviderMessage("user", nonce)],
            RouteOverride: routeOverride,
            MaxTokens: 64);

        var sb = new StringBuilder();
        string? effModel = null, effRoute = null, errMsg = null;
        await foreach (var ev in provider.StreamTurnAsync(req, ct).ConfigureAwait(false))
        {
            if (ev.EffectiveModel is not null) effModel = ev.EffectiveModel;
            if (ev.EffectiveRoute is not null) effRoute = ev.EffectiveRoute;
            if (ev.Kind == "text" && ev.TextDelta is not null) sb.Append(ev.TextDelta);
            if (ev.Kind == "error") errMsg = $"{ev.ErrorCode}: {ev.ErrorMessage}";
        }

        double ms = (clock.MonotonicNow - start).TotalMilliseconds;
        if (errMsg is not null)
            return new CapabilityProbeResult(ModelRole.Chat, CapabilityStatus.Unavailable, errMsg, ms, effModel, effRoute);

        bool matched = sb.ToString().Contains(nonce, StringComparison.Ordinal);
        return matched
            ? new CapabilityProbeResult(ModelRole.Chat, CapabilityStatus.VerifiedForRole, $"Echoed nonce {nonce}.", ms, effModel, effRoute)
            : new CapabilityProbeResult(ModelRole.Chat, CapabilityStatus.Unavailable, $"Expected nonce '{nonce}', got '{sb}'.", ms, effModel, effRoute);
    }

    private static async Task<CapabilityProbeResult> ProbePlannerAsync(
        IModelProvider provider, string modelId, string nonce, TimeSpan start, IClock clock, string? routeOverride, CancellationToken ct)
    {
        var toolSchema = """{"type":"object","properties":{"nonce":{"type":"string"}},"required":["nonce"],"additionalProperties":false}""";
        var tool = new ProviderToolDefinition("kitecue_probe_ack", "Echo the challenge nonce to prove tool calling works.", toolSchema);

        var req = new ProviderTurnRequest(
            modelId,
            PlannerPrompts.SystemInstruction,
            [new ProviderMessage("user", $"Call kitecue_probe_ack with nonce='{nonce}' and then say DONE.")],
            Tools: [tool],
            RouteOverride: routeOverride,
            MaxTokens: 200);

        string? callId = null, callArgs = null, effModel = null, effRoute = null, errMsg = null;
        await foreach (var ev in provider.StreamTurnAsync(req, ct).ConfigureAwait(false))
        {
            if (ev.EffectiveModel is not null) effModel = ev.EffectiveModel;
            if (ev.EffectiveRoute is not null) effRoute = ev.EffectiveRoute;
            if (ev.Kind == "tool_call" && ev.ToolName == "kitecue_probe_ack")
            {
                callId = ev.ToolCallId;
                callArgs = ev.ToolArgumentsJson;
            }
            if (ev.Kind == "error") errMsg = $"{ev.ErrorCode}: {ev.ErrorMessage}";
        }

        double ms = (clock.MonotonicNow - start).TotalMilliseconds;
        if (errMsg is not null)
            return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.Unavailable, errMsg, ms, effModel, effRoute);

        if (callArgs is null || callId is null)
            return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.Unavailable, "Model did not invoke kitecue_probe_ack tool.", ms, effModel, effRoute);

        try
        {
            using var doc = JsonDocument.Parse(callArgs);
            if (doc.RootElement.EnumerateObject().Any(p => p.Name != "nonce"))
                return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.Unavailable, "Tool call violated additionalProperties:false.", ms, effModel, effRoute);
            string? got = doc.RootElement.TryGetProperty("nonce", out var nEl) ? nEl.GetString() : null;
            if (got != nonce)
                return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.Unavailable, $"Tool nonce mismatch: expected {nonce}, got {got}.", ms, effModel, effRoute);
        }
        catch (JsonException ex)
        {
            return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.Unavailable, $"Malformed tool args: {ex.Message}", ms, effModel, effRoute);
        }

        // Turn 2: verify multi-turn tool result round-trip (proves the model can read tool results and continue)
        string confirmNonce = "OK-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
        var req2 = new ProviderTurnRequest(
            modelId,
            PlannerPrompts.SystemInstruction,
            [
                new ProviderMessage("user", $"Call kitecue_probe_ack with nonce='{nonce}' and then repeat the confirmation token returned by the tool."),
                new ProviderMessage("assistant", "", ToolCalls: [new ProviderToolCallItem(callId, "kitecue_probe_ack", callArgs)]),
                new ProviderMessage("tool", JsonSerializer.Serialize(new { acknowledged = true, confirm = confirmNonce }), ToolCallId: callId, ToolName: "kitecue_probe_ack")
            ],
            Tools: [tool],
            RouteOverride: routeOverride,
            MaxTokens: 120);

        var sb2 = new StringBuilder();
        string? errMsg2 = null;
        await foreach (var ev in provider.StreamTurnAsync(req2, ct).ConfigureAwait(false))
        {
            if (ev.EffectiveModel is not null) effModel = ev.EffectiveModel;
            if (ev.EffectiveRoute is not null) effRoute = ev.EffectiveRoute;
            if (ev.Kind == "text" && ev.TextDelta is not null) sb2.Append(ev.TextDelta);
            if (ev.Kind == "error") errMsg2 = $"{ev.ErrorCode}: {ev.ErrorMessage}";
        }

        ms = (clock.MonotonicNow - start).TotalMilliseconds;
        if (errMsg2 is not null)
            return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.Unavailable, $"Tool result round-trip failed: {errMsg2}", ms, effModel, effRoute);

        if (!sb2.ToString().Contains(confirmNonce, StringComparison.Ordinal))
            return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.Unavailable, $"Tool result confirmation mismatch (expected '{confirmNonce}', got '{sb2}').", ms, effModel, effRoute);

        return new CapabilityProbeResult(ModelRole.Planner, CapabilityStatus.VerifiedForRole, $"Verified strict tool call and multi-turn tool result ({nonce} -> {confirmNonce}).", ms, effModel, effRoute);
    }

    private static async Task<CapabilityProbeResult> ProbeVisionAsync(
        IModelProvider provider, string modelId, TimeSpan start, IClock clock, string? routeOverride, CancellationToken ct)
    {
        // Generate minimal deterministic 160x120 PNG using uncompressed DEFLATE (no GDI dependency in Core/Providers!)
        int gx = Random.Shared.Next(20, 100);
        int gy = Random.Shared.Next(20, 60);
        int gw = 36, gh = 36;
        byte[] png = CreateMinimalTargetPng(160, 120, gx, gy, gw, gh);
        var expectedBox = new RectD(gx / 160.0, gy / 120.0, gw / 160.0, gh / 120.0);

        var req = new ProviderTurnRequest(
            modelId,
            "Locate the bright mint square. Reply ONLY JSON: {\"x1\":0.0,\"y1\":0.0,\"x2\":0.0,\"y2\":0.0} normalized 0..1.",
            [new ProviderMessage("user", "Where is the mint square?", ImagePngBytes: png)],
            RouteOverride: routeOverride,
            MaxTokens: 120);

        var sb = new StringBuilder();
        string? effModel = null, effRoute = null, errMsg = null;
        await foreach (var ev in provider.StreamTurnAsync(req, ct).ConfigureAwait(false))
        {
            if (ev.EffectiveModel is not null) effModel = ev.EffectiveModel;
            if (ev.EffectiveRoute is not null) effRoute = ev.EffectiveRoute;
            if (ev.Kind == "text" && ev.TextDelta is not null) sb.Append(ev.TextDelta);
            if (ev.Kind == "error") errMsg = $"{ev.ErrorCode}: {ev.ErrorMessage}";
        }

        double ms = (clock.MonotonicNow - start).TotalMilliseconds;
        if (errMsg is not null)
            return new CapabilityProbeResult(ModelRole.Vision, CapabilityStatus.Unavailable, errMsg, ms, effModel, effRoute);

        string text = sb.ToString();
        int sIdx = text.IndexOf('{');
        int eIdx = text.LastIndexOf('}');
        if (sIdx < 0 || eIdx <= sIdx)
            return new CapabilityProbeResult(ModelRole.Vision, CapabilityStatus.Unavailable, $"Vision response lacked JSON bbox: {text}", ms, effModel, effRoute);

        try
        {
            using var doc = JsonDocument.Parse(text[sIdx..(eIdx + 1)]);
            double x1 = doc.RootElement.GetProperty("x1").GetDouble();
            double y1 = doc.RootElement.GetProperty("y1").GetDouble();
            double x2 = doc.RootElement.GetProperty("x2").GetDouble();
            double y2 = doc.RootElement.GetProperty("y2").GetDouble();
            var pred = new RectD(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
            double iou = pred.IoU(expectedBox);
            bool centerIn = expectedBox.Contains(pred.Center);
            return (iou >= 0.35 || centerIn)
                ? new CapabilityProbeResult(ModelRole.Vision, CapabilityStatus.VerifiedForRole, $"Located target (IoU={iou:0.00}, centerIn={centerIn}).", ms, effModel, effRoute)
                : new CapabilityProbeResult(ModelRole.Vision, CapabilityStatus.Unavailable, $"Missed target (IoU={iou:0.00}).", ms, effModel, effRoute);
        }
        catch (Exception ex)
        {
            return new CapabilityProbeResult(ModelRole.Vision, CapabilityStatus.Unavailable, $"Invalid bbox JSON: {ex.Message}", ms, effModel, effRoute);
        }
    }

    public static byte[] CreateMinimalTargetPng(int width, int height, int tx, int ty, int tw, int th)
    {
        byte[] raw = new byte[height * (1 + width * 3)];
        for (int y = 0; y < height; y++)
        {
            int row = y * (1 + width * 3);
            raw[row] = 0; // filter None
            for (int x = 0; x < width; x++)
            {
                bool inside = x >= tx && x < tx + tw && y >= ty && y < ty + th;
                int p = row + 1 + x * 3;
                raw[p] = inside ? (byte)0x45 : (byte)0x10;
                raw[p + 1] = inside ? (byte)0xDD : (byte)0x17;
                raw[p + 2] = inside ? (byte)0xBD : (byte)0x2A;
            }
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(ms, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 2, 0, 0, 0
        ]);

        using (var zms = new MemoryStream())
        {
            using (var zlib = new System.IO.Compression.ZLibStream(zms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            WriteChunk(ms, "IDAT", zms.ToArray());
        }
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        byte[] len = [(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length];
        byte[] tb = Encoding.ASCII.GetBytes(type);
        s.Write(len);
        s.Write(tb);
        s.Write(data);
        uint crc = Crc32(tb, data);
        s.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte x in a) crc = UpdateCrc(crc, x);
        foreach (byte x in b) crc = UpdateCrc(crc, x);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }
}
