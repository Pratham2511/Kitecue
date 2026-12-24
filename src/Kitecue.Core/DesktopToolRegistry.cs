using System.Text.Json;

namespace Kitecue.Core;

public sealed record DesktopToolSpec(
    string Name,
    string Description,
    string ParametersJsonSchema,
    bool IsReadOnly,
    bool AllowedInShowMode,
    bool RequiresVision = false,
    bool AllowedInAskMode = false);

public sealed record ToolValidationResult(bool IsValid, string? Error);

/// <summary>
/// Strict typed registry of desktop control tools offered to compatible AI models.
/// Never exposes arbitrary shell execution; enforces additionalProperties:false schemas.
/// </summary>
public static class DesktopToolRegistry
{
    public static readonly IReadOnlyList<DesktopToolSpec> AllSpecs =
    [
        new("list_windows",
            "List visible top-level Windows applications with hwnd, processName, title, and foreground status.",
            """{"type":"object","properties":{},"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("get_active_window",
            "Get the currently active foreground window identity.",
            """{"type":"object","properties":{},"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("inspect_window",
            "Inspect a window's UI Automation accessibility tree, returning interactive elements with temporary IDs (e1..eN), values, text content, bounds, and modal status.",
            """{"type":"object","properties":{"window_title":{"type":"string","description":"Optional partial title or process name. Omit for active window."},"filter":{"type":"string","description":"Optional keyword filter to narrow returned elements."}},"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("capture_window",
            "Capture a resized screenshot of the active or specified window (with private fields masked) for visual inspection. Optional normalized crop [0..1].",
            """{"type":"object","properties":{"window_title":{"type":"string"},"crop_x":{"type":"number"},"crop_y":{"type":"number"},"crop_w":{"type":"number"},"crop_h":{"type":"number"}},"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true, RequiresVision: true),

        new("find_element",
            "Search the active or specified window's controls by text, name, automationId, or controlType.",
            """{"type":"object","properties":{"query":{"type":"string"},"control_type":{"type":"string"},"window_title":{"type":"string"}},"required":["query"],"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("open_application",
            "Focus an existing window or launch a registered Windows application (e.g. Notepad, Calculator, File Explorer, Edge). Optional local folder_path for File Explorer or scratch_file for Notepad.",
            """{"type":"object","properties":{"app_name":{"type":"string"},"folder_path":{"type":"string"},"new_document":{"type":"boolean"}},"required":["app_name"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: true),

        new("browser_search",
            "Search the web in the user's default browser using an encoded query (max 200 characters). Search only when you do not know the answer or the information is current. Never put screen content in a query unless the user asked for that.",
            """{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":200}},"required":["query"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false, AllowedInAskMode: true),

        new("open_url",
            "Open an absolute http:// or https:// URL in the user's default browser.",
            """{"type":"object","properties":{"url":{"type":"string","minLength":1,"maxLength":2048}},"required":["url"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("focus_window",
            "Bring an open window to the foreground by partial title, process name, or hwnd.",
            """{"type":"object","properties":{"window_title":{"type":"string"},"hwnd":{"type":"integer"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: true),

        new("minimize_window",
            "Minimize the active or specified window.",
            """{"type":"object","properties":{"window_title":{"type":"string"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("maximize_window",
            "Maximize the active or specified window.",
            """{"type":"object","properties":{"window_title":{"type":"string"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("restore_window",
            "Restore a minimized or maximized window.",
            """{"type":"object","properties":{"window_title":{"type":"string"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("close_window",
            "Close the active or specified window. Requires user confirmation if unsaved changes are indicated.",
            """{"type":"object","properties":{"window_title":{"type":"string"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("point_to_element",
            "Visually glide Kitecue's pointer and highlight an element by element_id WITHOUT clicking or activating it.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"label":{"type":"string"}},"required":["element_id"],"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("highlight_element",
            "Highlight an element or normalized region on screen WITHOUT activating it.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"norm_x":{"type":"number"},"norm_y":{"type":"number"},"norm_w":{"type":"number"},"norm_h":{"type":"number"},"label":{"type":"string"}},"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("click_element",
            "Click or invoke an element by verified element_id (preferred) or verified normalized image coordinates (norm_x, norm_y in 0..1) from the latest capture_window.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"norm_x":{"type":"number"},"norm_y":{"type":"number"},"description":{"type":"string"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("double_click",
            "Double-click an element by verified element_id or normalized image coordinates.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"norm_x":{"type":"number"},"norm_y":{"type":"number"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("right_click",
            "Right-click an element by verified element_id or normalized image coordinates to open a context menu.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"norm_x":{"type":"number"},"norm_y":{"type":"number"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("place_note",
            "Place a persistent click-through text note on screen. X and Y are relative positions on the monitor from 0 to 1. Size is 14–64. Use clear=true to dismiss it. Use only when the user requests a visible note or annotation.",
            """{"type":"object","properties":{"text":{"type":"string"},"x":{"type":"number"},"y":{"type":"number"},"size":{"type":"integer"},"clear":{"type":"boolean"}},"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("draw_chart",
            "Create or replace a real graphical figure in a floating window. Provide the full chart data. For a star, labels[0] is the hub. For flow, labels are ordered steps. Network links are zero-based index pairs. For custom diagrams set directed=true and assign layout cell indices (4 columns by 4 rows, 0..15 row-major, one distinct cell per label). Numbers correspond to labels for bar, line, donut and pie. Mark invented example data sample=true only when an example is requested.",
            """{"type":"object","properties":{"kind":{"type":"string","enum":["pie","donut","bar","line","star","network","flow"]},"title":{"type":"string","maxLength":80},"labels":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":12},"values":{"type":"array","items":{"type":"number"}},"unit":{"type":"string"},"links":{"type":"array","items":{"type":"object","properties":{"from":{"type":"integer"},"to":{"type":"integer"}},"required":["from","to"],"additionalProperties":false}},"layout":{"type":"array","items":{"type":"integer"}},"directed":{"type":"boolean"},"sample":{"type":"boolean"},"complete":{"type":"boolean","description":"True only if displaying this chart finishes the entire task. Otherwise keep working."},"caption":{"type":"string","description":"Optional user-facing explanation."}},"required":["kind","title","labels"],"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("edit_timeline",
            "Make one new editable Kdenlive draft from the attached saved project. Combine all requested operations in one ordered array. Use seconds on the timeline after previous operations. Trim KEEPS [start,end). Title overlays text. Card covers the frame. Recolor matches existing title text. Use #RRGGBB colors. Never renders or overwrites.",
            """{"type":"object","properties":{"operations":{"type":"array","minItems":1,"maxItems":24,"items":{"type":"object","properties":{"op":{"type":"string","enum":["trim","title","card","recolor"]},"start":{"type":"number"},"end":{"type":"number"},"text":{"type":"string"},"color":{"type":"string"},"background":{"type":"string"},"font":{"type":"string"},"size":{"type":"integer"}},"required":["op"],"additionalProperties":false}}},"required":["operations"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("trim_video",
            "Trim a video file accurately with FFmpeg and write a new non-overwriting MP4 next to the source. Accepts a full path or filename (searched in Videos, Downloads, Desktop) and start/end times in seconds or MM:SS / HH:MM:SS.",
            """{"type":"object","properties":{"input":{"type":"string","minLength":1},"start":{"type":"string","minLength":1},"end":{"type":"string","minLength":1}},"required":["input","start","end"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("write_document",
            "Write a full plain-text document, code, list or aligned diagram into the unique EMPTY visible editor in the active window. Preserve spaces and use real newlines. No element_id needed. Never overwrites existing text.",
            """{"type":"object","properties":{"text":{"type":"string","minLength":1,"maxLength":12000}},"required":["text"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("set_text",
            "Replace all text in a verified editable element (element_id) with new text and verify readback.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"text":{"type":"string"}},"required":["element_id","text"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("insert_text",
            "Insert text into the verified editable element (element_id) without clearing existing text.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"text":{"type":"string"}},"required":["element_id","text"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("select_text",
            "Select text inside an editable element (set select_all=true or start/length).",
            """{"type":"object","properties":{"element_id":{"type":"string"},"select_all":{"type":"boolean"},"start":{"type":"integer"},"length":{"type":"integer"}},"required":["element_id"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("select_item",
            "Select a list item, tab, menu item, or combo option by element_id.",
            """{"type":"object","properties":{"element_id":{"type":"string"}},"required":["element_id"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("toggle_control",
            "Toggle a checkbox, switch, or toggle button by element_id.",
            """{"type":"object","properties":{"element_id":{"type":"string"}},"required":["element_id"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("scroll",
            "Scroll the active page or a specific pane. Amount 1-10 wheel steps. Use element_id for a nested pane. Inspect updated content before another step.",
            """{"type":"object","properties":{"element_id":{"type":"string"},"direction":{"type":"string","enum":["up","down","left","right"]},"amount":{"type":"integer"}},"required":["direction"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("press_hotkey",
            "Send a keyboard shortcut to the verified active window (e.g. 'Ctrl+T', 'Ctrl+Z', 'Alt+F', 'Enter', 'Escape', 'Ctrl+L').",
            """{"type":"object","properties":{"keys":{"type":"string"}},"required":["keys"],"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("drag_and_drop",
            "Drag from source element/point to destination element/point in the verified active window.",
            """{"type":"object","properties":{"from_element_id":{"type":"string"},"to_element_id":{"type":"string"},"from_norm_x":{"type":"number"},"from_norm_y":{"type":"number"},"to_norm_x":{"type":"number"},"to_norm_y":{"type":"number"}},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("wait_for_element",
            "Wait up to timeout_ms (max 5000) for a control matching query to appear in the active window.",
            """{"type":"object","properties":{"query":{"type":"string"},"timeout_ms":{"type":"integer"}},"required":["query"],"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("verify_action",
            "Re-observe the active window and verify whether expected_text appears in a control or window title.",
            """{"type":"object","properties":{"expected_text":{"type":"string"},"element_id":{"type":"string"}},"required":["expected_text"],"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("undo_last_action",
            "Reverse Kitecue's own most recent verified edit or action when possible.",
            """{"type":"object","properties":{},"additionalProperties":false}""",
            IsReadOnly: false, AllowedInShowMode: false),

        new("ask_for_clarification",
            "Pause the task and ask the user one short clarifying question when a target or instruction is ambiguous.",
            """{"type":"object","properties":{"question":{"type":"string"}},"required":["question"],"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true),

        new("finish_task",
            "Finish the task and report a concise, accurate summary backed by verified observations.",
            """{"type":"object","properties":{"summary":{"type":"string"},"verified":{"type":"boolean"}},"required":["summary","verified"],"additionalProperties":false}""",
            IsReadOnly: true, AllowedInShowMode: true)
    ];

    private static readonly Dictionary<string, DesktopToolSpec> ByName =
        AllSpecs.ToDictionary(s => s.Name, StringComparer.Ordinal);

    public static DesktopToolSpec? Find(string name) => ByName.TryGetValue(name, out var spec) ? spec : null;

    public static IReadOnlyList<ProviderToolDefinition> GetToolsForMode(AssistantMode mode, bool visionCapable)
    {
        IEnumerable<DesktopToolSpec> filtered = mode switch
        {
            AssistantMode.Ask => AllSpecs.Where(s => (s.IsReadOnly || s.AllowedInAskMode) && s.Name is not ("point_to_element" or "highlight_element")),
            AssistantMode.Show => AllSpecs.Where(s => s.AllowedInShowMode),
            _ => AllSpecs
        };

        if (!visionCapable)
            filtered = filtered.Where(s => !s.RequiresVision);

        return filtered
            .Select(s => new ProviderToolDefinition(s.Name, s.Description, s.ParametersJsonSchema))
            .ToList();
    }

    public static ToolValidationResult ValidateArguments(string toolName, string argumentsJson, AssistantMode mode, bool visionCapable)
    {
        var spec = Find(toolName);
        if (spec is null)
            return new(false, $"Unknown tool '{toolName}'.");

        if (mode == AssistantMode.Ask && !spec.IsReadOnly && !spec.AllowedInAskMode)
            return new(false, $"Tool '{toolName}' is not allowed in ASK mode.");

        if (mode == AssistantMode.Show && !spec.AllowedInShowMode)
            return new(false, $"Tool '{toolName}' is not allowed in SHOW mode (visual guidance only, no activation).");

        if (spec.RequiresVision && !visionCapable)
            return new(false, $"Tool '{toolName}' requires a vision-capable model.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
        catch (JsonException ex)
        {
            return new(false, $"Invalid JSON arguments for '{toolName}': {ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new(false, $"Tool '{toolName}' arguments must be a JSON object.");

            using var schemaDoc = JsonDocument.Parse(spec.ParametersJsonSchema);
            var props = schemaDoc.RootElement.TryGetProperty("properties", out var pEl) ? pEl : default;
            var allowedKeys = new HashSet<string>(StringComparer.Ordinal);
            if (props.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in props.EnumerateObject()) allowedKeys.Add(p.Name);
            }

            foreach (var arg in doc.RootElement.EnumerateObject())
            {
                if (!allowedKeys.Contains(arg.Name))
                    return new(false, $"Unexpected argument '{arg.Name}' for tool '{toolName}'.");
            }

            if (schemaDoc.RootElement.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var req in reqEl.EnumerateArray())
                {
                    string reqName = req.GetString() ?? "";
                    if (!doc.RootElement.TryGetProperty(reqName, out var val) || val.ValueKind == JsonValueKind.Null)
                        return new(false, $"Missing required argument '{reqName}' for tool '{toolName}'.");
                    if (val.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(val.GetString()))
                        return new(false, $"Required argument '{reqName}' for tool '{toolName}' cannot be empty.");
                }
            }

            if(toolName=="place_note")
            {
                var note=doc.RootElement;
                if(!(note.TryGetProperty("clear",out var clear)&&clear.ValueKind==JsonValueKind.True) &&
                    (!note.TryGetProperty("text",out var msg)||msg.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(msg.GetString())||msg.GetString()!.Length>600))
                    return new(false,"Supply up to 600 characters for the note.");
                foreach(var key in new[]{"x","y"})
                    if(note.TryGetProperty(key,out var val)&&(val.ValueKind!=JsonValueKind.Number||val.GetDouble() is <0 or >1))
                        return new(false,"Use normalized note placement coordinates.");
                if(note.TryGetProperty("size",out var size)&&(size.ValueKind!=JsonValueKind.Number||!size.TryGetInt32(out var sz)||sz is <14 or >64))
                    return new(false,"Use text size 14–64.");
            }
            if(toolName=="draw_chart")
            {
                try{ ChartSpec.Parse(doc.RootElement); }
                catch(ArgumentException e){return new(false,e.Message);}
            }
            if (toolName=="edit_timeline")
            {
                var items=doc.RootElement.GetProperty("operations");
                if(items.ValueKind!=JsonValueKind.Array || items.GetArrayLength() is <1 or >24)
                    return new(false,"Specify 1 to 24 operations.");
                foreach(var item in items.EnumerateArray())
                {
                    if(item.ValueKind!=JsonValueKind.Object || !item.TryGetProperty("op",out var op) ||
                        op.ValueKind!=JsonValueKind.String || op.GetString() is not ("trim" or "title" or "card" or "recolor"))
                        return new(false,"Unsupported timeline operation.");
                    if(item.EnumerateObject().Any(p=>p.Name is not ("op" or "start" or "end" or "text" or "color" or "background" or "font" or "size")))
                        return new(false,"Unexpected operation parameter.");
                    if(op.GetString()!="trim" && (!item.TryGetProperty("text",out var title) || title.ValueKind!=JsonValueKind.String || string.IsNullOrWhiteSpace(title.GetString()) || title.GetString()!.Length>500))
                        return new(false,"Specify the exact title or card text.");
                    if(op.GetString()!="recolor" && (!item.TryGetProperty("start",out var a) || !item.TryGetProperty("end",out var b) ||
                        a.ValueKind!=JsonValueKind.Number || b.ValueKind!=JsonValueKind.Number || a.GetDouble()<0 || b.GetDouble()<=a.GetDouble() || b.GetDouble()>86400))
                        return new(false,"Give the start and end in seconds.");
                }
            }
            if (toolName is "write_document" or "set_text" or "insert_text")
            {
                var value=doc.RootElement.GetProperty("text");
                if(value.ValueKind!=JsonValueKind.String || value.GetString()!.Length>12000 || value.GetString()!.Contains('\0'))
                    return new(false,"Use a string up to 12000 characters.");
            }
            if (toolName == "trim_video")
            {
                foreach (string k in new[] { "input", "start", "end" })
                {
                    var el = doc.RootElement.GetProperty(k);
                    if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()) || el.GetString()!.Contains('\0'))
                        return new(false, $"Argument '{k}' must be a non-empty string.");
                }
            }
            if (toolName == "browser_search")
            {
                var qEl = doc.RootElement.GetProperty("query");
                if (qEl.ValueKind != JsonValueKind.String)
                    return new(false, "Search query must be a string.");
                string q = qEl.GetString()!.Trim();
                if (q.Length == 0 || q.Length > 200)
                    return new(false, "Search query must be between 1 and 200 characters.");
                if (q.IndexOfAny(['\r', '\n', '\0']) >= 0)
                    return new(false, "Search query cannot contain line breaks or control characters.");
            }
            if (toolName == "open_url")
            {
                var uEl = doc.RootElement.GetProperty("url");
                if (uEl.ValueKind != JsonValueKind.String)
                    return new(false, "URL must be a string.");
                string rawUrl = uEl.GetString()!.Trim();
                if (rawUrl.Length == 0 || rawUrl.Length > 2048 || rawUrl.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
                    !Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsedUri) ||
                    !(parsedUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                      parsedUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
                {
                    return new(false, "Only absolute http:// or https:// URLs are allowed.");
                }
            }
            if (toolName == "scroll")
            {
                var direction = doc.RootElement.GetProperty("direction");
                if (direction.ValueKind != JsonValueKind.String || direction.GetString() is not ("up" or "down" or "left" or "right"))
                    return new(false, "Use up, down, left or right.");
                if (doc.RootElement.TryGetProperty("amount", out var count) &&
                    (count.ValueKind!=JsonValueKind.Number || !count.TryGetInt32(out int n) || n is <1 or >10))
                    return new(false, "Use 1 to 10 scroll steps.");
            }
            // Range validation for normalized coordinates
            foreach (var coord in new[] { "norm_x", "norm_y", "norm_w", "norm_h", "crop_x", "crop_y", "crop_w", "crop_h", "from_norm_x", "from_norm_y", "to_norm_x", "to_norm_y" })
            {
                if (doc.RootElement.TryGetProperty(coord, out var cel) && cel.ValueKind == JsonValueKind.Number)
                {
                    double v = cel.GetDouble();
                    if (double.IsNaN(v) || double.IsInfinity(v) || v < 0.0 || v > 1.0)
                        return new(false, $"Normalized coordinate '{coord}'={v} must be between 0.0 and 1.0.");
                }
            }
        }

        return new(true, null);
    }
}
