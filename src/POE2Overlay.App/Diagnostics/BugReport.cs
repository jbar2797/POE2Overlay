using System.Text;

namespace POE2Overlay.App.Diagnostics;

/// <summary>
/// Problem reports: one folder per report under <c>reports\</c>, next to the exe, named by time and area so that the last one sorts last.
/// <c>summary.txt</c> is the one to read first, <c>report.json</c> has everything the radar knew, <c>log.txt</c> the end of the session log
/// and <c>screen.png</c> what was on screen. The texts are redacted like the log; the picture can't be, so it never goes into the exported zip.
/// </summary>
internal static class BugReport
{
    public const int Keep = 20;
    private const int LogBytes = 256 * 1024;

    public static string Dir { get; } = Path.Combine(RadarLog.BaseDir, "reports");

    /// <summary>What was on screen: rows from the top, blue green red and one unused byte per pixel.</summary>
    public sealed record Picture(byte[] Bgra, int Width, int Height);

    /// <summary>Writes the report and returns its folder.</summary>
    public static string Write(string areaCode, string summary, string json, Picture? picture, string? root = null)
    {
        root ??= Dir;
        var folder = Path.Combine(root, FolderName(DateTime.Now, areaCode));
        Directory.CreateDirectory(folder);
        var text = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(folder, "summary.txt"), RadarLog.Redact(summary), text);
        File.WriteAllText(Path.Combine(folder, "report.json"), RadarLog.Redact(json), text);
        File.WriteAllText(Path.Combine(folder, "log.txt"), RadarLog.Redact(RadarLog.Tail(LogBytes)), text);
        if (picture != null)
            using (var file = File.Create(Path.Combine(folder, "screen.png"))) PngWriter.Write(file, picture.Bgra, picture.Width, picture.Height);
        Prune(root);
        RadarLog.WriteRaw("NOTE", $"=== REPORT: {folder}");
        return folder;
    }

    public static string FolderName(DateTime at, string areaCode)
    {
        var area = new string(areaCode.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(40).ToArray());
        return $"{at:yyyyMMdd-HHmmss-fff}-{(area.Length > 0 ? area : "no-area")}";
    }

    /// <summary>The texts of the kept reports, oldest first, for the exported zip.</summary>
    public static IEnumerable<(string Name, string File)> Texts()
    {
        if (!Directory.Exists(Dir)) yield break;
        foreach (var folder in Directory.GetDirectories(Dir).OrderBy(d => d, StringComparer.Ordinal))
            foreach (var name in new[] { "summary.txt", "report.json", "log.txt" })
                if (Path.Combine(folder, name) is var file && File.Exists(file)) yield return ($"{Path.GetFileName(folder)}/{name}", file);
    }

    // Only folders this class named: the player may keep something else in there.
    private static void Prune(string root)
    {
        try
        {
            var ours = Directory.GetDirectories(root).Where(d => IsOurs(Path.GetFileName(d))).OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal);
            foreach (var old in ours.Skip(Keep)) Directory.Delete(old, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }     // open in another program: next time
    }

    private static bool IsOurs(string name) => name.Length > 20 && name[8] == '-' && name[15] == '-' && name[19] == '-'
        && name.AsSpan(0, 8).IndexOfAnyExceptInRange('0', '9') < 0 && name.AsSpan(9, 6).IndexOfAnyExceptInRange('0', '9') < 0 && name.AsSpan(16, 3).IndexOfAnyExceptInRange('0', '9') < 0;
}
