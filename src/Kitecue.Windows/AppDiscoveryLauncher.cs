using System.Diagnostics;
using System.IO;
using Kitecue.Core;

namespace Kitecue.Windows;

/// <summary>
/// Safe application discovery and launcher using Start Menu shortcuts and registered Windows apps.
/// Never executes arbitrary shell command strings. Always prefers focusing an existing window first.
/// </summary>
public sealed class AppDiscoveryLauncher : IAppLauncher
{
    private static readonly Dictionary<string, (string Display, string Target, string ProcHint)> BuiltInApps =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["calculator"] = ("Calculator", "calc.exe", "CalculatorApp"),
            ["calc"] = ("Calculator", "calc.exe", "CalculatorApp"),
            ["notepad"] = ("Notepad", "notepad.exe", "Notepad"),
            ["file explorer"] = ("File Explorer", "explorer.exe", "explorer"),
            ["explorer"] = ("File Explorer", "explorer.exe", "explorer"),
            ["settings"] = ("Settings", "ms-settings:", "ApplicationFrameHost"),
            ["paint"] = ("Paint", "mspaint.exe", "mspaint"),
            ["edge"] = ("Microsoft Edge", "msedge.exe", "msedge"),
            ["microsoft edge"] = ("Microsoft Edge", "msedge.exe", "msedge"),
            ["chrome"] = ("Google Chrome", "chrome.exe", "chrome"),
            ["google chrome"] = ("Google Chrome", "chrome.exe", "chrome"),
            ["browser"] = ("Microsoft Edge", "msedge.exe", "msedge"),
            ["task manager"] = ("Task Manager", "taskmgr.exe", "Taskmgr")
        };

    public IReadOnlyList<InstalledApp> DiscoverApps()
    {
        var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in BuiltInApps.Values)
        {
            apps[kv.Display] = new InstalledApp(kv.Display, kv.Target, "WindowsBuiltIn");
        }

        // Scan Start Menu Programs folders (both All Users and Current User)
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs)
        };

        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Help", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Readme", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    apps.TryAdd(name, new InstalledApp(name, lnk, "StartMenuShortcut"));
                }
            }
            catch
            {
                // Skip restricted subfolder
            }
        }

        // Also check standard Kdenlive install location if no shortcut found
        var localKdenlive = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Kdenlive", "bin", "kdenlive.exe");
        if (File.Exists(localKdenlive) && !apps.ContainsKey("Kdenlive"))
        {
            apps["Kdenlive"] = new InstalledApp("Kdenlive", localKdenlive, "LocalProgramInstall");
        }

        return apps.Values.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<WindowIdentity?> FocusOrLaunchAsync(
        string appQuery,
        IUiaBroker uia,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appQuery)) return null;
        string q = appQuery.Trim();

        // 1. Prefer focusing an existing window first
        var existing = await FindMatchingWindowsAsync(q, uia, cancellationToken).ConfigureAwait(false);
        if (existing.Count == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await uia.FocusWindowAsync(existing[0], cancellationToken).ConfigureAwait(false) ? existing[0] : null;
        }
        if (existing.Count > 1)
        {
            // Caller should detect multiple windows and ask clarification rather than guessing
            return null;
        }

        // 2. Discover installed app entry safely (no arbitrary shell commands)
        var discovered = DiscoverApps();
        var match = discovered.FirstOrDefault(a => a.DisplayName.Equals(q, StringComparison.OrdinalIgnoreCase))
                    ?? (BuiltInApps.TryGetValue(q, out var builtIn) ? new InstalledApp(builtIn.Display, builtIn.Target, "WindowsBuiltIn") : null)
                    ?? discovered.FirstOrDefault(a => a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase));

        if (match is null) return null;

        var psi = new ProcessStartInfo(match.LaunchTarget)
        {
            UseShellExecute = true
        };
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(psi);

        // Wait up to 6s for the window to appear and focus it
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            var wins = await FindMatchingWindowsAsync(q, uia, cancellationToken).ConfigureAwait(false);
            if (wins.Count >= 1)
            {
                var pick = wins.FirstOrDefault(w => w.IsForeground) ?? wins[0];
                cancellationToken.ThrowIfCancellationRequested();
                return await uia.FocusWindowAsync(pick, cancellationToken).ConfigureAwait(false) ? pick : null;
            }
        }
        return null;
    }

    public async Task<WindowIdentity?> LaunchSafeWithTargetAsync(
        string appQuery,
        string? folderPath,
        bool newDocument,
        IUiaBroker uia,
        CancellationToken cancellationToken)
    {
        string q = appQuery.Trim();
        // Safe local folder launch for File Explorer
        if ((q.Equals("File Explorer", StringComparison.OrdinalIgnoreCase) || q.Equals("Explorer", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(folderPath))
        {
            string expanded = Environment.ExpandEnvironmentVariables(folderPath);
            if (expanded.Equals("Downloads", StringComparison.OrdinalIgnoreCase))
                expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            else if (expanded.Equals("Documents", StringComparison.OrdinalIgnoreCase))
                expanded = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            else if (expanded.Equals("Desktop", StringComparison.OrdinalIgnoreCase))
                expanded = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

            if (!Directory.Exists(expanded)) return null;

            string folderName = Path.GetFileName(expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var before = (await uia.ListTopLevelWindowsAsync(cancellationToken).ConfigureAwait(false)).Select(w => w.Hwnd).ToHashSet();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{expanded}\"") { UseShellExecute = true });

            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                var wins = await uia.ListTopLevelWindowsAsync(cancellationToken).ConfigureAwait(false);
                var match = wins.FirstOrDefault(w =>
                                w.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                                (!before.Contains(w.Hwnd) || w.Title.Contains(folderName, StringComparison.OrdinalIgnoreCase)));
                if (match is not null)
                {
                    await uia.FocusWindowAsync(match, cancellationToken).ConfigureAwait(false);
                    return match;
                }
            }
            return null;
        }

        // Safe scratch file for Notepad when a brand-new document is requested
        if (q.Equals("Notepad", StringComparison.OrdinalIgnoreCase) && newDocument)
        {
            string scratchDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kitecue", "Scratch");
            Directory.CreateDirectory(scratchDir);
            string scratchFile = Path.Combine(scratchDir, $"kitecue-note-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.txt");
            using (new FileStream(scratchFile,FileMode.CreateNew,FileAccess.Write)) {}
            string expectedStem = Path.GetFileNameWithoutExtension(scratchFile);
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{scratchFile}\"") { UseShellExecute = true });

            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                var wins = await uia.ListTopLevelWindowsAsync(cancellationToken).ConfigureAwait(false);
                var match = wins.FirstOrDefault(w =>
                    w.ProcessName.Equals("Notepad", StringComparison.OrdinalIgnoreCase) &&
                    w.Title.Contains(expectedStem, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    await uia.FocusWindowAsync(match, cancellationToken).ConfigureAwait(false);
                    return match;
                }
            }
            return null; // Never fall through into an unrelated open document.
        }

        return await FocusOrLaunchAsync(appQuery, uia, cancellationToken).ConfigureAwait(false);
    }

    public static string GetDefaultBrowserProcessName()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            string? progId = key?.GetValue("ProgId") as string;
            if (!string.IsNullOrWhiteSpace(progId))
            {
                string lower = progId.ToLowerInvariant();
                if (lower.Contains("edge")) return "msedge";
                if (lower.Contains("chrome")) return "chrome";
                if (lower.Contains("firefox")) return "firefox";
                if (lower.Contains("brave")) return "brave";
                if (lower.Contains("opera")) return "opera";
                if (lower.Contains("vivaldi")) return "vivaldi";
                if (lower.Contains("arc")) return "Arc";
                if (lower.Contains("zen")) return "zen";
            }
        }
        catch { }
        return "msedge";
    }

    public static bool IsBrowserProcessName(string? procName) =>
        !string.IsNullOrWhiteSpace(procName) &&
        procName.Trim().ToLowerInvariant() is "msedge" or "chrome" or "firefox" or "brave" or "opera" or "vivaldi" or "arc" or "waterfox" or "zen" or "iexplore";

    public async Task<WindowIdentity?> OpenUrlInDefaultBrowserAsync(
        string url,
        IUiaBroker uia,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            !(uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
              uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        string defaultProc = GetDefaultBrowserProcessName();
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();

        // Wait up to 6s for a browser window to actually come to the foreground
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            var fg = await uia.GetForegroundWindowAsync(cancellationToken).ConfigureAwait(false);
            if (fg is not null && (fg.ProcessName.Equals(defaultProc, StringComparison.OrdinalIgnoreCase) || IsBrowserProcessName(fg.ProcessName)))
                return fg;

            // After 1.6s, if a browser window exists but wasn't foregrounded by Windows, attempt to focus it once and re-check foreground
            if (i == 8 || i == 16)
            {
                var wins = await uia.ListTopLevelWindowsAsync(cancellationToken).ConfigureAwait(false);
                var browserWin = wins.FirstOrDefault(w => w.ProcessName.Equals(defaultProc, StringComparison.OrdinalIgnoreCase))
                    ?? wins.FirstOrDefault(w => IsBrowserProcessName(w.ProcessName));
                if (browserWin is not null)
                {
                    await uia.FocusWindowAsync(browserWin, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        return null;
    }

    public async Task<IReadOnlyList<WindowIdentity>> FindMatchingWindowsAsync(
        string appQuery,
        IUiaBroker uia,
        CancellationToken cancellationToken)
    {
        string q = appQuery.Trim();
        string? procHint = BuiltInApps.TryGetValue(q, out var b) ? b.ProcHint : null;
        bool browserQuery = q.Equals("browser", StringComparison.OrdinalIgnoreCase);

        var all = await uia.ListTopLevelWindowsAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(w =>
                w.ProcessId != Environment.ProcessId && (
                w.Title.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                w.Title.EndsWith(" - " + q, StringComparison.OrdinalIgnoreCase) ||
                w.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                (procHint is not null && w.ProcessName.Equals(procHint, StringComparison.OrdinalIgnoreCase)) ||
                (browserQuery && w.ProcessName.ToLowerInvariant() is "msedge" or "chrome" or "firefox" or "brave")))
            .ToList();
    }
}
