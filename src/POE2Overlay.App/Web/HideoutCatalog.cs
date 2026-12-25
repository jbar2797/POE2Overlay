using System.Text.Json;

namespace POE2Overlay.App.Web;

/// <summary>
/// Every reward a player hideout can offer, with the amounts that exist ("Divine Orb": 1, 3, 5, 10). Read from the game's reward table on
/// 2026-12-23 (<c>Web/hideout_rewards.json</c>, 1290 rows). Only fills the panel's list: a reward missing here still works in the overlay.
/// </summary>
public static class HideoutCatalog
{
    private static readonly Lazy<Dictionary<string, int[]>> Rewards = new(() =>
    {
        using var s = typeof(HideoutCatalog).Assembly.GetManifestResourceStream("hideout_rewards.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, int[]>>(s)!;
    });

    /// <summary>API (/api/hideout-rewards): name, amounts and what each amount is worth now (null = no price).</summary>
    public static object Json(Func<string, double?> priceOf, Func<double, string?, string> format)
        => new { rewards = Rewards.Value.Select(r => { var ex = priceOf(r.Key); return new { name = r.Key, amounts = r.Value, worth = ex is > 0 ? r.Value.Select(n => format(ex.Value * n, r.Key)) : null }; }) };
}
