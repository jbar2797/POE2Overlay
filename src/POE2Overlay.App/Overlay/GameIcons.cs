using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using POE2Overlay.Core.Game;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.WIC;

namespace POE2Overlay.App;

/// <summary>An embedded sheet of game art: <c>name.png</c> in cells of <see cref="GameIcons.Cell"/>, <c>name.txt</c> naming them in order.</summary>
public sealed class IconSheet
{
    private readonly string _file;
    private readonly Dictionary<string, int> _index;
    public IReadOnlyList<string> Names { get; }

    public IconSheet(string file)
    {
        _file = file; _pixels = new(Unpack);
        using var s = new StreamReader(Resource(".txt"));
        Names = s.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _index = Names.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i, StringComparer.OrdinalIgnoreCase);
    }

    public bool Has(string? name) => !string.IsNullOrEmpty(name) && _index.ContainsKey(name);
    public int CellOf(string name) => _index.GetValueOrDefault(name, -1);
    public Stream Open() => Resource(".png");

    /// <summary>The unpacked picture, premultiplied BGRA; null when it can't be read (shapes are drawn instead). Unpacking takes a while: it is done
    /// once, ahead of the first frame (<see cref="GameIcons.Preload"/>).</summary>
    public (byte[] Bgra, int Stride)? Pixels => _pixels.Value;
    private readonly Lazy<(byte[], int)?> _pixels;

    private (byte[], int)? Unpack()
    {
        try
        {
            using var factory = new IWICImagingFactory();
            using var s = Open();
            using var decoder = factory.CreateDecoderFromStream(s, DecodeOptions.CacheOnLoad);
            using var frame = decoder.GetFrame(0);
            using var conv = factory.CreateFormatConverter();
            conv.Initialize(frame, Vortice.WIC.PixelFormat.Format32bppPBGRA);
            conv.GetSize(out var w, out var h);
            var stride = (int)w * 4;
            var buf = new byte[stride * (int)h];
            var pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try { conv.CopyPixels(new RectI(0, 0, (int)w, (int)h), (uint)stride, (uint)buf.Length, pin.AddrOfPinnedObject()); }
            finally { pin.Free(); }
            return (buf, stride);
        }
        catch (Exception ex) { Console.Error.WriteLine($"Game icons failed to load (drawing shapes instead): {ex.Message}"); return null; }
    }

    private Stream Resource(string ext) => typeof(IconSheet).Assembly.GetManifestResourceStream($"gameicons/{_file}{ext}")!;
}

/// <summary>
/// The game's own map icons (Assets/GameIcons, rebuilt per patch by tools/game-icons/regenerate.py) and the choice of
/// which one an entity or tile gets. The name of an icon is its MinimapIcons.dat id, the same string
/// <see cref="Poe2Live.ReadMinimapIconId"/> reads from memory, so whatever the game marks on its map gets that exact art;
/// the path table below only covers what the game leaves unmarked.
/// </summary>
public static class GameIcons
{
    public const int Cell = 64, Columns = 32;
    /// <summary>Value of <see cref="Web.DisplayRule.Icon"/> that asks for the drawn shape instead of a game icon.</summary>
    public const string None = "none";

    public static readonly IconSheet Map = new("minimap");
    /// <summary>Temple Console art, named after <see cref="TempleRoom"/> and <see cref="TempleMedal"/>.</summary>
    public static readonly IconSheet Temple = new("temple");

    /// <summary>Icon names in sheet order.</summary>
    public static IReadOnlyList<string> Names => Map.Names;
    private static readonly ConcurrentDictionary<string, string?> ByPath = new(StringComparer.Ordinal);

    public static bool Has(string? name) => Map.Has(name);

    /// <summary>The PNG sheet (also served to the panel's icon picker).</summary>
    public static Stream OpenSheet() => Map.Open();

    /// <summary>Unpacks the pictures, so that the first frame that needs one doesn't have to wait for it.</summary>
    public static void Preload() => _ = (Map.Pixels, Temple.Pixels, AtlasIconCache.Count);

