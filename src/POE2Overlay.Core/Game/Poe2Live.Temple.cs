namespace POE2Overlay.Core.Game;

public sealed partial class Poe2Live
{
    /// <summary>The open Temple Console. Rects are screen pixels; <see cref="Entry"/> parallels <see cref="Board"/>.</summary>
    public sealed record TempleView(TempleCell[] Board, (float X, float Y)[] Entry, float CellHalfHeight,
        IReadOnlyList<TempleCard> Cards, IReadOnlyList<(float X, float Y, float W, float H)> CardRects, IReadOnlyList<TempleMedallion> Medallions,
        IReadOnlyList<(float X, float Y, float W, float H)> MedallionRects, (float X, float Y, float W, float H) CardsPanel, (float X, float Y, float W, float H) MedallionsPanel);

    private nint _templePanel;

    private static readonly Dictionary<string, TempleRoom> TempleIcons = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IconGarrison"] = TempleRoom.Garrison, ["IconCommander"] = TempleRoom.Commander, ["IconArmoury"] = TempleRoom.Armoury, ["IconSmithy"] = TempleRoom.Smithy,
        ["IconGenerator"] = TempleRoom.Generator, ["IconViperSpymaster"] = TempleRoom.Spymaster, ["IconViperLegionBarracks"] = TempleRoom.LegionBarracks,
        ["IconTranscendentBarracks"] = TempleRoom.TranscendentBarracks, ["IconSynthflesh"] = TempleRoom.SynthfleshLab, ["IconFleshSurgeon"] = TempleRoom.FleshSurgeon,
        ["IconGolemWorks"] = TempleRoom.GolemWorks, ["IconAlchemyLab"] = TempleRoom.AlchemyLab, ["IconThaumaturge"] = TempleRoom.Thaumaturge, ["IconCorruption"] = TempleRoom.CorruptionChamber,
        ["IconSacrificialChamber"] = TempleRoom.SacrificialChamber, ["IconVault"] = TempleRoom.TreasureVault,
    };
    private static readonly Dictionary<string, TempleMedal> TempleMedals = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MedallionPreventDeletionOfRoom"] = TempleMedal.Juatalotli, ["MedallionRerollRewardRoom"] = TempleMedal.Hayoxi, ["MedallionLevelUpRoom"] = TempleMedal.Quipolatl,
        ["MedallionBonusRoom"] = TempleMedal.Uromoti, ["MedallionExtraRewardRoom"] = TempleMedal.Estazunti, ["MedallionRerollRemainingRewardRoom"] = TempleMedal.Puhuarte,
        ["MedallionRandomWaystoneModifier"] = TempleMedal.Zantipi,
    };

    private nint Child(nint el, int i) => ChildSpan(el, out var f, out var n) && i < n ? Ptr(f + i * 8) : 0;

    private bool UiVisible(nint el) => el != 0 && _reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var f) && (f & (1u << Poe2.UiElement.FlagVisibleBit)) != 0;

    /// <summary>Read the Temple Console (null when closed, or when the layout no longer matches: never a guess). The board is the
    /// panel child with 81 cells named "(0, 0)"…"(8, 8)", so it is found by shape, not by a child index that drifts with patches.
    /// World thread.</summary>
    public TempleView? ReadTemple(nint inGameState, float winW, float winH)
    {
        var controller = _ui.Resolve(inGameState).Controller;
        if (!UiVisible(_templePanel) || !IsTemplePanel(_templePanel))
        {
            _templePanel = _ui.FindPanel("temple", inGameState, IsTemplePanel);
            if (_templePanel == 0) return null;
        }
        var panel = _templePanel;
        var board = new TempleCell[TempleRules.Cells]; var at = new (float X, float Y)[TempleRules.Cells];
        var seen = 0; var half = 0f;
        if (!ChildSpan(Child(panel, Poe2.Temple.BoardChild), out var cf, out var cn)) return null;
        for (var k = 0; k < cn; k++)
        {
            var el = Ptr(cf + k * 8);
            if (!_reader.TryReadStruct<int>(el + Poe2.Temple.CellA, out var a) || !_reader.TryReadStruct<uint>(el + Poe2.Temple.CellB, out var bWord)
                || !_reader.TryReadStruct<uint>(el + Poe2.Temple.CellRoom, out var room) || !_reader.TryReadStruct<byte>(el + Poe2.Temple.CellExtra, out var extra)) return null;
            var b = (int)bWord;
            if (a is < 0 or > 8 || b is < 0 or > 8) return null;
            // The game's (a, b) runs from the entrance side; ours has row 0 on Atziri's side.
            var i = (8 - a) * TempleRules.N + b;
            seen++;
            if (TryUiElementRect(el, winW, winH, out var x, out var y, out var w, out var h, rescale: controller)) { at[i] = (x + w / 2, y + h / 2); half = h / 2; }
            byte type = (byte)room, sides = (byte)(room >> 8), tier = (byte)(room >> 16);
            if (type == 0) continue;
            if (type > (byte)TempleRoom.TerraformingDesert) return null;
            board[i] = (TempleRoom)type switch
            {
                // `sides` = every link of the cell; `extra` = the ones a neighbour opened on a closed side of the Path.
                TempleRoom.Path or TempleRoom.PoweredPath or TempleRoom.Entrance => new TempleCell(TempleRoom.Path, (TempleSide)(sides & ~extra & 0x0F)),
                TempleRoom.DeadSpymaster => new TempleCell(TempleRoom.Spymaster, default, Math.Clamp((int)tier, 1, 4), true),
                var r => new TempleCell(r, default, Math.Clamp((int)tier, 1, 4), true),
            };
        }
        if (seen != TempleRules.Cells) return null;
        // The tier in memory is exact, so whatever the neighbours don't explain is a boost.
        var boosts = TempleRules.Boosts(board, 4);
        for (var i = 0; i < board.Length; i++) if (board[i].Boosted && boosts[i] == 0) board[i] = board[i] with { Boosted = false };

        var cardsBox = Child(panel, Poe2.Temple.CardsChild); var medalsBox = Child(panel, Poe2.Temple.MedallionsChild);
        var cards = new List<TempleCard>(); var rects = new List<(float, float, float, float)>();
        if (ChildSpan(Child(cardsBox, 2), out var kf, out var kn) && kn <= 16)
            for (var k = 0; k < kn; k++)
            {
                var el = Ptr(kf + k * 8);
                if (!UiVisible(el) || !_reader.TryReadStruct<uint>(el + Poe2.Temple.CardRoom, out var c)) continue;
                var type = (TempleRoom)(byte)c;
                var known = type is > TempleRoom.None and <= TempleRoom.TerraformingDesert;
                // The card's own text has the last word: a type that doesn't match it is "not recognised", never a wrong room.
                var name = ReadStdWString(Child(el, 3) + Poe2.UiElement.Text);
                if (known && name.Length > 0 && !TempleNames.CardIs(type, name)) known = false;
                cards.Add(new TempleCard(known ? type : TempleRoom.Unknown, type == TempleRoom.Path ? (TempleSide)((c >> 8) & 0x0F) : TempleSide.None, UiVisible(Child(el, 0))));
                TryUiElementRect(el, winW, winH, out var x, out var y, out var w, out var h, rescale: controller);
                rects.Add((x, y, w, h));
            }
        var medallions = new List<TempleMedallion>(); var medalRects = new List<(float, float, float, float)>();
        if (ChildSpan(Child(medalsBox, 2), out var mf, out var mn) && mn <= 12)
            for (var k = 0; k < mn; k++)
                if (Ptr(mf + k * 8) is var el && UiVisible(el))
                {
                    medallions.Add(ReadTempleMedallion(el));
                    TryUiElementRect(el, winW, winH, out var x, out var y, out var w, out var h, rescale: controller);
                    medalRects.Add((x, y, w, h));
                }
        TryUiElementRect(cardsBox, winW, winH, out var px, out var py, out var pw, out var ph, rescale: controller);
        TryUiElementRect(medalsBox, winW, winH, out var qx, out var qy, out var qw, out var qh, rescale: controller);
        return new TempleView(board, at, half, cards, rects, medallions, medalRects, (px, py, pw, ph), (qx, qy, qw, qh));
    }

    private bool IsTemplePanel(nint el)
    {
        if (!ChildSpan(el, out _, out var n) || n is < 12 or > 40) return false;
        var board = Child(el, Poe2.Temple.BoardChild);
        return ChildSpan(board, out var f, out var cells) && cells == TempleRules.Cells && ReadStdWString(Ptr(f) + Poe2.UiElement.Name) == "(0, 0)";
    }

    /// <summary>A medallion element has no readable id: its drawing tells which one it is, and a room icon tells the room of an Uromoti's.</summary>
    private TempleMedallion ReadTempleMedallion(nint el)
    {
        var kind = TempleMedal.Unknown; var room = TempleRoom.None;
        for (var o = Poe2.Temple.MedallionArtFrom; o < Poe2.Temple.MedallionArtTo; o += 8)
        {
            var image = Ptr(el + o); if (image == 0) continue;
            var path = Ptr(image + 8); if (path == 0) continue;
            var s = _reader.ReadStringUtf16(path, 160);
            if (!s.StartsWith("Art/", StringComparison.Ordinal)) continue;
            var file = s[(s.LastIndexOf('/') + 1)..]; var dot = file.IndexOf('.'); if (dot > 0) file = file[..dot];
            if (TempleMedals.TryGetValue(file, out var m)) kind = m;
            else if (TempleIcons.TryGetValue(file, out var r)) room = r;
        }
        return new TempleMedallion(kind, room);
    }
}
