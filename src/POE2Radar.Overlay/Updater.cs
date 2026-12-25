using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace POE2Radar.Overlay;

/// <summary>
/// Keeps the radar current from the GitHub releases: finds a newer version, downloads its zip, checks it and swaps the exe. Nothing here throws into
/// the caller: a failed check means "no update known", a failed install leaves the running version in place and says why in <see cref="Error"/>.
/// <para>What it accepts is narrow on purpose, because it runs what it downloads: only a zip of our own repository, only with the SHA-256 GitHub
/// publishes for it, and only when the exe inside says it is the version of the release.</para>
/// <para>The replaced exe stays next to the new one as "….previous.exe". Opened by that name it never updates itself, so it is the way back from a
/// bad release.</para>
/// </summary>
public sealed class Updater
{
    public enum Step { Idle, Downloading, Installed, Failed }
    public sealed record Release(string Version, string Url, string? Zip, string? Sha256, long Size);

    private const string Repo = "jbar2797/POE2Overlay", ExeInZip = "POE2Radar.Overlay.exe", PreviousSuffix = ".previous.exe";
    private const long MaxSize = 300L << 20;
    public static readonly string ReleasesPage = $"https://github.com/{Repo}/releases";

    /// <summary>This build's version ("0.7.0"), from the assembly version baked in by the csproj.</summary>
    public static string Current
    {
        get { var v = Assembly.GetExecutingAssembly().GetName().Version; return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}"; }
    }

    private readonly string? _exe;
    private readonly string _current;
    private readonly HttpClient _http;
    private readonly Func<string, string?> _versionOf;
    private int _busy;
    private volatile Release? _newer;
    private volatile string? _latest, _error;
    private volatile Step _state;
    private volatile int _percent;

    /// <param name="exe">The file to replace; null = only tell about new versions.</param>
    public Updater(string? exe, string? current = null, HttpMessageHandler? handler = null, Func<string, string?>? versionOf = null)
    {
        _exe = exe; _current = current ?? Current;
        _versionOf = versionOf ?? (f => FileVersionInfo.GetVersionInfo(f).FileVersion);
        _http = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) }) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("POE2Radar-UpdateCheck");
    }

    /// <summary>Whether the release workflow made this exe (-p:ReleaseBuild=true). A build of your own carries the same version number, so the
    /// number alone can't tell that the next release would throw its changes away.</summary>
    public static bool IsRelease => Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().Any(a => a is { Key: "ReleaseBuild", Value: "true" });

    /// <summary>For the running program. Only a release replaces itself: never a build of your own, nor a "….previous.exe".</summary>
#pragma warning disable IL3000   // the empty Location is exactly what tells a single-file exe apart
    public static Updater ForThisProgram() => new(IsRelease && Environment.ProcessPath is { } p && Assembly.GetExecutingAssembly().Location.Length == 0
                                                  && !p.EndsWith(PreviousSuffix, StringComparison.OrdinalIgnoreCase) ? p : null);
