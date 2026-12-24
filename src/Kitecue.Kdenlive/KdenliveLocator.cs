using System.Diagnostics;

namespace Kitecue.Kdenlive;

public sealed record KdenliveInstallation(
    string InstallDir,
    string KdenliveExe,
    string FfmpegExe,
    string FfprobeExe,
    string MeltExe,
    string VersionString,
    bool IsSupportedVersion);

/// <summary>
/// Discovers the installed Kdenlive toolchain (without hardcoded user paths)
/// and enforces version checks (currently verified for 26.12.x only).
/// </summary>
public static class KdenliveLocator
{
    public const string SupportedMajorMinor = "26.12";

    public static KdenliveInstallation? Discover(string? overrideInstallDir = null, bool probeVersion = true)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(overrideInstallDir)) candidates.Add(overrideInstallDir);
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Kdenlive"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "kdenlive"));

        foreach (var dir in candidates)
        {
            string bin = Path.Combine(dir, "bin");
            string kExe = Path.Combine(bin, "kdenlive.exe");
            if (!File.Exists(kExe)) continue;

            string ver = probeVersion ? ProbeVersion(kExe) : "unknown";
            bool supported = ver.Contains(SupportedMajorMinor, StringComparison.OrdinalIgnoreCase);
            return new KdenliveInstallation(
                InstallDir: dir,
                KdenliveExe: kExe,
                FfmpegExe: Path.Combine(bin, "ffmpeg.exe"),
                FfprobeExe: Path.Combine(bin, "ffprobe.exe"),
                MeltExe: Path.Combine(bin, "melt.exe"),
                VersionString: ver,
                IsSupportedVersion: supported);
        }
        return null;
    }

    private static string ProbeVersion(string kdenliveExe)
    {
        try
        {
            var psi = new ProcessStartInfo(kdenliveExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-v");
            using var p = Process.Start(psi);
            if (p is null) return "unknown";
            string outStr = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            return string.IsNullOrWhiteSpace(outStr) ? "unknown" : outStr.Trim();
        }
        catch (Exception ex)
        {
            return $"error: {ex.Message}";
        }
    }

    public static (int ExitCode, string StdOut, string StdErr) VerifyProjectFile(KdenliveInstallation inst, string projectPath, string isolatedConfigPath)
    {
        var psi = new ProcessStartInfo(inst.KdenliveExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(isolatedConfigPath);
        psi.ArgumentList.Add("--verify-file");
        psi.ArgumentList.Add(projectPath);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start kdenlive --verify-file.");
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return (p.ExitCode, stdout, stderr);
    }
}
