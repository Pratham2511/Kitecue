using System.Text.Json;

namespace Kitecue.Core;

public enum ActionOp
{
    Inspect,
    Locate,
    Point,
    Highlight,
    Clear,
    Focus,
    OpenInstalledApp,
    Invoke,
    SetValue,
    Select,
    Scroll,
    Hotkey,
    Click,
    Drag,
    TypeText,
    WaitFor,
    MediaAnalyze,
    ProposeEdit,
    ApplyDraft,
    OpenDraft,
    Verify,
    Undo,
    RequestExport
}

public sealed record ActionPreconditions(
    bool Enabled = true,
    string Modal = "none");

public sealed record ActionExpectation(
    string Kind,
    string? Target = null,
    string? ExpectedValue = null);

public sealed record ActionRecord(
    string TaskId,
    long Revision,
    long ObservationId,
    string ActionId,
    ActionOp Op,
    string WindowKey,
    string? TargetElementId,
    string? TextArgument,
    PointD? PointPx,
    ActionPreconditions Preconditions,
    ActionExpectation Expectation,
    bool RequiresConfirmation = false);

public sealed record ActionValidationResult(bool IsValid, string? Error, ActionRecord? Record = null);

public static class ActionSchemaValidator
{
    private static readonly HashSet<string> AllowedTopLevelKeys = new(StringComparer.Ordinal)
    {
        "task", "revision", "observation", "actionId", "op", "window",
        "target", "text", "point", "pre", "expect"
    };

    private static readonly HashSet<string> AllowedPreKeys = new(StringComparer.Ordinal)
    {
        "enabled", "modal"
    };

    private static readonly HashSet<string> AllowedExpectKeys = new(StringComparer.Ordinal)
    {
        "kind", "target", "expectedValue"
    };