    // First hit wins, so the specific term comes before the general one.
    private static readonly (string Term, string Icon)[] Terms =
    {
        ("StrongBoxes", "Strongbox"), ("Expedition2Encounter", "Expedition2RemnantActive"), ("ExpeditionDetonator", "ExpeditionDetonator"),
        ("Checkpoint", "Checkpoint"), ("Waypoint", "Waypoint"), ("GuildStash", "StashGuild"), ("MiscellaneousObjects/Stash", "StashPlayer"),
        ("TownPortal", "Portal"), ("AreaTransition", "Entrance"), ("QuestChests", "QuestObject"), ("QuestObjects", "QuestObject"),
        ("ReforgingBench", "CraftingBenchIcon"), ("TransmutationBench", "CraftingBenchIcon"), ("MapDevice", "MapDevice"),
        ("Shrine", "ShrineActive"), ("LeagueRitual", "RitualRune"), ("RitualRune", "RitualRune"), ("Breach", "Breach"), ("BrequelInitiator", "Breach"),
        ("EinharQuestMarker", "QuestObject"), ("Monsters/NPC/", "NPC"), ("Essence", "Essence"), ("MiscellaneousObjects/Monolith", "Essence"),
        ("Chests/Abyss", "AbyssChestActive"), ("Abyss/Chests/", "AbyssChestActive"), ("Abyss", "AbyssPitActive"),      // the chests of the Abyssal Depths have no icon of their own
    };
    // Terrain tiles: free-form names, so only the words that say what the place is.
    private static readonly (string Term, string Icon)[] TileTerms =
    {
        ("boss", "ConquerorsBossActive"), ("arena", "ConquerorsBossActive"), ("exit", "Entrance"), ("entrance", "Entrance"),
        ("transition", "Entrance"), ("stairs", "Entrance"), ("treasure", "HeistPathChest"),
    };

    /// <summary>Icon for an entity path or a tile path, or null when nothing fits (caller draws the rule's shape).</summary>
    public static string? ForPath(string path) => ByPath.GetOrAdd(path, static p =>
    {
        foreach (var (term, icon) in Terms) if (p.Contains(term, StringComparison.OrdinalIgnoreCase)) return icon;
        if (!p.Contains("/Terrain/", StringComparison.OrdinalIgnoreCase)) return null;
        var file = Path.GetFileNameWithoutExtension(p);
        foreach (var (term, icon) in TileTerms) if (file.Contains(term, StringComparison.OrdinalIgnoreCase)) return icon;
        // Named places ("TreeOfSouls_01") usually have art under the same name.
        var name = file.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '_');
        return Has(name) ? name : Has(name + "Active") ? name + "Active" : null;
    });

    /// <summary>The icon a live entity draws with; null = use the drawn shape. <paramref name="choice"/> is the matching
    /// rule's <see cref="Web.DisplayRule.Icon"/>: a name, <see cref="None"/>, or null for automatic.</summary>
    public static string? For(in Poe2Live.EntityDot e, string? choice)
    {
        if (choice != null) return Has(choice) ? choice : null;
        if (Has(e.IconId)) return e.IconComplete ? Finished(e.IconId) : e.IconId;
        return e.Category switch
        {
            Poe2Live.EntityCategory.Monster => e.Rarity switch
            {
                Poe2Live.Rarity.Unique => "UniqueMonsterAlive",
                Poe2Live.Rarity.Rare => "RareMonsterAlive",
                _ => null,                       // packs stay as small dots
            },
            Poe2Live.EntityCategory.Npc => "NPC",
            Poe2Live.EntityCategory.Player => null,   // party or stranger is not known here
            Poe2Live.EntityCategory.Transition => "Entrance",
            Poe2Live.EntityCategory.Chest => ForPath(e.Metadata) ?? e.Rarity switch
            {
                Poe2Live.Rarity.Unique => "G5_16_Chest2Active",
                Poe2Live.Rarity.Rare => "HeistPathChest",
                _ => null,
            },
            _ => ForPath(e.Metadata),
        };
    }

    /// <summary>What "automatic" gives a rule, for the panel: the icon most of its matches would draw with (null = the shape).</summary>
    public static string? ForRule(Web.DisplayRule r)
    {
        foreach (var term in r.Match) if (ForPath(r.Categories.Contains("Tile") ? "/Terrain/" + term : term) is { } byPath) return byPath;
        if (r.Match.Count > 0 || r.Categories.Count != 1) return null;
        if (!Enum.TryParse<Poe2Live.EntityCategory>(r.Categories[0], out var cat)) return null;
        var rarity = Enum.TryParse<Poe2Live.Rarity>(r.Rarity, out var q) ? q : Poe2Live.Rarity.NonMonster;
        return For(new Poe2Live.EntityDot(0, 0, default, default, cat, "", 0, 0, false, 0, rarity, false), null);
    }

    /// <summary>The grey version the game swaps to once an encounter is over, when there is one.</summary>
    private static string Finished(string name)
    {
        if (!name.EndsWith("Active", StringComparison.OrdinalIgnoreCase)) return name;
        var stem = name[..^6];
        foreach (var end in new[] { "Inactive", "Deactivated", "Deactive" }) if (Has(stem + end)) return stem + end;
        return name;
    }
}

