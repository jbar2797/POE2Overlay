using System.Collections.Generic;

namespace POE2Overlay.Core.Game;

/// <summary>
/// Reads the in-game Currency Exchange (Kalguur market) order book so the overlay can show depth + recommend
/// a sell ratio. The panel is a UI element — a direct child of GameUi — holding two inline <c>std::vector</c>
/// headers: <see cref="Poe2Offsets.CurrencyExchange.WantedStockVec"/> ("I Want" side) and
/// <see cref="Poe2Offsets.CurrencyExchange.OfferedStockVec"/> ("I Have" side). Each points to a heap array of
/// stride-0x10 <see cref="StockEntry"/> records. The vector HEADERS are stable inline in the panel; only their
/// begin/end churn as orders fill, so we read them LIVE (no stale-pointer race).
///
/// <para>Layout cross-referenced 1:1 from the PoE1 ExileApi <c>CurrencyExchangePanel</c> (via the user's POEMCP
/// live-eval) and validated live in PoE2 2026-06-29. Ratio = Get/Give (derived, not stored). The final entry
/// of each side is the <c>{Get=0,Give=0,ListedCount=n}</c> "everything-below" rest bucket.</para>
///
/// <para>The panel is resolved STRUCTURALLY — scan GameUi's visible children for one carrying valid stock
/// vectors at both offsets — rather than by a (drift-prone) child index or a non-unique flag fingerprint.
/// Self-healing across patches as long as the two entry offsets hold; re-discover with Research
/// <c>--exchange-panel3</c>.</para>
/// </summary>
public sealed class Poe2CurrencyExchange
{
    private readonly MemoryReader _reader;
    private readonly GameUi _ui;
    private nint _panel; // cached panel element (0 = closed / unresolved)

    /// <param name="ui">The UI tree to share with the other readers of the same thread; null = its own.</param>
    public Poe2CurrencyExchange(MemoryReader reader, GameUi? ui = null) { _reader = reader; _ui = ui ?? new GameUi(reader); }

    /// <summary>One order-book row: amounts the order receives/gives + listed stock. Ratio is Get/Give.</summary>
    public readonly record struct StockEntry(int Get, int Give, int ListedCount)
    {
        public double Ratio => Give != 0 ? Get / (double)Give : 0.0;
        public bool IsRest => Get == 0 && Give == 0; // the "< rest" everything-below bucket
    }

    /// <summary>The two sides of the live book. <see cref="Open"/> is false when the exchange isn't on screen.
    /// <see cref="HaveQty"/> is the "I Have" quantity the user is selling (0 if not readable).</summary>
    public sealed class Book
    {
        public static readonly Book Closed = new(System.Array.Empty<StockEntry>(), System.Array.Empty<StockEntry>(), false, 0, 0);
        public Book(IReadOnlyList<StockEntry> offered, IReadOnlyList<StockEntry> wanted, bool open, int haveQty, nint panel)
        { Offered = offered; Wanted = wanted; Open = open; HaveQty = haveQty; PanelAddr = panel; }
        public IReadOnlyList<StockEntry> Offered { get; }
        public IReadOnlyList<StockEntry> Wanted { get; }
        public bool Open { get; }
        public int HaveQty { get; }
        public nint PanelAddr { get; }   // the panel UI element (for pinning the overlay to its screen rect)
    }

    /// <summary>Read the live book (both sides + the "I Have" quantity) for the currently-open exchange pair.
    /// <see cref="Book.Closed"/> when the panel isn't open. Cheap: resolve the panel (cached) then two small
    /// vector reads + decode + one child-text read.</summary>
    public Book Read(nint inGameState)
    {
        if (_ui.Resolve(inGameState).Controller) return ReadTables(inGameState);
        var panel = ResolvePanel(inGameState);
        if (panel == 0) return Book.Closed;
        var offered = ReadStock(panel + Poe2.CurrencyExchange.OfferedStockVec);
        var wanted = ReadStock(panel + Poe2.CurrencyExchange.WantedStockVec);
        if (offered.Count == 0 && wanted.Count == 0) return Book.Closed;
        return new Book(offered, wanted, true, ReadHaveQty(panel), panel);
    }

    /// <summary>The "I Have" quantity = the integer text of the panel's <see cref="Poe2Offsets.CurrencyExchange.HaveQtyChildIndex"/>
    /// direct child (the count input). 0 when blank / not readable.</summary>
    private int ReadHaveQty(nint panel)
    {
        if (!Children(panel, out var first, out var n)) return 0;
        var idx = Poe2.CurrencyExchange.HaveQtyChildIndex;
        if (idx < 0 || idx >= n) return 0;
        var child = Ptr(first + (nint)(idx * 8));
        if (child == 0) return 0;
        var text = ReadStdWString(child + Poe2.UiElement.Text).Trim();
        return int.TryParse(text, out var q) && q > 0 ? q : 0;
    }