    private static readonly Dictionary<string, ActionOp> OpMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["inspect"] = ActionOp.Inspect,
        ["locate"] = ActionOp.Locate,
        ["point"] = ActionOp.Point,
        ["highlight"] = ActionOp.Highlight,
        ["clear"] = ActionOp.Clear,
        ["focus"] = ActionOp.Focus,
        ["open_installed_app"] = ActionOp.OpenInstalledApp,
        ["invoke"] = ActionOp.Invoke,
        ["set_value"] = ActionOp.SetValue,
        ["select"] = ActionOp.Select,
        ["scroll"] = ActionOp.Scroll,
        ["hotkey"] = ActionOp.Hotkey,
        ["click"] = ActionOp.Click,
        ["drag"] = ActionOp.Drag,
        ["type_text"] = ActionOp.TypeText,
        ["wait_for"] = ActionOp.WaitFor,
        ["media_analyze"] = ActionOp.MediaAnalyze,
        ["propose_edit"] = ActionOp.ProposeEdit,
        ["apply_draft"] = ActionOp.ApplyDraft,
        ["open_draft"] = ActionOp.OpenDraft,
        ["verify"] = ActionOp.Verify,
        ["undo"] = ActionOp.Undo,
        ["request_export"] = ActionOp.RequestExport
    };

    /// <summary>
    /// Strict validator rejecting unknown properties (additionalProperties: false)
    /// and enforcing host-supplied task/revision/observation integrity.
    /// </summary>
    public static ActionValidationResult ValidateJson(
        string json,
        string expectedTaskId,
        long expectedRevision,
        long expectedObservationId)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new(false, "Empty action JSON.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return new(false, $"Malformed JSON: {ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new(false, "Action payload must be a JSON object.");

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!AllowedTopLevelKeys.Contains(prop.Name))
                    return new(false, $"Unexpected property '{prop.Name}' (additionalProperties rejected).");
            }

            if (!TryGetRequiredString(doc.RootElement, "op", out var opStr) || !OpMap.TryGetValue(opStr, out var op))
                return new(false, "Missing or unsupported 'op'.");

            string taskId = TryGetOptionalString(doc.RootElement, "task") ?? expectedTaskId;
            if (!string.Equals(taskId, expectedTaskId, StringComparison.Ordinal))
                return new(false, $"Stale or mismatched task '{taskId}' (expected '{expectedTaskId}').");

            long revision = expectedRevision;
            if (doc.RootElement.TryGetProperty("revision", out var revEl))
            {
                if (revEl.ValueKind != JsonValueKind.Number || !revEl.TryGetInt64(out revision))
                    return new(false, "Invalid 'revision' integer.");
                if (revision != expectedRevision)
                    return new(false, $"Stale revision {revision} (expected {expectedRevision}).");
            }

            long obsId = expectedObservationId;
            if (doc.RootElement.TryGetProperty("observation", out var obsEl))
            {
                if (obsEl.ValueKind != JsonValueKind.Number || !obsEl.TryGetInt64(out obsId))
                    return new(false, "Invalid 'observation' integer.");
                if (obsId != expectedObservationId)
                    return new(false, $"Stale observation {obsId} (expected {expectedObservationId}).");
            }

            string actionId = TryGetOptionalString(doc.RootElement, "actionId") ?? $"a-{expectedObservationId}";
            string windowKey = TryGetOptionalString(doc.RootElement, "window") ?? "active";
            string? target = TryGetOptionalString(doc.RootElement, "target");
            string? text = TryGetOptionalString(doc.RootElement, "text");

            PointD? pt = null;
            if (doc.RootElement.TryGetProperty("point", out var ptEl) && ptEl.ValueKind != JsonValueKind.Null)
            {
                if (ptEl.ValueKind != JsonValueKind.Object)
                    return new(false, "'point' must be an object with x and y.");
                foreach (var pp in ptEl.EnumerateObject())
                {
                    if (pp.Name is not ("x" or "y"))
                        return new(false, $"Unexpected property 'point.{pp.Name}'.");
                }
                if (!ptEl.TryGetProperty("x", out var xEl) || !ptEl.TryGetProperty("y", out var yEl)
                    || !xEl.TryGetDouble(out var px) || !yEl.TryGetDouble(out var py))
                    return new(false, "'point' requires numeric x and y.");
                pt = new PointD(px, py);
            }

            var pre = new ActionPreconditions();
            if (doc.RootElement.TryGetProperty("pre", out var preEl) && preEl.ValueKind != JsonValueKind.Null)
            {
                if (preEl.ValueKind != JsonValueKind.Object)
                    return new(false, "'pre' must be an object.");
                foreach (var pp in preEl.EnumerateObject())
                {
                    if (!AllowedPreKeys.Contains(pp.Name))
                        return new(false, $"Unexpected property 'pre.{pp.Name}'.");
                }
                bool enabled = !preEl.TryGetProperty("enabled", out var enEl) || enEl.GetBoolean();
                string modal = TryGetOptionalString(preEl, "modal") ?? "none";
                pre = new ActionPreconditions(enabled, modal);
            }

            var expect = new ActionExpectation("observed");
            if (doc.RootElement.TryGetProperty("expect", out var expEl) && expEl.ValueKind != JsonValueKind.Null)
            {
                if (expEl.ValueKind != JsonValueKind.Object)
                    return new(false, "'expect' must be an object.");
                foreach (var ep in expEl.EnumerateObject())
                {
                    if (!AllowedExpectKeys.Contains(ep.Name))
                        return new(false, $"Unexpected property 'expect.{ep.Name}'.");
                }
                string kind = TryGetOptionalString(expEl, "kind") ?? "observed";
                expect = new ActionExpectation(
                    kind,
                    TryGetOptionalString(expEl, "target"),
                    TryGetOptionalString(expEl, "expectedValue"));
            }

            if (op is ActionOp.Invoke or ActionOp.SetValue or ActionOp.Select or ActionOp.Point or ActionOp.Highlight
                && string.IsNullOrWhiteSpace(target) && pt is null)
            {
                return new(false, $"Operation '{op}' requires a target or point.");
            }

            if (op is ActionOp.SetValue or ActionOp.TypeText && text is null)
            {
                return new(false, $"Operation '{op}' requires 'text'.");
            }

            var record = new ActionRecord(
                taskId,
                revision,
                obsId,
                actionId,
                op,
                windowKey,
                target,
                text,
                pt,
                pre,
                expect,
                RequiresConfirmation: op == ActionOp.RequestExport);

            return new(true, null, record);
        }
    }

    private static bool TryGetRequiredString(JsonElement obj, string name, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            return false;
        var s = el.GetString();
        if (string.IsNullOrWhiteSpace(s)) return false;
        value = s;
        return true;
    }

    private static string? TryGetOptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;
        return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }
}