/// <summary>Game icons as Direct2D bitmaps, resampled once to the exact pixel size asked for (scaling the 64 px art on
/// every frame looks grainy below ~40 px).</summary>
public sealed class GameIconCache(IconSheet art) : IDisposable
{
    private readonly Dictionary<(string, int, bool), ID2D1Bitmap?> _bitmaps = new();

    public unsafe ID2D1Bitmap? Get(ID2D1RenderTarget rt, string name, int size, bool gray = false)
    {
        size = Math.Clamp(size, 8, 128);
        if (_bitmaps.TryGetValue((name, size, gray), out var hit)) return hit;
        ID2D1Bitmap? bmp = null;
        var cell = art.CellOf(name);
        if (cell >= 0 && art.Pixels is var (sheet, stride))
        {
            var px = Resample(sheet, stride, cell % GameIcons.Columns * GameIcons.Cell, cell / GameIcons.Columns * GameIcons.Cell, size);
            if (gray) Gray(px);
            fixed (byte* p = px)
                bmp = rt.CreateBitmap(new SizeI(size, size), (nint)p, (uint)(size * 4),
                    new BitmapProperties(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied)));
        }
        _bitmaps[(name, size, gray)] = bmp;
        return bmp;
    }

    /// <summary>Colour to gray, with the brightest spot of every icon at the same middle gray: a glowing icon would turn white otherwise,
    /// and stand out more than the ones still to do. Premultiplied, so the luminance of the pixel as it is.</summary>
    private static void Gray(byte[] px)
    {
        const int Brightest = 150;
        static int Lum(byte[] a, int i) => (a[i] * 29 + a[i + 1] * 150 + a[i + 2] * 77) >> 8;
        var max = 1;
        for (var i = 0; i < px.Length; i += 4) max = Math.Max(max, Lum(px, i));
        for (var i = 0; i < px.Length; i += 4) px[i] = px[i + 1] = px[i + 2] = (byte)Math.Min(px[i + 3], Lum(px, i) * Brightest / max);
    }

    /// <summary>Catmull-Rom, with the kernel widened when shrinking so every source pixel counts.</summary>
    private static byte[] Resample(byte[] src, int stride, int x0, int y0, int size)
    {
        const int cell = GameIcons.Cell;
        float ratio = (float)cell / size, wide = MathF.Max(1f, ratio), reach = 2f * wide;
        var first = new int[size];
        var weights = new float[size][];
        for (var i = 0; i < size; i++)
        {
            var c = (i + 0.5f) * ratio - 0.5f;
            int a = (int)MathF.Ceiling(c - reach), b = (int)MathF.Floor(c + reach);
            var w = new float[b - a + 1];
            var sum = 0f;
            for (var k = a; k <= b; k++)
            {
                var t = MathF.Abs(k - c) / wide;
                var v = t < 1f ? 1.5f * t * t * t - 2.5f * t * t + 1f : t < 2f ? -0.5f * t * t * t + 2.5f * t * t - 4f * t + 2f : 0f;
                w[k - a] = v; sum += v;
            }
            for (var k = 0; k < w.Length; k++) w[k] /= sum;
            first[i] = a; weights[i] = w;
        }
        var mid = new float[size * cell * 4];
        for (var y = 0; y < cell; y++)
            for (var x = 0; x < size; x++)
                for (var k = 0; k < weights[x].Length; k++)
                {
                    var sx = first[x] + k;
                    if (sx is < 0 or >= cell) continue;      // outside the cell is transparent
                    var o = (y0 + y) * stride + (x0 + sx) * 4;
                    for (var ch = 0; ch < 4; ch++) mid[(y * size + x) * 4 + ch] += src[o + ch] * weights[x][k];
                }
        var dst = new byte[size * size * 4];
        Span<float> acc = stackalloc float[4];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                acc.Clear();
                for (var k = 0; k < weights[y].Length; k++)
                {
                    var sy = first[y] + k;
                    if (sy is < 0 or >= cell) continue;
                    for (var ch = 0; ch < 4; ch++) acc[ch] += mid[(sy * size + x) * 4 + ch] * weights[y][k];
                }
                var alpha = Math.Clamp(acc[3], 0f, 255f);
                var d = (y * size + x) * 4;
                for (var ch = 0; ch < 3; ch++) dst[d + ch] = (byte)MathF.Round(Math.Clamp(acc[ch], 0f, alpha));   // stay premultiplied
                dst[d + 3] = (byte)MathF.Round(alpha);
            }
        return dst;
    }

    public void Dispose()
    {
        foreach (var b in _bitmaps.Values) b?.Dispose();
        _bitmaps.Clear();
    }
}
