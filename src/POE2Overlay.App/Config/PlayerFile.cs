namespace POE2Overlay.App.Config;

/// <summary>A data file the player can replace with their own: that one while it is there and right, the built-in one otherwise. Changes to it
/// are noticed while the program runs. One thread.</summary>
public sealed class PlayerFile<T>(string path, Func<string, T> parse, Func<T> builtIn) where T : class
{
    private const int LookEveryMs = 2000;
    private T? _own; private DateTime _written; private long _lookAt;

    public T Value
    {
        get
        {
            var now = Environment.TickCount64;
            if (now >= _lookAt) { _lookAt = now + LookEveryMs; Look(); }
            return _own ?? builtIn();
        }
    }

    private void Look()
    {
        var written = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
        if (written == _written) return;
        try { _own = written == default ? null : parse(File.ReadAllText(path)); if (_own != null) Console.WriteLine($"\nUsing your own {Path.GetFileName(path)}"); }
        catch (FormatException ex) { _own = null; Console.Error.WriteLine($"\nYour {Path.GetFileName(path)} has a mistake, the built-in one is used: {ex.Message}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }     // still being saved: look again
        _written = written;
    }
}
