"""Rebuilds Assets/GameIcons (minimap.* and temple.*) from the installed game. Run it after a patch that adds map or temple icons.

    npm install --no-save pathofexile-dat     (once, in this folder)
    python regenerate.py ["C:/.../Path of Exile 2"]

The game keeps every map icon in one sheet, 14 columns of 64 px, in the row order of MinimapIcons.dat; the row id is the
name Poe2Live.ReadMinimapIconId reads from memory. The loot-filter shapes are left out (nothing here uses them).
temple.* holds the Temple Console's room and medallion art, named after the TempleRoom / TempleMedal it stands for.
"""
import struct, subprocess, sys, tempfile
from pathlib import Path
from PIL import Image

HERE = Path(__file__).resolve().parent
OUT = HERE.parents[1] / "src/POE2Overlay.App/Assets/GameIcons"
GAME = sys.argv[1] if len(sys.argv) > 1 else "C:/Program Files (x86)/Steam/steamapps/common/Path of Exile 2"
CELL, GAME_COLS, COLS = 64, 14, 32

UI = "Art/Textures/Interface/2D/2DArt/UIImages/InGame/Incursion2/"
TEMPLE = {name: f"{UI}RoomIcons/4K/Icon{art}.dds" for name, art in {
    "Garrison": "Garrison", "Commander": "Commander", "Armoury": "Armoury", "Smithy": "Smithy", "Generator": "Generator", "Spymaster": "ViperSpymaster",
    "LegionBarracks": "ViperLegionBarracks", "TranscendentBarracks": "TranscendentBarracks", "SynthfleshLab": "Synthflesh", "FleshSurgeon": "FleshSurgeon",
    "GolemWorks": "GolemWorks", "AlchemyLab": "AlchemyLab", "Thaumaturge": "Thaumaturge", "CorruptionChamber": "Corruption",
    "SacrificialChamber": "SacrificialChamber", "TreasureVault": "Vault", "Architect": "Architect", "RoyalAccessChamber": "AccessChamber", "Atziri": "Atziri",
    "CurrencyVault": "RewardCurrency", "LineageGemsVault": "RewardGem", "AugmentsVault": "RewardSocketable", "TabletsVault": "RewardTablet",
    "UniquesVault": "RewardUnique", "ExtractionChamber": "RewardExtract", "TerraformingWater": "BiomeWater", "TerraformingMountain": "BiomeMountain",
    "TerraformingGrass": "BiomeGrass", "TerraformingForest": "BiomeForest", "TerraformingSwamp": "BiomeSwamp", "TerraformingDesert": "BiomeDesert"}.items()}
TEMPLE["SacrificeRoom"] = f"{UI}RoomIcons/4K/SacrificeRoom.dds"
TEMPLE |= {name: f"{UI}4K/Medallion{art}.dds" for name, art in {
    "Juatalotli": "PreventDeletionOfRoom", "Hayoxi": "RerollRewardRoom", "Quipolatl": "LevelUpRoom", "Uromoti": "BonusRoom", "Estazunti": "ExtraRewardRoom",
    "Puhuarte": "RerollRemainingRewardRoom", "Zantipi": "RandomWaystoneModifier"}.items()}

with tempfile.TemporaryDirectory() as tmp:
    subprocess.run(["node", HERE / "read-game-files.mjs", GAME, tmp, "Data/Balance/MinimapIcons.datc64", "Art/2DArt/Minimap/Player.dds", *TEMPLE.values()], check=True, cwd=HERE)
    dat = (Path(tmp) / "MinimapIcons.datc64").read_bytes()
    with Image.open(Path(tmp) / "Player.dds") as dds:
        sheet = dds.convert("RGBA")
    temple = {}
    for name, file in TEMPLE.items():
        with Image.open(Path(tmp) / Path(file).name) as dds:
            art = dds.convert("RGBA")
        art = art.crop(art.getchannel("A").point(lambda a: 255 * (a > 24)).getbbox())     # the margins differ from one to the other
        art.thumbnail((CELL - 2, CELL - 2), Image.LANCZOS)
        temple[name] = art

rows = struct.unpack_from("<I", dat)[0]
data = dat.index(b"\xbb" * 8, 4)          # fixed rows, then the marker, then the strings
size = (data - 4) // rows

def text(offset):
    start = end = data + offset
    while dat[end:end + 2] != b"\0\0":
        end += 2
    return dat[start:end].decode("utf-16le")

names = [text(struct.unpack_from("<Q", dat, 4 + i * size)[0]) for i in range(rows)]
assert "Waypoint" in names and rows <= sheet.width // CELL * (sheet.height // CELL), "the table or the sheet changed shape"
keep = [(i, n) for i, n in enumerate(names) if not n.startswith("LootFilter")]
out = Image.new("RGBA", (COLS * CELL, -(-len(keep) // COLS) * CELL))
for k, (i, _) in enumerate(keep):
    x, y = i % GAME_COLS * CELL, i // GAME_COLS * CELL
    out.paste(sheet.crop((x, y, x + CELL, y + CELL)), (k % COLS * CELL, k // COLS * CELL))
OUT.mkdir(parents=True, exist_ok=True)
out.save(OUT / "minimap.png", optimize=True)
(OUT / "minimap.txt").write_text("\n".join(n for _, n in keep) + "\n", encoding="utf-8", newline="\n")
print(f"{len(keep)} icons, {out.width}x{out.height}, {(OUT / 'minimap.png').stat().st_size / 1e6:.1f} MB")

out = Image.new("RGBA", (COLS * CELL, -(-len(temple) // COLS) * CELL))
for k, art in enumerate(temple.values()):
    out.paste(art, (k % COLS * CELL + (CELL - art.width) // 2, k // COLS * CELL + (CELL - art.height) // 2))
out.save(OUT / "temple.png", optimize=True)
(OUT / "temple.txt").write_text("\n".join(temple) + "\n", encoding="utf-8", newline="\n")
print(f"{len(temple)} temple icons, {(OUT / 'temple.png').stat().st_size / 1e3:.0f} KB")
