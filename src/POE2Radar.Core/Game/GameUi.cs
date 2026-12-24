namespace POE2Radar.Core.Game;

/// <summary>
/// The UI tree the game is using right now. PoE2 has one root for mouse and keyboard and another for the controller, and only fills
/// the one in use, so a reader tied to <see cref="Poe2Offsets.InGameState.UiRoot"/> sees nothing in controller mode.
///
/// <para>With mouse and keyboard every window is a direct child of the root. With a controller the windows sit a few levels deeper,
/// so <see cref="Find"/> also tries the visible elements below the root. The tree changes as windows open, so that wider search is
/// repeated at most every <see cref="SearchIntervalMs"/>.</para>
/// </summary>
public sealed class GameUi
{
    /// <summary>The root in use (0 = none) and which input it belongs to.</summary>
    public readonly record struct Active(nint Root, bool Controller);

    private const int SearchIntervalMs = 250;
    private const int MaxDepth = 6;
    private const int MaxHosts = 4000;

    private readonly MemoryReader _reader;
    private readonly object _lock = new();   // Poe2Atlas is shared by the world and API threads
    private readonly Dictionary<string, long> _retryAt = new();
    private readonly List<nint> _hosts = new();
    private long _hostsUntil;
    private nint _root;

    public GameUi(MemoryReader reader) => _reader = reader;

    public Active Resolve(nint inGameState)
    {
        if (inGameState == 0) return default;
        var keyboard = Ptr(inGameState + Poe2.InGameState.UiRoot);
        var controller = Ptr(inGameState + Poe2.InGameState.ControllerUiRoot);
        // The slot held an unrelated object in older builds: only an element with children is a UI tree.
        if (controller == 0 || Ptr(controller + Poe2.UiElement.Self) != controller || !Children(controller, out _, out _))
            return new Active(keyboard, false);
        if (keyboard == 0 || !Children(keyboard, out _, out _) || (!Visible(keyboard) && Visible(controller)))
            return new Active(controller, true);
        return new Active(keyboard, false);
    }

    /// <summary>The first non-zero answer of <paramref name="probe"/>, asked about the root and, with a controller, about each visible
    /// element below it (nearest first). <paramref name="key"/> names the window, so that each one has its own search interval.</summary>
    public nint Find(string key, nint inGameState, Func<nint, nint> probe)
    {
        var ui = Resolve(inGameState);
        if (ui.Root == 0) return 0;
        if (!ui.Controller) return probe(ui.Root);
        lock (_lock)
        {
            var now = Environment.TickCount64;
            if (ui.Root != _root) { _root = ui.Root; _hostsUntil = 0; _retryAt.Clear(); }
            if (_retryAt.TryGetValue(key, out var at) && now < at) return 0;
            if (now >= _hostsUntil) { CollectHosts(ui.Root); _hostsUntil = now + SearchIntervalMs; }
            foreach (var host in _hosts)
                if (probe(host) is var found && found != 0) return found;
            _retryAt[key] = now + SearchIntervalMs;
            return 0;
        }
    }

    /// <summary>The visible window that <paramref name="match"/> recognises, or 0.</summary>
    public nint FindPanel(string key, nint inGameState, Func<nint, bool> match) => Find(key, inGameState, host =>
    {
        if (!Children(host, out var first, out var n)) return 0;
        for (long i = 0; i < n; i++)
            if (Ptr(first + (nint)(i * 8)) is var el && el != 0 && Visible(el) && match(el)) return el;
        return 0;
    });

    private void CollectHosts(nint root)
    {
        _hosts.Clear();
        var seen = new HashSet<nint> { root };
        var queue = new Queue<(nint El, int Depth)>(); queue.Enqueue((root, 0));
        while (queue.Count > 0 && _hosts.Count < MaxHosts)
        {
            var (el, depth) = queue.Dequeue();
            if (!Children(el, out var first, out var n)) continue;
            _hosts.Add(el);
            if (depth == MaxDepth) continue;
            for (long i = 0; i < n; i++)
                if (Ptr(first + (nint)(i * 8)) is var child && child != 0 && Visible(child) && seen.Add(child)) queue.Enqueue((child, depth + 1));
        }
    }

    private bool Visible(nint el)
        => _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var f) && (f & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;

    private bool Children(nint el, out nint first, out long n)
    {
        first = Ptr(el + Poe2.UiElement.Children); n = 0;
        if (first == 0 || !_reader.TryReadStruct<nint>(el + Poe2.UiElement.ChildrenEnd, out var last)) return false;
        n = ((long)last - (long)first) / 8;
        return n is > 0 and <= 4000;
    }

    private nint Ptr(nint addr)
    {
        if (!_reader.TryReadStruct<nint>(addr, out var p)) return 0;
        var u = (ulong)p;
        return (u < 0x10000 || u > 0x7FFFFFFFFFFF) ? 0 : p;
    }
}