    private string ReadStdWString(nint addr)
    {
        if (!_reader.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 256) return "";
        if (len < 8) return _reader.ReadStringUtf16(addr, len);
        var ptr = Ptr(addr);
        return ptr == 0 ? "" : _reader.ReadStringUtf16(ptr, len);
    }

    // ── the controller's window: another class, without the two vectors ─────────────────────────────

    private nint _tables;

    /// <summary>With a controller the book is what the window writes: a box with two tables, "Available Trades" (what the player can take) and
    /// "Competing Trades", each a title, two headings, a column of ratios and one of stocks. Found by that shape, so in any language.
    /// ✓ live 2026-12-24.</summary>
    private Book ReadTables(nint inGameState)
    {
        if (_tables == 0 || !Shown(_tables) || !IsTables(_tables)) _tables = _ui.FindPanel("exchange tables", inGameState, IsTables);
        if (_tables == 0) return Book.Closed;
        var offered = FromTable(ReadTable(Child(_tables, 0)), available: true);
        var wanted = FromTable(ReadTable(Child(_tables, 1)), available: false);

        // The window is the first thing around the tables with the size of one.
        var window = _tables;
        for (var i = 0; i < 6 && !(Size(window) is { X: >= 600f, Y: >= 600f }); i++) window = Ptr(window + Poe2.UiElement.Parent) is var up && up != 0 ? up : window;
        // Next to the tables, the form: Buying and Selling. The amount being sold is the text of its box.
        var form = Child(Child(Ptr(_tables + Poe2.UiElement.Parent), 0), 0);
        var qty = ParseAmount(TextOf(Child(Child(Child(Child(form, 1), 3), 0), 0)));
        return new Book(offered, wanted, true, qty is > 0 and < int.MaxValue ? (int)qty : 0, window);
    }

    private bool IsTables(nint el) => Children(el, out _, out var n) && n is >= 2 and <= 4 && ReadTable(Child(el, 0)).Count > 0;

    private List<(string Ratio, string Stock)> ReadTable(nint table)
    {
        var rows = new List<(string, string)>();
        if (table == 0 || !Visible(table) || !Children(table, out _, out var parts) || parts is < 5 or > 12) return rows;
        nint ratios = Child(table, 3), stocks = Child(table, 4);
        if (ratios == 0 || stocks == 0 || !Children(ratios, out var r, out var n) || !Children(stocks, out var s, out var m) || n != m || n > 64) return rows;
        for (long i = 0; i < n; i++)
        {
            nint a = Ptr(r + (nint)(i * 8)), b = Ptr(s + (nint)(i * 8));
            if (a != 0 && b != 0 && Visible(a) && Visible(b)) rows.Add((TextOf(a), TextOf(b)));
        }
        return rows.Count > 0 && ParseRatio(rows[0].Item1) is null ? [] : rows;
    }

    /// <summary>The rows as the memory of the mouse's window has them. The text says "bought : sold" and counts the stock in what the listing gives:
    /// for the trades the player can take that is the currency being bought, while <see cref="StockEntry.ListedCount"/> is in the one being sold.
    /// Rows without a plain ratio ("everything below") are left out.</summary>
    public static List<StockEntry> FromTable(IReadOnlyList<(string Ratio, string Stock)> rows, bool available)
    {
        var book = new List<StockEntry>();
        foreach (var (ratio, stock) in rows)
        {
            if (ParseRatio(ratio) is not var (bought, sold) || ParseAmount(stock) is not (> 0 and var count)) continue;
            // The text has two decimals and the entry whole numbers.
            int b = (int)Math.Round(bought * 100), s = (int)Math.Round(sold * 100);
            if (b <= 0 || s <= 0) continue;
            book.Add(available ? new StockEntry(s, b, (int)Math.Clamp(Math.Round(count * sold / bought), 1, int.MaxValue)) : new StockEntry(b, s, (int)Math.Min(count, int.MaxValue)));
        }
        return book;
    }

    /// <summary>" &lt;kalguurlightgrey&gt;{24.75} : &lt;kalguurlightgrey&gt;{1}" to (24.75, 1); null for anything else.</summary>
    public static (double Bought, double Sold)? ParseRatio(string text)
    {
        var plain = System.Text.RegularExpressions.Regex.Replace(text, @"<[^<>]+>\{([^{}]*)\}", "$1").Split(':');
        return plain.Length == 2 && Number(plain[0], out var a) && Number(plain[1], out var b) && a > 0 && b > 0 ? (a, b) : null;
        static bool Number(string t, out double v) => double.TryParse(t.Trim(), System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture, out v);
    }

