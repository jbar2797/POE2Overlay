using System.Net;

namespace POE2Overlay.App.Web;

/// <summary>
/// Serves the control panel's files (Web/Panel/**), embedded in the exe. Set <c>POE2OVERLAY_PANEL_DIR</c> to that
/// source folder to serve them from disk instead: edit, press Ctrl+R in the panel, no rebuild.
/// Also the price check and regex screens (Web/Tools/**, built elsewhere: tools/round-radar/update.py) under /tools/.
/// </summary>
internal static class PanelAssets
{
    public const string Prefix = "/panel/";
    private const string ResourceRoot = "panel/";

    private static readonly string? DevDir =
        Environment.GetEnvironmentVariable("POE2OVERLAY_PANEL_DIR") is { Length: > 0 } d && Directory.Exists(d) ? Path.GetFullPath(d) : null;

    // MSBuild writes the sub-folder with a backslash, so index the real names by their URL form.
    private static Dictionary<string, string> Index(string root) => typeof(PanelAssets).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(root, StringComparison.Ordinal)).ToDictionary(n => n[root.Length..].Replace('\\', '/'), StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Resources = Index(ResourceRoot), ToolResources = Index("tools/");

    private const string PanelPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; object-src 'none'; frame-ancestors 'none'; base-uri 'none'";
    // The screens show item art from the trade site and poe.ninja, and the regex page opens inside the panel.
    private const string ToolPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: https://web.poecdn.com https://assets.poe.ninja; font-src 'self' data:; object-src 'none'; frame-ancestors 'self'; base-uri 'self'";

    public static bool ServeTool(HttpListenerContext ctx, string name) => ToolResources.TryGetValue(name, out var res) && Send(ctx, name, Resource(res), ToolPolicy);

    /// <summary>Write the file to the response; false when there is no such file (caller sends the 404).</summary>
    public static bool Serve(HttpListenerContext ctx, string name)
    {
        return Read(name) is { } bytes && Send(ctx, name, bytes, PanelPolicy);
    }

    private static bool Send(HttpListenerContext ctx, string name, byte[] bytes, string policy)
    {
        var type = Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".woff2" => "font/woff2",
            ".json" => "application/json; charset=utf-8",
            ".png" => "image/png",
            _ => "application/octet-stream",
        };
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = type;
        ctx.Response.Headers["Cache-Control"] = "no-store";   // an updated exe must never mix with old files
        ctx.Response.Headers["Content-Security-Policy"] = policy;
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Close();
        return true;
    }

    private static byte[]? Read(string name)
    {
        if (DevDir != null)
        {
            var full = Path.GetFullPath(Path.Combine(DevDir, name));
            return full.StartsWith(DevDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(full)
                ? File.ReadAllBytes(full) : null;
        }
        return Resources.TryGetValue(name, out var res) ? Resource(res) : null;
    }

    private static byte[] Resource(string res)
    {
        using var s = typeof(PanelAssets).Assembly.GetManifestResourceStream(res)!;
        var buf = new byte[s.Length];
        s.ReadExactly(buf);
        return buf;
    }
}