#pragma warning restore IL3000

    /// <summary>The newer version, or null while none is known.</summary>
    public Release? Newer => _newer;
    /// <summary>The latest version on GitHub, newer or not; null when it could not be read.</summary>
    public string? Latest => _latest;
    public bool CanInstall => _exe != null && _newer is { Zip: not null, Sha256: not null };
    public Step State => _state;
    public int Percent => _percent;
    public string? Error => _error;

    /// <summary>Ask GitHub for the latest release. Never throws; true = there is a newer one.</summary>
    public async Task<bool> CheckAsync()
    {
        if (_state is Step.Downloading or Step.Installed) return _newer != null;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await _http.SendAsync(req, limit.Token).ConfigureAwait(false);
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound) { _newer = null; return false; }   // nothing released yet
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
            var r = doc.RootElement;
            if (Parse(Text(r, "tag_name")) is not { } v) return _newer != null;
            _latest = v.ToString(3);
            if (v <= Parse(_current)) { _newer = null; return false; }
            string? zip = null, sha = null; long size = 0;
            foreach (var a in r.TryGetProperty("assets", out var list) ? list.EnumerateArray().ToArray() : [])
            {
                var url = Text(a, "browser_download_url") ?? "";
                if (!url.StartsWith($"{ReleasesPage}/download/", StringComparison.Ordinal) || !url.EndsWith("-win-x64.zip", StringComparison.Ordinal)) continue;
                zip = url; size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                sha = Text(a, "digest") is { } d && d.StartsWith("sha256:", StringComparison.Ordinal) ? d[7..] : null;
            }
            _newer = new Release(_latest, $"{ReleasesPage}/tag/v{_latest}", zip, sha, size);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            Console.WriteLine($"Update check: {ex.Message}");
        }
        return _newer != null;
    }

    /// <summary>Download the newer version and put it in the place of this exe. True = restart to use it. Cancelling only stops the download.</summary>
    public async Task<bool> InstallAsync(CancellationToken cancel = default)
    {
        if (!CanInstall || _newer is not { } rel || Interlocked.Exchange(ref _busy, 1) == 1) return false;
        var fresh = _exe + ".new";
        try
        {
            if (_state == Step.Installed) return true;
            _percent = 0; _error = null; _state = Step.Downloading;
            var zip = await DownloadAsync(rel, cancel).ConfigureAwait(false);
            if (!Convert.ToHexString(SHA256.HashData(zip.GetBuffer().AsSpan(0, (int)zip.Length))).Equals(rel.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The download arrived damaged. Try again.");
            using (var archive = new ZipArchive(zip))
                (archive.GetEntry(ExeInZip) ?? throw new InvalidDataException("The new version has no program inside.")).ExtractToFile(fresh, overwrite: true);
            // Installing something that isn't newer would update again on every start.
            if (Parse(_versionOf(fresh)) != Parse(rel.Version)) throw new InvalidDataException("The downloaded program is not the version it should be.");
            Swap(_exe!, fresh);
            _state = Step.Installed;
            Console.WriteLine($"Updated from {_current} to {rel.Version}.");
            return true;
        }
        catch (Exception ex)
        {
            _error = ex switch
            {
                InvalidDataException => ex.Message,
                OperationCanceledException when cancel.IsCancellationRequested => "The update was put off.",
                HttpRequestException or OperationCanceledException => "The download failed. Check the connection and try again.",
                UnauthorizedAccessException or IOException => $"Could not replace the program in {Path.GetDirectoryName(_exe)}. {ex.Message}",
                _ => ex.Message,
            };
            _state = Step.Failed;
            Console.Error.WriteLine($"Update failed: {ex}");
            try { File.Delete(fresh); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return false;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private async Task<MemoryStream> DownloadAsync(Release rel, CancellationToken cancel)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(TimeSpan.FromSeconds(30));
        using var res = await _http.GetAsync(rel.Zip, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        var total = res.Content.Headers.ContentLength ?? rel.Size;
        if (total > MaxSize) throw new InvalidDataException("The download is larger than it should be.");
        await using var from = await res.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        var to = new MemoryStream((int)Math.Max(total, 0)); var buffer = new byte[1 << 16];
        while (await from.ReadAsync(buffer, stall.Token).ConfigureAwait(false) is > 0 and var n)
        {
            to.Write(buffer, 0, n);
            if (to.Length > MaxSize) throw new InvalidDataException("The download is larger than it should be.");
            if (total > 0) _percent = (int)Math.Min(100, to.Length * 100 / total);
            stall.CancelAfter(TimeSpan.FromSeconds(30));   // slow is fine, stopped is not
        }
        to.Position = 0;
        return to;
    }

    /// <summary>Windows lets a running exe be renamed, not overwritten. If the new file can't take its place, the old one goes back.</summary>
    private static void Swap(string exe, string fresh)
    {
        var previous = Path.ChangeExtension(exe, null) + PreviousSuffix;
        File.Move(exe, previous, overwrite: true);
        try
        {
            for (var i = 0; ; i++)
                try { File.Move(fresh, exe); break; }
                catch (IOException) when (i < 10) { Thread.Sleep(200); }   // an antivirus may still be reading it
        }
        catch { File.Move(previous, exe); throw; }
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>"v0.26.0", "0.26.0" or "0.26.0.0" as a three-part version; null for anything else.</summary>
    private static Version? Parse(string? s)
        => Version.TryParse(s?.Trim().TrimStart('v', 'V').Split('+', '-')[0], out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
}
