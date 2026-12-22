using System.Text.RegularExpressions;

namespace Poe2Verlay;

/// <summary>A fixed upgrade that pays: buy <see cref="Count"/> of <see cref="From"/>, reforge up to one <see cref="To"/>.</summary>
internal sealed record ReforgeDeal(PriceEntry From, int Count, PriceEntry To, double Cost, double Profit);

/// <summary>One outcome of a reforge worth well over a roll, and how many rolls one of it pays for.</summary>
internal sealed record ReforgeHit(PriceEntry Entry, string Short, double PaysFor);

/// <summary>
/// What a Reforging Bench roll of this item is worth. GGG doesn't publish the odds, so the numbers don't depend on
/// them: each good outcome says how many rolls one of it pays for when every other roll gives the cheapest outcome
/// (worst case). The "all equally likely" figures are the optimistic side.
/// </summary>
internal sealed record ReforgeOdds(
    string Pool,
    int Outcomes,
    double Cost,
    double Floor,
    IReadOnlyList<ReforgeHit> Hits,
    double EvenValue,
    PriceEntry? CheapestInput);

/// <summary>
/// Reforging Bench, 3 to 1. Fixed upgrades (runes, essences, liquid emotions: three of a tier make one of the next) are
/// sure profits when the prices allow. Catalysts are random: three of the same give one random catalyst, a refined one
/// assumed to give a refined one; their odds aren't published.
/// </summary>
internal static partial class Reforge
{
    static readonly (string Name, Regex Pattern, Func<string, string> Short)[] Pools =
    {
        ("refined catalyst", RefinedCatalystRegex(), n => n["Refined ".Length..^" Catalyst".Length]),
        ("catalyst", CatalystRegex(), n => n[..^" Catalyst".Length]),
    };

    /// <summary>Outcomes count as good from twice the cost of a roll.</summary>
    const double HitFactor = 2;

    public static ReforgeOdds? For(PriceEntry input, PriceDb db)
    {
        foreach (var (name, pattern, shorten) in Pools)
        {
            if (!pattern.IsMatch(input.Name)) continue;
            var pool = db.Entries.Where(e => !e.IsUnique && pattern.IsMatch(e.Name) && e.Divine > 0)
                .GroupBy(e => e.Name).Select(g => g.First()).ToList();
            if (pool.Count < 2 || input.Divine <= 0) return null;

            var cost = 3 * input.Divine;
            var floor = pool.Min(e => e.Divine);
            var hits = pool.Where(e => e.Divine >= HitFactor * cost)
                .OrderByDescending(e => e.Divine)
                .Select(e => new ReforgeHit(e, shorten(e.Name), cost > floor ? (e.Divine - floor) / (cost - floor) : double.PositiveInfinity))
                .ToList();
            // Something people actually sell: at least one trade a day.
            var cheapest = pool.Where(e => e.Volume >= 1).MinBy(e => e.Divine);
            return new ReforgeOdds(name, pool.Count, cost, floor, hits, pool.Average(e => e.Divine), cheapest);
        }
        return null;
    }

    // Fixed 3-to-1 upgrades of the Reforging Bench, from the game data (poe2db "Forge Recipe"): each name is made from
    // three of the one before it. Waystones are left out (not priced by poe.ninja).
    static readonly string[] RuneKinds =
    {
        "Desert", "Glacial", "Storm", "Iron", "Body", "Mind", "Rebirth", "Inspiration", "Stone", "Vision", "Robust", "Adept",
        "Resolve", "Tempered", "Ward", "Charging",
    };

    static readonly string[] EssenceKinds =
    {
        "the Body", "the Mind", "Enhancement", "Abrasion", "Flames", "Ice", "Electricity", "Ruin", "Battle", "Sorcery", "Haste",
        "the Infinite", "Seeking", "Insulation", "Thawing", "Grounding", "Alacrity", "Opulence", "Command",
    };

    static readonly string[] Emotions =
    {
        "Diluted Liquid Ire", "Diluted Liquid Guilt", "Diluted Liquid Greed", "Liquid Paranoia", "Liquid Envy", "Liquid Disgust",
        "Liquid Despair", "Concentrated Liquid Fear", "Concentrated Liquid Suffering", "Concentrated Liquid Isolation",
    };

    static IEnumerable<string[]> Chains()
    {
        foreach (var k in RuneKinds) yield return new[] { $"Lesser {k} Rune", $"{k} Rune", $"Greater {k} Rune" };
        foreach (var k in EssenceKinds) yield return new[] { $"Lesser Essence of {k}", $"Essence of {k}", $"Greater Essence of {k}" };
        yield return Emotions;
    }

    /// <summary>
    /// Every fixed upgrade (one step or several: 9 Fear make 3 Suffering make 1 Isolation) that sells for more than it
    /// costs. Only the item bought and the item sold need trade volume: the steps between are crafted, not traded.
    /// </summary>
    /// <param name="minMargin">Profit over cost: poe.ninja prices are averages, buying costs a bit more and selling gets a bit less.</param>
    public static (List<ReforgeDeal> Deals, int Thin) FixedDeals(PriceDb db, double minVolume, double minProfit = 0.02, double minMargin = 0.15)
    {
        var byName = db.Entries.Where(e => !e.IsUnique && e.Divine > 0).GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.First());
        var deals = new List<ReforgeDeal>();
        var thin = 0;
        foreach (var chain in Chains())
        {
            for (var i = 0; i < chain.Length - 1; i++)
            {
                if (!byName.TryGetValue(chain[i], out var from)) continue;
                var count = 1;
                for (var j = i + 1; j < chain.Length; j++)
                {
                    count *= 3;
                    if (!byName.TryGetValue(chain[j], out var to)) continue;
                    var cost = count * from.Divine;
                    var profit = to.Divine - cost;
                    if (profit < minProfit || profit < cost * minMargin) continue;
                    if (from.Volume < minVolume || to.Volume < minVolume) { thin++; continue; }
                    deals.Add(new ReforgeDeal(from, count, to, cost, profit));
                }
            }
        }
        return (deals.OrderByDescending(d => d.Profit).ToList(), thin);
    }

    /// <summary>Random pools (catalysts): rolled with the cheapest input that trades, when equal odds would pay.</summary>
    public static List<ReforgeOdds> RandomDeals(PriceDb db, double minVolume)
    {
        var list = new List<ReforgeOdds>();
        foreach (var (_, pattern, _) in Pools)
        {
            var input = db.Entries.Where(e => !e.IsUnique && e.Divine > 0 && e.Volume >= minVolume && pattern.IsMatch(e.Name)).MinBy(e => e.Divine);
            if (input != null && For(input, db) is { Hits.Count: > 0 } odds && odds.EvenValue > odds.Cost) list.Add(odds with { CheapestInput = input });
        }
        return list;
    }

    [GeneratedRegex(@"^Refined .+ Catalyst$")]
    private static partial Regex RefinedCatalystRegex();

    [GeneratedRegex(@"^(?!Refined ).+ Catalyst$")]
    private static partial Regex CatalystRegex();
}
