using POE2Overlay.Core;

namespace POE2Overlay.Core.Game;

public sealed partial class Poe2Live
{
    /// <summary>A flask on the belt. <paramref name="PerUse"/>: what a drink costs, with the item's mods. <paramref name="Healing"/>: its effect is on the player now, giving life
    /// or mana (a flask that gives everything at once never has one). <paramref name="HealsAtOnce"/>: at least a part of it comes the moment it is drunk.</summary>
    public readonly record struct FlaskState(int Charges, int PerUse, bool Healing, bool HealsAtOnce);

    private readonly (nint Item, long Until, int CostChange, bool AtOnce)[] _flaskMods = new (nint, long, int, bool)[2];    // life, mana

    /// <summary>The life flask, or null when there is none or anything doesn't add up: the item says itself that it is a life flask, and its charges have to
    /// fit the limits of its kind, so a value moved by a patch gives null and not a wrong number. ✓ live 2026-12-25.</summary>
    public FlaskState? ReadLifeFlask(nint areaInstance, nint localPlayer) => ReadFlask(areaInstance, localPlayer, 0, "Metadata/Items/Flasks/FourFlaskLife", "flask_effect_life");

    /// <summary>The mana flask, in the same way. Its place on the belt and its charges are ✓ live 2026-12-25; the name of its effect follows the life flask's and is NOT confirmed live
    /// (<see cref="ManaFlask"/> gets along without it).</summary>
    public FlaskState? ReadManaFlask(nint areaInstance, nint localPlayer) => ReadFlask(areaInstance, localPlayer, 1, "Metadata/Items/Flasks/FourFlaskMana", "flask_effect_mana");

    private FlaskState? ReadFlask(nint areaInstance, nint localPlayer, int cell, string kindPath, string effect)
    {
        var item = FlaskItem(areaInstance, cell, kindPath);
        var charges = item == 0 ? 0 : ResolveComponent(item, "Charges");
        var kind = charges == 0 ? 0 : Ptr(charges + Poe2.ChargesComponent.Kind);
        if (kind == 0 || !_reader.TryReadStruct<int>(charges + Poe2.ChargesComponent.Current, out var now)
            || !_reader.TryReadStruct<int>(kind + Poe2.ChargesComponent.KindMax, out var max) || !_reader.TryReadStruct<int>(kind + Poe2.ChargesComponent.KindPerUse, out var use)) return null;
        // Mods can raise the limit, never several times over.
        return max is <= 0 or > 1000 || use <= 0 || use > max || now < 0 || now > max * 4 ? null
            : new(now, Math.Max(1, use * (100 + FlaskMods(item, cell).CostChange) / 100), HasEffect(localPlayer, effect), FlaskMods(item, cell).AtOnce);
    }

    // Every five seconds: the player can craft on the same flask.
    private (int CostChange, bool AtOnce) FlaskMods(nint item, int cell)
    {
        ref var known = ref _flaskMods[cell];
        if (item == known.Item && Environment.TickCount64 < known.Until) return (known.CostChange, known.AtOnce);
        var (cost, atOnce, found) = (0, false, new List<ItemModFact>());
        if (ResolveComponent(item, "Mods") is var mods and not 0)
            foreach (var at in (int[])[Poe2.ModsComponent.EnchantMods, Poe2.ModsComponent.ImplicitMods, Poe2.ModsComponent.ExplicitMods]) ReadItemMods(mods + at, 'x', found);
        foreach (var mod in found)
        {
            var stats = ItemModTranslator.Shared.StatIdsFor(mod.Id) ?? [];
            for (var i = 0; i < stats.Length; i++)
            {
                if (stats[i] == "local_charges_used_+%" && i < mod.Values.Count) cost += mod.Values[i];
                if (stats[i] is "local_flask_recovers_instantly" or "local_flask_recovery_amount_%_to_recover_instantly" or "local_unique_flask_instantly_recovers_%_maximum_life") atOnce = true;
            }
        }
        cost = Math.Clamp(cost, -90, 200);
        known = (item, Environment.TickCount64 + 5000, cost, atOnce);
        return (cost, atOnce);
    }

    private nint FlaskItem(nint areaInstance, int cell, string kindPath)
    {
        var server = Ptr(areaInstance + Poe2.AreaInstance.ServerDataPtr);
        var player = server == 0 ? 0 : Ptr(Ptr(server + Poe2.ServerData.PlayerServerDataVec));
        if (player == 0 || !_reader.TryReadStruct<StdVector>(player + Poe2.ServerData.PlayerInventoriesVec, out var all)) return 0;
        var count = ((long)all.Last - (long)all.First) / Poe2.ServerData.InvArrayStride;
        if (count is <= 0 or > 1000) return 0;
        for (var i = 0; i < count; i++)
        {
            var entry = all.First + i * Poe2.ServerData.InvArrayStride;
            if (!_reader.TryReadStruct<int>(entry + Poe2.ServerData.InvArrayId, out var id) || id != Poe2.ServerData.FlaskInventory) continue;
            // The first cell is the life flask's; the second one is the mana flask's.
            if (!_reader.TryReadStruct<StdVector>(Ptr(entry + Poe2.ServerData.InvArrayPtr) + Poe2.Inventory.ItemListVec, out var cells) || ((long)cells.Last - (long)cells.First) / 8 <= cell) return 0;
            var item = Ptr(Ptr(cells.First + cell * 8) + Poe2.InventoryItem.Item);
            return item != 0 && ReadMetadata(item).StartsWith(kindPath, StringComparison.Ordinal) ? item : 0;
        }
        return 0;
    }

    /// <summary>Whether an effect (the id of its BuffDefinitions row) is on this entity. "flask_effect_life_not_removed_when_full" and the like are passives, not the effect.</summary>
    private bool HasEffect(nint entity, string id)
    {
        var buffs = ResolveComponent(entity, "Buffs");
        if (buffs == 0 || !_reader.TryReadStruct<StdVector>(buffs + Poe2.BuffsComponent.Effects, out var all)) return false;
        var count = ((long)all.Last - (long)all.First) / 8;
        for (var i = 0; i < count && count <= 500; i++)
            if (Ptr(Ptr(Ptr(all.First + i * 8) + Poe2.BuffsComponent.EffectRow)) is var name and not 0 && _reader.ReadStringUtf16(name, 48) == id) return true;
        return false;
    }
}
