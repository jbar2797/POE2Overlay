namespace POE2Overlay.Core.Game;

public sealed partial class Poe2Live
{
    /// <summary>Read a whole item for the price check: identity, levels, quality, sockets and every modifier with its rolls and origin.
    /// Null when it isn't an item any more. Offsets checked on 2026-12-24 against a character import (12 items, 36 modifiers).</summary>
    public ItemFacts? ReadItemFacts(nint item)
    {
        var details = Ptr(item + Poe2.Entity.EntityDetailsPtr); if (details == 0) return null;
        var meta = ReadStdWString(details + Poe2.EntityDetails.Name);
        if (!meta.StartsWith("Metadata/Items/", StringComparison.Ordinal)) return null;
        var (rarity, art, identified, name) = ReadIdentityFromItem(item);
        int Int(string component, int offset) { var c = ResolveComponent(item, component); return c != 0 && _reader.TryReadStruct<int>(c + offset, out var v) ? v : 0; }
        static int In(int v, int max) => v > 0 && v <= max ? v : 0;

        var mods = new List<ItemModFact>(); int ilvl = 0, req = 0;
        var mc = ResolveComponent(item, "Mods");
        if (mc != 0)
        {
            foreach (var (kind, off) in new[] { ('e', Poe2.ModsComponent.EnchantMods), ('i', Poe2.ModsComponent.ImplicitMods), ('x', Poe2.ModsComponent.ExplicitMods) }) ReadItemMods(mc + off, kind, mods);
            _reader.TryReadStruct(mc + Poe2.ModsComponent.ItemLevel, out ilvl); _reader.TryReadStruct(mc + Poe2.ModsComponent.RequiredLevel, out req);
        }
        var bc = ResolveComponent(item, "Base");
        byte flags = 0; if (bc != 0) _reader.TryReadStruct(bc + Poe2.BaseComponent.Flags, out flags);
        var corrupted = (flags & Poe2.BaseComponent.CorruptedBit) != 0;

        var sockets = 0; var runes = new List<string>();
        var sc = ResolveComponent(item, "Sockets");
        if (sc != 0 && _reader.TryReadStruct<StdVector>(sc + Poe2.SocketsComponent.Kinds, out var kinds))
        {
            sockets = (int)Math.Clamp((long)kinds.Last - (long)kinds.First, 0, 8);
            for (var i = 0; i < sockets; i++)
            {
                var d = Ptr(sc + Poe2.SocketsComponent.SocketedItems + i * 8) is var r && r != 0 ? Ptr(r + Poe2.Entity.EntityDetailsPtr) : 0;
                if (d != 0 && ReadStdWString(d + Poe2.EntityDetails.Name) is { Length: > 0 } rune && rune.StartsWith("Metadata/Items/", StringComparison.Ordinal)) runes.Add(rune);
            }
        }
        return new ItemFacts(meta, name ?? "", rarity, art, identified, In(ilvl, 100), In(req, 100), In(Int("Quality", Poe2.QualityComponent.Value), 100), corrupted, sockets, runes, mods,
            Math.Max(1, Int("Stack", Poe2.StackComponent.Count)), GemLevel(Int("SkillGem", Poe2.SkillGemComponent.Level), corrupted ? Int("SkillGem", Poe2.SkillGemComponent.LevelBonus) : 0), corrupted && (flags & Poe2.BaseComponent.TwiceCorruptedBit) != 0);
    }

    private enum ItemKind : byte { None, Item, MapItem }
    private readonly Dictionary<nint, ItemKind> _itemKinds = new();
    private long _itemKindsUntil;

    /// <summary>Whether an item is a tablet or a waystone.</summary>
    public bool IsMapItem(nint item) => KindOf(item) == ItemKind.MapItem;

    /// <summary>What an entity in a slot is. All items of a base share the details object, so the answer is kept with it: a full stash tab asks this
    /// for hundreds of slots at a time. Forgotten every 10 s, because the game can put other details at the same address.</summary>
    private ItemKind KindOf(nint item)
    {
        var details = Ptr(item + Poe2.Entity.EntityDetailsPtr); if (details == 0) return ItemKind.None;
        if (Environment.TickCount64 > _itemKindsUntil) { _itemKinds.Clear(); _itemKindsUntil = Environment.TickCount64 + 10_000; }
        if (_itemKinds.TryGetValue(details, out var known)) return known;
        var kind = ResolveComponent(item, "RenderItem") == 0 ? ItemKind.None : MapItemRater.IsMapItem(ReadStdWString(details + Poe2.EntityDetails.Name)) ? ItemKind.MapItem : ItemKind.Item;
        return _itemKinds[details] = kind;
    }

    /// <summary>The level the game shows: the gem's own levels plus what corruption added or took. The component keeps them apart.</summary>
    private static int GemLevel(int own, int bonus) => own is > 0 and <= 40 ? own + (Math.Abs(bonus) <= 3 ? bonus : 0) : 0;

    /// <summary>The item inside a drop on the ground (0 when <paramref name="entity"/> isn't one).</summary>
    public nint GroundItem(nint entity) => entity != 0 && ResolveComponent(entity, "WorldItem") is var w && w != 0 ? Ptr(w + Poe2.WorldItemComponent.ItemEntity) : 0;

    private void ReadItemMods(nint vector, char kind, List<ItemModFact> into)
    {
        if (!_reader.TryReadStruct<StdVector>(vector, out var v)) return;
        var bytes = (long)v.Last - (long)v.First;
        if (v.First == 0 || bytes <= 0 || bytes % Poe2.ModsComponent.ModArrayStride != 0 || bytes > 32 * Poe2.ModsComponent.ModArrayStride) return;
        for (long at = 0; at < bytes; at += Poe2.ModsComponent.ModArrayStride)
        {
            var rec = v.First + (nint)at; var row = Ptr(rec + Poe2.ModsComponent.ModRecordPtr); var idPtr = row == 0 ? 0 : Ptr(row + Poe2.ModsComponent.ModRecordIdPtr);
            if (idPtr == 0 || _reader.ReadStringUtf16(idPtr, 100) is not { Length: > 2 } id) continue;
            var values = new List<int>();
            if (_reader.TryReadStruct<StdVector>(rec, out var vs) && vs.First != 0)
                for (var i = 0; i < Math.Clamp(((long)vs.Last - (long)vs.First) / 4, 0, 8); i++) if (_reader.TryReadStruct<int>(vs.First + i * 4, out var x)) values.Add(x);
            _reader.TryReadStruct<byte>(rec + Poe2.ModsComponent.ModOrigin, out var origin);
            into.Add(new ItemModFact(kind, id, values, origin is 1 or 2 or 8 ? (ModOrigin)origin : ModOrigin.None));
        }
    }
}
