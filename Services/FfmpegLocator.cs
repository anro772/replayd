using System.Diagnostics;
using System.IO;

namespace Replayd.Services;

/// <summary>Finds the ffmpeg.exe that drives capture and clip assembly.</summary>
public static class FfmpegLocator
{
    private static string? _cached;

    /// <summary>
    /// Resolution order: bundled (.\ffmpeg\ffmpeg.exe or next to the exe), then PATH, then the
    /// winget gyan.dev install. Returns null if none is found.
    /// </summary>
    public static string? Resolve()
    {
        if (_cached is not null) return _cached;

        foreach (var candidate in Candidates())
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return _cached = candidate;
        }
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "ffmpeg", "ffmpeg.exe");
        yield return Path.Combine(baseDir, "ffmpeg.exe");

        // PATH lookup
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            var trimmed = dir.Trim();
            if (trimmed.Length > 0)
                yield return Path.Combine(trimmed, "ffmpeg.exe");
        }

        // winget gyan.dev fallback (dev machines)
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var wingetRoot = Path.Combine(local, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetRoot))
        {
            foreach (var pkg in SafeEnumerate(wingetRoot, "Gyan.FFmpeg*"))
            foreach (var exe in SafeEnumerateFiles(pkg, "ffmpeg.exe"))
                yield return exe;
        }
    }

    private static IEnumerable<string> SafeEnumerate(string root, string pattern)
    {
        try { return Directory.EnumerateDirectories(root, pattern); }
        catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root, string pattern)
    {
        try { return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories); }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Builds a hidden-window ProcessStartInfo for the given ffmpeg argument list.</summary>
    public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args, bool redirectStdin)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectStdin,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }
}
