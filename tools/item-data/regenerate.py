"""Item tables of the price check, from the community RePoE export (repoe-fork.github.io/poe2). Run after a content patch:
    python tools/item-data/regenerate.py [folder with the .min.json files already downloaded]
Writes src/POE2Overlay.Core/Game/poe2_items.json (bases and mods, see ItemTables.cs) and poe2_mod_stats.json (mod -> stat ids)."""
import json, os, re, sys, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__)); OUT = os.path.join(HERE, "..", "..", "src", "POE2Overlay.Core", "Game")

def load(name):
    if len(sys.argv) > 1: return json.load(open(os.path.join(sys.argv[1], name + ".min.json"), encoding="utf-8"))
    req = urllib.request.Request(f"https://repoe-fork.github.io/poe2/{name}.min.json", headers={"User-Agent": "POE2Overlay"})
    return json.load(urllib.request.urlopen(req, timeout=60))

# RePoE's class -> the "Item Class" line of the game's own item text. A class left out keeps RePoE's name.
PLURAL = {"Ring": "Rings", "Amulet": "Amulets", "Belt": "Belts", "Helmet": "Helmets", "Body Armour": "Body Armours", "Shield": "Shields", "Buckler": "Bucklers", "Focus": "Foci",
          "Quiver": "Quivers", "Wand": "Wands", "Sceptre": "Sceptres", "Staff": "Staves", "Warstaff": "Quarterstaves", "Bow": "Bows", "Crossbow": "Crossbows", "Spear": "Spears",
          "One Hand Mace": "One Hand Maces", "Two Hand Mace": "Two Hand Maces", "One Hand Sword": "One Hand Swords", "Two Hand Sword": "Two Hand Swords", "One Hand Axe": "One Hand Axes",
          "Two Hand Axe": "Two Hand Axes", "Claw": "Claws", "Dagger": "Daggers", "Flail": "Flails", "Talisman": "Talismans", "Trap": "Traps", "TrapTool": "Traps", "Jewel": "Jewels", "LifeFlask": "Life Flasks",
          "ManaFlask": "Mana Flasks", "UtilityFlask": "Charms", "Map": "Waystones", "Relic": "Relics", "SanctumRelic": "Relics", "TowerAugmentation": "Tablets", "StackableCurrency": "Stackable Currency",
          "Active Skill Gem": "Skill Gems", "Support Skill Gem": "Support Gems", "Meta Skill Gem": "Meta Gems", "SoulCore": "Augment", "Omen": "Omen",
          "TowerShield": "Tower Shields", "CrestShield": "Crest Shields", "Targe": "Targes"}
SKIP = {"HiddenItem", "HideoutDoodad", "Microtransaction", "QuestItem", "InstanceLocalItem", "Unarmed", "FishingRod"}
PROPS = ["energy_shield", "evasion", "armour", "block", "physical_damage_min", "physical_damage_max", "attack_time", "critical_strike_chance", "reload_time", "spirit", "movement_speed"]

def clean(t): return re.sub(r"\[([^\]|]*\|)?([^\]]*)\]", r"\2", t)

def main():
    bases, mods = load("base_items"), load("mods")
    # Runes and the like: what each one writes, by the kind of item it is socketed in.
    runes = {k: {c: [clean(x) for x in v.get("stat_text") or []] for c, v in a["categories"].items()} for k, a in load("augments").items()}
    # 2D art -> unique names: the art is how an item says which unique it is, even unidentified.
    uniques = {}
    for u in load("uniques").values():
        art = os.path.splitext(os.path.basename(u["visual_identity"]["dds_file"]))[0]
        if u["name"] not in uniques.setdefault(art, []): uniques[art].append(u["name"])
    b = {}
    for k, v in bases.items():
        if v.get("item_class") in SKIP or not v.get("name") or "DNT" in v["name"]: continue
        p = {}
        for n in PROPS:
            x = (v.get("properties") or {}).get(n)
            if isinstance(x, dict): x = x.get("min")
            if x: p[n] = x
        r = v.get("requirements") or {}
        b[k] = [v["name"], PLURAL.get(v["item_class"], v["item_class"]), v.get("tags") or [], p, [r.get("strength", 0), r.get("dexterity", 0), r.get("intelligence", 0)]]
    # Modifiers with a stat the description table doesn't know keep their finished text ("(5-8)% increased maximum Life").
    known = {i for d in json.load(open(os.path.join(OUT, "poe2_stat_descriptions.json"), encoding="utf-8")) for i in d["ids"]}
    spawns, fams, m, stats, texts = {}, {}, {}, {}, {}
    for k, v in mods.items():
        if v.get("domain") in ("monster", "chest", "watchstone", "area_deprecated") or not v.get("stats"): continue
        gen = {"prefix": "p", "suffix": "s", "unique": "u", "corrupted": "c", "enchantment": "e"}.get(v["generation_type"], "o")
        sp = spawns.setdefault(json.dumps([[w["tag"], int(w["weight"] > 0)] for w in v.get("spawn_weights") or []], separators=(",", ":")), len(spawns))
        fam = fams.setdefault((v["domain"], gen, v["type"]), len(fams))
        m[k] = [gen, v.get("name") or "", v.get("required_level") or 0, fam, sp, [[s["min"], s["max"]] for s in v["stats"]]]
        stats[k] = [s["id"] for s in v["stats"]]
        if v.get("text") and any(s not in known and not s.endswith("_final_from_map") for s in stats[k]): texts[k] = clean(v["text"])
    dump = lambda name, o: open(os.path.join(OUT, name), "w", encoding="utf-8", newline="\n").write(json.dumps(o, ensure_ascii=False, separators=(",", ":")))
    print("bases", len(b), "mods", len(m), "bytes", dump("poe2_items.json", {"bases": b, "spawns": [json.loads(s) for s in spawns], "mods": m, "runes": runes, "uniques": uniques, "texts": texts}))
    old = json.load(open(os.path.join(OUT, "poe2_mod_stats.json"), encoding="utf-8"))
    merged = {**old, **stats}
    print("mod stats", len(old), "->", len(merged), "changed", sum(1 for k in stats if k in old and old[k] != stats[k]), "bytes", dump("poe2_mod_stats.json", merged))

if __name__ == "__main__": main()
