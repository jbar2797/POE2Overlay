namespace POE2Overlay.Core.Game;

/// <summary>What a problem report says about one entity or window beyond what the radar uses. Slow, so never in a loop. World thread.</summary>
public sealed partial class Poe2Live
{
    /// <param name="IconNow">The map icon the game shows right now; <see cref="EntityDot.IconId"/> is the first one seen.</param>
    /// <param name="States">The first values of its state machine, as they are in memory.</param>
    /// <param name="Targetable">The raw flag, null when it has none.</param>
    public sealed record Inspection(string IconNow, IReadOnlyList<long> States, bool? Targetable, IReadOnlyList<string> Components);

    public Inspection Inspect(nint entity)
    {
        var values = new List<long>();
        var machine = ResolveComponent(entity, "StateMachine");
        if (machine != 0 && Ptr(machine + Poe2.StateMachine.States) is var states && states != 0)
            for (var i = 0; i < 6 && _reader.TryReadStruct<long>(states + i * 8, out var v); i++) values.Add(v);
        return new Inspection(IconNow(entity), values, ReadTargetable(entity, out _, out _), ComponentNames(entity));
    }

    private List<string> ComponentNames(nint entity)
    {
        var names = new List<string>();
        var lookup = Ptr(Ptr(entity + Poe2.Entity.EntityDetailsPtr) + Poe2.EntityDetails.ComponentLookUpPtr);
        if (lookup == 0 || !_reader.TryReadStruct<StdVector>(lookup + Poe2.ComponentLookUp.NameAndIndexBucket, out var bucket) || bucket.First == 0) return names;
        var count = ((long)bucket.Last - (long)bucket.First) / Poe2.ComponentLookUp.EntryStride;
        for (long i = 0; i < count && i < 64; i++)
            if (_reader.ReadStringUtf8(Ptr(bucket.First + (nint)(i * Poe2.ComponentLookUp.EntryStride)), 32) is { Length: > 0 } name) names.Add(name);
        return names;
    }

    public readonly record struct OpenPanel(string Name, float X, float Y, float W, float H);

    /// <summary>The visible elements that may be a window, with the game's own name for each.</summary>
    public List<OpenPanel> OpenPanels(nint inGameState, float winW, float winH)
    {
        var found = new List<OpenPanel>(); var controller = _ui.Resolve(inGameState).Controller;
        foreach (var el in _ui.Candidates(inGameState))
        {
            if (found.Count >= 200) break;
            var name = ReadStdWString(el + Poe2.UiElement.Name);
            if (name.Length == 0 || !TryUiElementRect(el, winW, winH, out var x, out var y, out var w, out var h, rescale: controller)) continue;
            found.Add(new OpenPanel(name, x, y, w, h));
        }
        return found;
    }
}
