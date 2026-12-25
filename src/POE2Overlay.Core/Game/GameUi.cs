namespace POE2Overlay.Core.Game;

/// <summary>
/// The game's UI tree, with either input. PoE2 rebuilds it when the player changes between mouse and controller: the root stays in
/// <see cref="Poe2Offsets.InGameState.UiRoot"/>, what is below it does not.
///
/// <para>With mouse and keyboard every window is a direct child of the root. With a controller the windows sit a few levels deeper,
/// inside <see cref="Poe2Offsets.ControllerUi.PanelsParent"/>, so <see cref="Find"/> also tries the visible elements below the root.
/// The tree changes as windows open, so that wider search is repeated at most every <see cref="SearchIntervalMs"/>.</para>
///
/// <para>Readers of the same thread share one of these (<see cref="Poe2Live.Ui"/>), so the tree is walked once for all their windows.</para>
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
    private readonly List<nint> _hosts = new();     // the root and the visible elements below it that have children
    private readonly List<nint> _windows = new();   // the same without the root, one level deeper: what FindPanel looks at
    private long _hostsUntil;
    private nint _root;
    private sealed record Mode(nint Root, bool Controller, long Until);
    private volatile Mode? _mode;

    public GameUi(MemoryReader reader) => _reader = reader;

    /// <summary>The root alone: one read, for whoever doesn't care about the input (the render thread, every frame).</summary>
    public nint Root(nint inGameState) => inGameState == 0 ? 0 : Ptr(inGameState + Poe2.InGameState.UiRoot);

    public Active Resolve(nint inGameState)
    {
        var root = Root(inGameState);
        if (root == 0) return default;
        // Checked again now and then: a tree that is still being built has no windows yet, and an address can be reused. No lock: a search
        // that is under way must not hold up who only asks for the input.
        var now = Environment.TickCount64;
        if (_mode is not { } mode || mode.Root != root || now >= mode.Until) _mode = mode = new Mode(root, HasPanelsParent(root), now + SearchIntervalMs);
        return new Active(root, mode.Controller);
    }

    private bool HasPanelsParent(nint root)
    {
        if (!Children(root, out var first, out var n)) return false;
        for (long i = 0; i < n; i++)
        {
            if (!Children(Ptr(first + (nint)(i * 8)), out var inner, out var m)) continue;
            for (long k = 0; k < m && k < 8; k++)
                if (HasName(Ptr(inner + (nint)(k * 8)), Poe2.ControllerUi.PanelsParent)) return true;
        }
        return false;
    }

    // Under 8 characters the text is in the element itself.
    private bool HasName(nint el, string name)
        => el != 0 && _reader.TryReadStruct<int>(el + Poe2.UiElement.Name + 0x10, out var length) && length == name.Length
           && (length < 8 ? el + Poe2.UiElement.Name : Ptr(el + Poe2.UiElement.Name)) is var text && text != 0 && _reader.ReadStringUtf16(text, length) == name;

    /// <summary>The child with this name, visible or not, or 0.</summary>
    public nint ChildNamed(nint parent, string name)
    {
        if (!Children(parent, out var first, out var n)) return 0;
        for (long i = 0; i < n; i++) if (Ptr(first + (nint)(i * 8)) is var el && HasName(el, name)) return el;
        return 0;
    }

    /// <summary>The first non-zero answer of <paramref name="probe"/>, asked about the root and, with a controller, about each visible
    /// element below it (nearest first). <paramref name="key"/> names the window, so that each one has its own search interval.</summary>
    public nint Find(string key, nint inGameState, Func<nint, nint> probe)
    {
        var ui = Resolve(inGameState);
        if (ui.Root == 0) return 0;
        return ui.Controller ? Search(key, ui.Root, _hosts, probe) : probe(ui.Root);
    }

    private nint Search(string key, nint root, List<nint> among, Func<nint, nint> probe)
    {
        lock (_lock)
        {
            var now = Environment.TickCount64;
            if (root != _root) { _root = root; _hostsUntil = 0; _retryAt.Clear(); }
            if (_retryAt.TryGetValue(key, out var at) && now < at) return 0;
            Refresh(root, now);
            foreach (var el in among)
                if (probe(el) is var found && found != 0) return found;
            _retryAt[key] = now + SearchIntervalMs;
            return 0;
        }
    }

    /// <summary>The visible window that <paramref name="match"/> recognises, or 0. With a controller only elements with children are asked
    /// about, each one once.</summary>
    public nint FindPanel(string key, nint inGameState, Func<nint, bool> match)
    {
        var ui = Resolve(inGameState);
        if (ui.Root == 0) return 0;
        // The list is up to one interval old: a window that closed meanwhile doesn't count.
        if (ui.Controller) return Search(key, ui.Root, _windows, el => match(el) && Visible(el) ? el : 0);
        if (!Children(ui.Root, out var first, out var n)) return 0;
        for (long i = 0; i < n; i++)
            if (Ptr(first + (nint)(i * 8)) is var el && el != 0 && Visible(el) && match(el)) return el;
        return 0;
    }

    /// <summary>The visible elements that can be a window: the root's children, or with a controller everything below it that has children.</summary>
    public List<nint> Candidates(nint inGameState)
    {
        var found = new List<nint>(); var ui = Resolve(inGameState);
        if (ui.Root == 0) return found;
        if (ui.Controller)
            lock (_lock)
            {
                if (ui.Root != _root) { _root = ui.Root; _hostsUntil = 0; _retryAt.Clear(); }
                Refresh(ui.Root, Environment.TickCount64);
                found.AddRange(_windows);
            }
        else if (Children(ui.Root, out var first, out var n))
            for (long i = 0; i < n; i++) if (Ptr(first + (nint)(i * 8)) is var el && el != 0 && Visible(el)) found.Add(el);
        return found;
    }

    private void Refresh(nint root, long now) { if (now >= _hostsUntil) { CollectHosts(root); _hostsUntil = now + SearchIntervalMs; } }

    private void CollectHosts(nint root)
    {
        _hosts.Clear(); _windows.Clear();
        var seen = new HashSet<nint> { root };
        var queue = new Queue<(nint El, int Depth)>(); queue.Enqueue((root, 0));
        while (queue.Count > 0 && _hosts.Count < MaxHosts)
        {
            var (el, depth) = queue.Dequeue();
            if (!Children(el, out var first, out var n)) continue;
            if (depth > 0) _windows.Add(el);
            if (depth > MaxDepth) continue;
            _hosts.Add(el);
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
