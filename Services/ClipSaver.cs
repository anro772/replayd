using System.Diagnostics;
using System.IO;

namespace Replayd.Services;

/// <summary>
/// Turns the newest ring segments into a saved clip. Copies the chosen segments to a temp folder
/// (so the live ffmpeg can't rewrite them mid-read), concatenates with stream-copy (no re-encode),
/// and writes the result to the output folder.
/// </summary>
public static class ClipSaver
{
    /// <summary>Assembles a clip from the current buffer. Returns the clip path, or null if nothing is buffered.</summary>
    public static async Task<string?> SaveAsync(SettingsService settings)
    {
        var s = settings.Settings;
        var bufferDir = settings.ResolvedBufferDir;
        var outDir = settings.ResolvedOutputDir;
        int seg = Math.Clamp(s.SegmentSeconds, 1, 10);
        int want = (int)Math.Ceiling((double)Math.Max(s.BufferSeconds, seg) / seg);

        var all = SafeListSegments(bufferDir);
        if (all.Count == 0) return null;

        // Newest first by write time; drop the single newest (ffmpeg is still writing it),
        // then take the next `want` completed segments and put them back in chronological order.
        var ordered = all.OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        var pick = ordered.Skip(all.Count > 1 ? 1 : 0).Take(want)
                          .OrderBy(f => f.LastWriteTimeUtc).ToList();
        if (pick.Count == 0) return null;

        var exe = FfmpegLocator.Resolve() ?? throw new InvalidOperationException("ffmpeg not found.");

        Directory.CreateDirectory(outDir);
        var temp = Path.Combine(Path.GetTempPath(), "replayd_clip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var listPath = Path.Combine(temp, "list.txt");
            var lines = new List<string>(pick.Count);
            for (int i = 0; i < pick.Count; i++)
            {
                var dst = Path.Combine(temp, $"p{i:D4}.mp4");
                File.Copy(pick[i].FullName, dst, overwrite: true);
                // concat demuxer needs forward slashes / escaped quotes
                lines.Add($"file '{dst.Replace("\\", "/")}'");
            }
            await File.WriteAllLinesAsync(listPath, lines);

            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var outPath = Path.Combine(outDir, $"replay_{stamp}.mp4");

            var args = new[]
            {
                "-hide_banner", "-loglevel", "error",
                "-f", "concat", "-safe", "0", "-i", listPath,
                "-c", "copy", "-movflags", "+faststart",
                "-y", outPath,
            };

            var psi = FfmpegLocator.StartInfo(exe, args, redirectStdin: false);
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException(FirstLine(stderr) ?? $"ffmpeg exited {proc.ExitCode}");

            return File.Exists(outPath) ? outPath : null;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    private static List<FileInfo> SafeListSegments(string dir)
    {
        try
        {
            return new DirectoryInfo(dir)
                .EnumerateFiles(BufferEngine.SegmentGlob)
                .ToList();
        }
        catch { return new List<FileInfo>(); }
    }

    private static string? FirstLine(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim();
}