    private static long ParseAmount(string text) => long.TryParse(text.Trim(), System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;

    private string TextOf(nint el) => el == 0 ? "" : ReadStdWString(el + Poe2.UiElement.Text);
    private nint Child(nint el, int index) => el != 0 && Children(el, out var first, out var n) && index < n ? Ptr(first + index * 8) : 0;
    private System.Numerics.Vector2 Size(nint el) => _reader.TryReadStruct<System.Numerics.Vector2>(el + Poe2.UiElement.SizeW, out var v) ? v : default;

    /// <summary>Visible with everything it is in: a closed window hides itself, not its contents.</summary>
    private bool Shown(nint el)
    {
        for (var i = 0; el != 0 && i < 16; i++) { if (!Visible(el)) return false; el = Ptr(el + Poe2.UiElement.Parent); }
        return true;
    }

    // ── panel resolution (structural; self-healing) ────────────────────────────────────────────────

    private nint ResolvePanel(nint inGameState)
    {
        // Fast path: revalidate the cached panel (still visible + still carries an offered stock vector).
        if (_panel != 0 && Visible(_panel) && IsPanel(_panel))
            return _panel;
        return _panel = _ui.FindPanel("exchange", inGameState, IsPanel);
    }

    /// <summary>Other elements hold vectors at the same two offsets: the controller's button bar and a 57x57 skill icon did (✓ live 2026-12-24),
    /// and the guide showed up out of nowhere with their garbage. So: the size of a window, and two real order books.</summary>
    private bool IsPanel(nint el)
        => _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var w) && _reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var h) && w >= MinSize && h >= MinSize
           && IsStockVec(el + Poe2.CurrencyExchange.OfferedStockVec) && IsStockVec(el + Poe2.CurrencyExchange.WantedStockVec);

    private const int MaxStock = 3_000_000;
    private const float MinSize = 300f;   // interface units (the screen is 1600 high)

    /// <summary>Whether these are the orders of one side: every one with both amounts and a stock, and only the last may be the "everything
    /// below" row. They are sorted by price, and text read as numbers gives stocks of millions.</summary>
    public static bool IsBook(IReadOnlyList<StockEntry> side)
    {
        for (var i = 0; i < side.Count; i++)
        {
            var e = side[i];
            if (e.ListedCount > MaxStock) return false;
            if (i > 1 && !e.IsRest && (side[i - 1].Ratio - side[i - 2].Ratio) * (e.Ratio - side[i - 1].Ratio) < 0) return false;
            if (e.ListedCount <= 0 || !(e.Get > 0 && e.Give > 0) && !(e.IsRest && i > 0 && i == side.Count - 1)) return false;
        }
        return side.Count > 0;
    }

    /// <summary>True when the std::vector at <paramref name="vecAddr"/> is a real stock list: a clean
    /// stride-0x10 array that holds an order book (<see cref="IsBook"/>).</summary>
    private bool IsStockVec(nint vecAddr)
    {
        if (!_reader.TryReadStruct<StdVector>(vecAddr, out var v) || v.First == 0) return false;
        var bytes = (long)v.Last - (long)v.First;
        if (bytes <= 0 || bytes > 0x80000 || bytes % Poe2.CurrencyExchange.EntryStride != 0) return false;
        var count = bytes / Poe2.CurrencyExchange.EntryStride;
        if (count is < 1 or > 5000) return false;
        return IsBook(ReadStock(vecAddr));
    }

    private List<StockEntry> ReadStock(nint vecAddr)
    {
        var result = new List<StockEntry>();
        if (!_reader.TryReadStruct<StdVector>(vecAddr, out var v) || v.First == 0) return result;
        var bytes = (long)v.Last - (long)v.First;
        if (bytes <= 0 || bytes > 0x80000 || bytes % Poe2.CurrencyExchange.EntryStride != 0) return result;
        var count = (int)(bytes / Poe2.CurrencyExchange.EntryStride);
        if (count is < 1 or > 5000) return result;
        for (var k = 0; k < count; k++)
            result.Add(ReadEntry(v.First + (nint)(k * Poe2.CurrencyExchange.EntryStride)));
        return result;
    }

    private StockEntry ReadEntry(nint addr)
    {
        _reader.TryReadStruct<ushort>(addr + Poe2.CurrencyExchange.EntryGet, out var get);
        _reader.TryReadStruct<ushort>(addr + Poe2.CurrencyExchange.EntryGive, out var give);
        _reader.TryReadStruct<int>(addr + Poe2.CurrencyExchange.EntryListedCount, out var listed);
        return new StockEntry(get, give, listed);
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
