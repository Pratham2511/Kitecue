namespace Kitecue.Core;

public enum AppPermissionScope
{
    ViewOnly,
    SessionRoutineAllowed,
    Denied
}

public enum RiskLevel
{
    SafeRead,
    RoutineAction,
    DestructiveOrIrreversible
}

public sealed record PolicyDecision(
    bool Allowed,
    RiskLevel Risk,
    bool RequiresFreshConfirmation,
    string Reason);

public sealed class AuthorityPolicy
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AppPermissionScope> _appScopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deniedApps = new(StringComparer.OrdinalIgnoreCase);
    private bool _sessionRoutineAllowedGlobal;
    private SessionPermissionMode _permissionMode = SessionPermissionMode.SelectedApps;

    public bool IsSessionRoutineAllowed => _sessionRoutineAllowedGlobal;

    public SessionPermissionMode PermissionMode
    {
        get { lock (_gate) return _permissionMode; }
    }

    public void SetPermissionMode(SessionPermissionMode mode, IEnumerable<string>? selectedApps = null)
    {
        lock (_gate)
        {
            _permissionMode = mode;
            _sessionRoutineAllowedGlobal = mode == SessionPermissionMode.AllowRoutineAcrossApps;
            if (mode == SessionPermissionMode.ViewOnly)
            {
                foreach (var key in _appScopes.Keys.ToList())
                {
                    if (_appScopes[key] == AppPermissionScope.SessionRoutineAllowed)
                        _appScopes[key] = AppPermissionScope.ViewOnly;
                }
            }
            else if (mode == SessionPermissionMode.SelectedApps && selectedApps is not null)
            {
                foreach (var key in _appScopes.Keys.ToList())
                {
                    if (_appScopes[key] == AppPermissionScope.SessionRoutineAllowed)
                        _appScopes[key] = AppPermissionScope.ViewOnly;
                }
                foreach (var app in selectedApps)
                {
                    if (!string.IsNullOrWhiteSpace(app) && !_deniedApps.Contains(app.Trim()))
                        _appScopes[app.Trim()] = AppPermissionScope.SessionRoutineAllowed;
                }
            }
        }
    }

    public IReadOnlyList<string> GetAllowedSessionApps()
    {
        lock (_gate)
        {
            return _appScopes
                .Where(kv => kv.Value == AppPermissionScope.SessionRoutineAllowed && !_deniedApps.Contains(kv.Key))
                .Select(kv => kv.Key)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public void AllowRoutineForSessionApps(params string[] processNames)
    {
        lock (_gate)
        {
            foreach (var p in processNames)
            {
                if (string.IsNullOrWhiteSpace(p) || _deniedApps.Contains(p)) continue;
                _appScopes[p] = AppPermissionScope.SessionRoutineAllowed;
            }
        }
    }

    public void SetGlobalSessionRoutineAllowed(bool allowed)
    {
        lock (_gate)
        {
            _sessionRoutineAllowedGlobal = allowed;
            _permissionMode = allowed ? SessionPermissionMode.AllowRoutineAcrossApps : SessionPermissionMode.SelectedApps;
        }
    }

    public void SetAppScope(string processName, AppPermissionScope scope)
    {
        lock (_gate)
        {
            if (scope == AppPermissionScope.Denied)
            {
                _deniedApps.Add(processName);
                _appScopes[processName] = AppPermissionScope.Denied;
            }
            else
            {
                _deniedApps.Remove(processName);
                _appScopes[processName] = scope;
            }
        }
    }

    public void RevokeSessionPermissions()
    {
        lock (_gate)
        {
            _sessionRoutineAllowedGlobal = false;
            _permissionMode = SessionPermissionMode.ViewOnly;
            foreach (var key in _appScopes.Keys.ToList())
            {
                if (_appScopes[key] == AppPermissionScope.SessionRoutineAllowed)
                    _appScopes[key] = AppPermissionScope.ViewOnly;
            }
        }
    }

    public static RiskLevel ClassifyRisk(ActionOp op) => op switch
    {
        ActionOp.Inspect or ActionOp.Locate or ActionOp.Point or ActionOp.Highlight or ActionOp.Clear or ActionOp.Verify or ActionOp.WaitFor or ActionOp.MediaAnalyze
            => RiskLevel.SafeRead,
        ActionOp.RequestExport
            => RiskLevel.DestructiveOrIrreversible,
        _ => RiskLevel.RoutineAction
    };

    public PolicyDecision Evaluate(
        ActionRecord action,
        WindowIdentity targetWindow,
        UiElementInfo? targetElement,
        SessionSnapshot session,
        bool hasFreshUserConfirmation = false)
    {
        var risk = ClassifyRisk(action.Op);

        // Password and private fields are NEVER writable or invokable
        if (targetElement is not null && (targetElement.IsPassword || targetElement.IsPrivate))
        {
            if (risk != RiskLevel.SafeRead)
            {
                return new PolicyDecision(false, RiskLevel.DestructiveOrIrreversible, false,
                    "Refused: protected password or private field cannot be modified by Kitecue.");
            }
        }

        // Persistent negative constraint check
        if (action.Op == ActionOp.RequestExport && session.ActiveConstraints.Contains(SessionConstraints.BlockExport))
        {
            return new PolicyDecision(false, RiskLevel.DestructiveOrIrreversible, true,
                "Blocked by persistent 'don't render/export' constraint. Release it and confirm a new destination first.");
        }

        // Denied apps cannot be mutated
        lock (_gate)
        {
            if (_deniedApps.Contains(targetWindow.ProcessName))
            {
                return new PolicyDecision(false, risk, false,
                    $"App '{targetWindow.ProcessName}' is in the denied list.");
            }
        }

        // Safe reads / point / highlight are always allowed unless denied
        if (risk == RiskLevel.SafeRead)
        {
            return new PolicyDecision(true, risk, false, "Safe read/point operation.");
        }

        // Destructive / irreversible ops ALWAYS require fresh explicit confirmation
        if (risk == RiskLevel.DestructiveOrIrreversible || action.RequiresConfirmation)
        {
            if (!hasFreshUserConfirmation)
            {
                return new PolicyDecision(false, RiskLevel.DestructiveOrIrreversible, true,
                    $"Operation '{action.Op}' requires fresh explicit user confirmation.");
            }
            return new PolicyDecision(true, RiskLevel.DestructiveOrIrreversible, false, "Confirmed by user.");
        }

        // Routine actions require session app approval
        bool approved;
        lock (_gate)
        {
            approved = _sessionRoutineAllowedGlobal ||
                       (_appScopes.TryGetValue(targetWindow.ProcessName, out var s) &&
                        s == AppPermissionScope.SessionRoutineAllowed);
        }

        if (!approved)
        {
            return new PolicyDecision(false, RiskLevel.RoutineAction, true,
                $"Routine actions in '{targetWindow.ProcessName}' are not authorized for this session.");
        }

        return new PolicyDecision(true, RiskLevel.RoutineAction, false, "Authorized for session.");
    }

    public PolicyDecision EvaluateDesktopTool(
        string toolName,
        string? hotkeyOrText,
        WindowIdentity? targetWindow,
        UiElementInfo? targetElement,
        SessionSnapshot session,
        bool hasFreshUserConfirmation = false)
    {
        bool isReadOnly = toolName is "list_windows" or "get_active_window" or "inspect_window"
            or "capture_window" or "find_element" or "point_to_element" or "highlight_element"
            or "wait_for_element" or "verify_action" or "ask_for_clarification" or "finish_task";

        if (targetElement is not null && (targetElement.IsPassword || targetElement.IsPrivate) && !isReadOnly)
        {
            return new PolicyDecision(false, RiskLevel.DestructiveOrIrreversible, false,
                "Refused: protected password or private field cannot be modified or activated.");
        }

        if (targetWindow is not null)
        {
            lock (_gate)
            {
                if (_deniedApps.Contains(targetWindow.ProcessName))
                {
                    return new PolicyDecision(false, isReadOnly ? RiskLevel.SafeRead : RiskLevel.RoutineAction, false,
                        $"App '{targetWindow.ProcessName}' is in the denied list.");
                }
            }
        }

        if (isReadOnly)
            return new PolicyDecision(true, RiskLevel.SafeRead, false, "Safe read or visual guidance operation.");

        var consequentialReason = ConsequentialActionDetector.Detect(toolName, hotkeyOrText, targetWindow, targetElement);
        if (consequentialReason is not null)
        {
            if (!hasFreshUserConfirmation)
                return new PolicyDecision(false, RiskLevel.DestructiveOrIrreversible, true, consequentialReason);
            return new PolicyDecision(true, RiskLevel.DestructiveOrIrreversible, false, "Explicitly confirmed by user.");
        }

        // Routine desktop action: check session permission mode
        lock (_gate)
        {
            if (_permissionMode == SessionPermissionMode.ViewOnly)
            {
                return new PolicyDecision(false, RiskLevel.RoutineAction, true,
                    "Kitecue is currently in View Only mode. Allow desktop control in Settings or approve this session to act.");
            }

            if (_sessionRoutineAllowedGlobal || _permissionMode == SessionPermissionMode.AllowRoutineAcrossApps)
                return new PolicyDecision(true, RiskLevel.RoutineAction, false, "Authorized across applications for this session.");

            if (targetWindow is null && toolName == "open_application")
                return new PolicyDecision(true, RiskLevel.RoutineAction, false, "Launching requested application.");

            if (targetWindow is not null &&
                _appScopes.TryGetValue(targetWindow.ProcessName, out var scope) &&
                scope == AppPermissionScope.SessionRoutineAllowed)
            {
                return new PolicyDecision(true, RiskLevel.RoutineAction, false,
                    $"Authorized for '{targetWindow.ProcessName}' in this session.");
            }
        }

        string appName = targetWindow?.ProcessName ?? "this application";
        return new PolicyDecision(false, RiskLevel.RoutineAction, true,
            $"Routine actions in '{appName}' are not authorized. Enable '{appName}' or session-wide routine control in Settings.");
    }
}

public static class ConsequentialActionDetector
{
    private static readonly string[] DeleteKeywords =
        ["permanently delete", "empty recycle bin", "delete file", "delete folder", "delete account", "remove program", "uninstall"];

    private static readonly string[] SendPublishKeywords =
        ["send email", "send message", "publish", "post comment", "submit order", "place order", "buy now", "confirm payment", "checkout", "pay now", "purchase"];

    private static readonly string[] SecurityKeywords =
        ["change password", "reset password", "two-factor", "2fa", "revoke access", "delete key", "format drive", "factory reset"];

    private static readonly string[] OverwriteKeywords =
        ["replace the file", "overwrite", "yes to all", "don't save", "discard changes"];

    public static string? Detect(string toolName, string? hotkeyOrText, WindowIdentity? window, UiElementInfo? element)
    {
        if (toolName == "close_window" && window is not null)
        {
            if (window.Title.StartsWith('*') ||
                window.Title.Contains("unsaved", StringComparison.OrdinalIgnoreCase) ||
                window.Title.Contains(" - Modified", StringComparison.OrdinalIgnoreCase))
            {
                return $"Closing '{window.Title}' may discard unsaved work. Please confirm.";
            }
        }

        if (toolName == "press_hotkey" && !string.IsNullOrWhiteSpace(hotkeyOrText))
        {
            string hk = hotkeyOrText.Replace(" ", "").ToLowerInvariant();
            if (hk.Contains("shift+delete") || hk.Contains("shift+del"))
                return "Shift+Delete permanently deletes items without using the Recycle Bin. Please confirm.";
        }

        if (element is not null && toolName is "click_element" or "double_click" or "toggle_control" or "select_item")
        {
            string label = $"{element.Name} {element.AutomationId}".Trim();
            string lower = label.ToLowerInvariant();

            if (element.Name.Trim().ToLowerInvariant() is "send" or "delete" or "discard" or "buy" or "post" or "pay" or "submit" or "share" or "replace")
                return $"Confirm the action '{element.Name}' before continuing.";
            if (DeleteKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)))
                return $"Clicking '{element.Name}' may permanently delete or uninstall items. Please confirm.";

            if (SendPublishKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)))
                return $"Clicking '{element.Name}' may send, publish, or complete a transaction. Please confirm.";

            if (SecurityKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)))
                return $"Clicking '{element.Name}' changes account or security settings. Please confirm.";

            if (OverwriteKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)))
                return $"Clicking '{element.Name}' may overwrite or discard existing work. Please confirm.";

            // Exact "Send" button inside mail/chat/browser apps
            if (string.Equals(element.Name.Trim(), "Send", StringComparison.OrdinalIgnoreCase) &&
                window is not null &&
                (window.ProcessName.Contains("outlook", StringComparison.OrdinalIgnoreCase) ||
                 window.ProcessName.Contains("mail", StringComparison.OrdinalIgnoreCase) ||
                 window.ProcessName.Contains("teams", StringComparison.OrdinalIgnoreCase) ||
                 window.ProcessName.Contains("slack", StringComparison.OrdinalIgnoreCase) ||
                 window.ProcessName.Contains("discord", StringComparison.OrdinalIgnoreCase) ||
                 window.ProcessName.Contains("edge", StringComparison.OrdinalIgnoreCase) ||
                 window.ProcessName.Contains("chrome", StringComparison.OrdinalIgnoreCase)))
            {
                return $"Clicking 'Send' in '{window.Title}' will send a message or email. Please confirm.";
            }

            if (string.Equals(element.Name.Trim(), "Install", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(element.Name.Trim(), "Uninstall", StringComparison.OrdinalIgnoreCase))
            {
                return $"Clicking '{element.Name}' installs or removes software. Please confirm.";
            }
        }

        return null;
    }
}
