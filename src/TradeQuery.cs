using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Poe2Verlay;

/// <summary>One modifier line of a copied item, in the trade site's wording ("# to maximum Life").</summary>
/// <param name="Tier">From Ctrl+Alt+C ("Tier: 1" = the best); null when the copy has no tiers.</param>
/// <param name="Affix">"Prefix" / "Suffix" from Ctrl+Alt+C, else null.</param>
/// <param name="Low">Lowest possible roll (average of its numbers) from Ctrl+Alt+C ("+59(50-60)"), else null.</param>
/// <param name="High">Highest possible roll, like <paramref name="Low"/>.</param>
internal sealed record TradeMod(string Line, string Key, double[] Values, string Group, int? Tier = null, string? Affix = null,
    double? Low = null, double? High = null);

/// <summary>An item as the game copies it (Ctrl+C or Ctrl+Alt+C), split into what a trade search needs.</summary>
internal sealed partial class TradeItem
{
    public string ItemClass = "", Rarity = "", Name = "";
    public string? BaseType;
    public int? ItemLevel, GemLevel, Quality, AreaLevel;
    public string? UltimatumHint;
    public bool Corrupted, Unidentified, Mirrored, Sanctified;
    public double Armour, Evasion, EnergyShield, Ward, Block, Spirit, AttacksPerSecond, CritChance, ReloadTime, PhysicalDps, ElementalDps;
    public int Sockets;
    /// <summary>Prefixes and suffixes on it, known only from Ctrl+Alt+C (null = plain copy).</summary>
    public int? Prefixes, Suffixes;
    public readonly List<TradeMod> Mods = new();

    static readonly string[] Tags = { "implicit", "rune", "enchant", "crafted", "fractured", "desecrated" };

    public bool IsUnique => Rarity == "Unique";
    public bool IsGem => ItemClass.Contains("Gem", StringComparison.OrdinalIgnoreCase) || Rarity == "Gem";
    /// <summary>"" = not gear: currency, fragments, keys...</summary>
    public string Category => Rarity == "Currency" ? "" : TradeCategories.Of(ItemClass);
    public bool IsArmourPiece => Category.StartsWith("armour.", StringComparison.Ordinal) && Category != "armour.quiver";

    public static TradeItem? Parse(string text)
    {
        var lines = text.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        var sections = new List<List<string>> { new() };
        foreach (var line in lines)
        {
            if (line.StartsWith("--------", StringComparison.Ordinal)) sections.Add(new());
            else if (line.Length > 0) sections[^1].Add(line);
        }

        var item = new TradeItem();
        var header = sections[0];
        var r = header.FindIndex(l => l.StartsWith("Rarity:", StringComparison.Ordinal));
        if (r < 0 || r + 1 >= header.Count) return null;
        item.Rarity = header[r]["Rarity:".Length..].Trim();
        item.Name = header[r + 1];
        if (r + 2 < header.Count) item.BaseType = header[r + 2];
        var cls = header.FirstOrDefault(l => l.StartsWith("Item Class:", StringComparison.Ordinal));
        if (cls != null) item.ItemClass = cls["Item Class:".Length..].Trim();

        var physical = 0.0;
        var elemental = 0.0;
        foreach (var section in sections.Skip(1))
        {
            if (section[0].StartsWith("Requirements", StringComparison.Ordinal)) continue;
            // Ctrl+Alt+C: "{ Desecrated Suffix Modifier "of Calamity" (Tier: 3) — Critical }" describes the lines below it.
            string? headerGroup = null, headerAffix = null;
            int? headerTier = null;
            foreach (var raw in section)
            {
                if (raw.StartsWith('{'))
                {
                    item.Prefixes ??= 0;
                    item.Suffixes ??= 0;
                    var h = ModHeaderRegex().Match(raw);
                    if (h.Success && h.Groups[2].Value == "Prefix") item.Prefixes++;
                    if (h.Success && h.Groups[2].Value == "Suffix") item.Suffixes++;
                    headerGroup = !h.Success ? null : h.Groups[2].Value == "Implicit" || h.Groups[1].Value == "Implicit" ? "implicit"
                        : h.Groups[1].Value is { Length: > 0 } kind ? kind.ToLowerInvariant() : "explicit";
                    headerAffix = h.Success && h.Groups[2].Value is "Prefix" or "Suffix" ? h.Groups[2].Value : null;
                    headerTier = h.Success && int.TryParse(h.Groups[3].Value, out var t) ? t : null;
                    continue;
                }
                var line = RangeRegex().Replace(raw, "$1"); // Ctrl+Alt+C: "+59(50-60)" -> "+59", "+5(4)" -> "+5"
                // "Grants Skill: Level 18 Trinity": the trade site's "skill" stats, valued by the level.
                if (GrantedSkillRegex().Match(line) is { Success: true } g)
                {
                    item.Mods.Add(new TradeMod($"Grants Skill: Level {g.Groups[1].Value} {g.Groups[2].Value}", $"Grants Skill: Level # {g.Groups[2].Value}",
                            new[] { double.Parse(g.Groups[1].Value, CultureInfo.InvariantCulture) }, SkillGroup));
                    continue;
                }
                if (line.StartsWith("Requires", StringComparison.Ordinal) || line.StartsWith("Bonded:", StringComparison.Ordinal)) continue;

                switch (line)
                {
                    case "Corrupted" or "Twice Corrupted": item.Corrupted = true; continue;
                    case "Unidentified": item.Unidentified = true; continue;
                    case "Mirrored": item.Mirrored = true; continue;
                    case "Sanctified": item.Sanctified = true; continue;
                    case "Victorious" or "Cowardly" or "Deadly": item.UltimatumHint = line; continue;
                }

                var colon = line.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0 && Property(item, line[..colon], AugmentedRegex().Replace(line[(colon + 2)..], "").Trim(), ref physical, ref elemental)) continue;

                var group = headerGroup ?? "explicit";
                var body = line;
                foreach (var tag in Tags)
                {
                    var suffix = $" ({tag})";
                    if (!body.EndsWith(suffix, StringComparison.Ordinal)) continue;
                    group = tag;
                    body = body[..^suffix.Length];
                    break;
                }
                // Lines without a number are flavour text or a mod ("Cannot be Frozen"): the trade site's stat list tells.
                var (key, values) = Normalize(body);
                var ranges = RangeRegex().Matches(raw);
                double? low = null, high = null;
                if (ranges.Count > 0)
                {
                    static double N(Group g) => double.Parse(g.Value, CultureInfo.InvariantCulture);
                    low = ranges.Average(m => N(m.Groups[2]));
                    high = ranges.Average(m => m.Groups[3].Success ? N(m.Groups[3]) : N(m.Groups[2]));
                    if (low > high) (low, high) = (high, low);
                }
                item.Mods.Add(new TradeMod(body, key, values, group, headerTier, headerAffix, low, high));
            }
        }

        if (item.AttacksPerSecond > 0)
        {
            item.PhysicalDps = physical * item.AttacksPerSecond;
            item.ElementalDps = elemental * item.AttacksPerSecond;
        }
        return item;
    }

    /// <summary>Known "Name: value" lines. False = not a property (could be a mod with a colon).</summary>
    static bool Property(TradeItem item, string name, string value, ref double physical, ref double elemental)
    {
        double Num() => double.TryParse(NumberRegex().Match(value).Value.TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        if (name.StartsWith("Quality", StringComparison.Ordinal)) // also "Quality (Attribute Modifiers)" on jewellery
        {
            item.Quality = (int)Num();
            return true;
        }
        switch (name)
        {
            case "Item Level": item.ItemLevel = (int)Num(); return true;
            case "Level": if (item.IsGem) item.GemLevel = (int)Num(); return true;
            case "Area Level": item.AreaLevel = (int)Num(); return true;
            case "Armour": item.Armour = Num(); return true;
            case "Evasion Rating": item.Evasion = Num(); return true;
            case "Energy Shield": item.EnergyShield = Num(); return true;
            case "Spirit": item.Spirit = Num(); return true;
            case "Attacks per Second": item.AttacksPerSecond = Num(); return true;
            case "Ward" or "Runic Ward": item.Ward = Num(); return true;
            case "Block chance" or "Block Chance": item.Block = Num(); return true;
            case "Critical Hit Chance": item.CritChance = Num(); return true;
            case "Reload Time": item.ReloadTime = Num(); return true;
            case "Sockets": item.Sockets = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length; return true;
            case "Physical Damage": physical += AverageOfRanges(value); return true;
            case "Fire Damage" or "Cold Damage" or "Lightning Damage" or "Elemental Damage": elemental += AverageOfRanges(value); return true;
            case "Stack Size" or "Number of Trials" or "Chaos Damage" or "Charm Slots" or "Radius" or "Limited to" or "Waystone Tier" or "Rarity" or "Item Class"
                or "Cost & Reservation Multiplier" or "Cast Time" or "Cooldown Time" or "Uses" or "Charges" or "Experience":
                return true;
            default: return false;
        }
    }

    /// <summary>"10-20, 5-30" -> 15 + 17.5.</summary>
    static double AverageOfRanges(string value) => DamageRangeRegex().Matches(value).Sum(m =>
        (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) / 2);

    /// <summary>
    /// "+59 to maximum Energy Shield" -> ("# to maximum Energy Shield", [59]). The trade site drops the + sign and
    /// words a decrease as a negative increase ("10% reduced X" = "#% increased X" with -10).
    /// </summary>
    public static (string Key, double[] Values) Normalize(string line)
    {
        var values = NumberRegex().Matches(line)
            .Select(m => double.Parse(m.Value.TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        var key = NumberRegex().Replace(line, "#");
        if (key.Contains(" reduced ", StringComparison.Ordinal) || key.Contains(" less ", StringComparison.Ordinal))
        {
            key = key.Replace(" reduced ", " increased ").Replace(" less ", " more ");
            values = values.Select(v => -v).ToArray();
        }
        return (key, values);
    }

    [GeneratedRegex(@"[+-]?\d+(?:\.\d+)?")]
    private static partial Regex NumberRegex();

    /// <summary>Groups: the roll, its lowest and highest value ("59(50-60)", "5(4)").</summary>
    [GeneratedRegex(@"(\d+(?:\.\d+)?)\((-?\d+(?:\.\d+)?)(?:-(-?\d+(?:\.\d+)?))?\)")]
    private static partial Regex RangeRegex();

    /// <summary>Groups: kind (Desecrated, Crafted, Fractured, Implicit, Unique...), Prefix/Suffix/Implicit, tier.</summary>
    [GeneratedRegex(@"^\{\s*(?:(Desecrated|Crafted|Fractured|Implicit|Unique|Corrupted|Enchant|Rune|Sanctified)\s+)?(Prefix|Suffix|Implicit)?\s*Modifier[^(}]*(?:\(Tier:\s*(\d+)\))?")]
    private static partial Regex ModHeaderRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)-(\d+(?:\.\d+)?)")]
    private static partial Regex DamageRangeRegex();

    [GeneratedRegex(@"\s*\((augmented|unmet)\)")]
    private static partial Regex AugmentedRegex();

    [GeneratedRegex(@"^Grants Skill: Level (\d+) (.+?)(?:\s+\((?:implicit|enchant|rune|crafted)\))?$")]
    private static partial Regex GrantedSkillRegex();

    /// <summary>Group of "Grants Skill: Level # X" mods, as on the trade site.</summary>
    public const string SkillGroup = "skill";

    /// <summary>
    /// Amulets that grant a skill without reservation (Absent, Lament, Portent; birthed from Wombgifts): worth their
    /// skill and its level first, so the search is on that base.
    /// </summary>
    static readonly string[] SkillAmulets = { "Absent Amulet", "Lament Amulet", "Portent Amulet" };

    public string? SkillAmuletBase =>
        SkillAmulets.FirstOrDefault(b => (BaseType ?? "").Contains(b, StringComparison.Ordinal) || Name.Contains(b, StringComparison.Ordinal));

    /// <summary>The granted skill of a skill amulet, or null.</summary>
    public TradeMod? GrantedSkill => SkillAmuletBase == null ? null : Mods.FirstOrDefault(m => m.Group == SkillGroup);
}

/// <summary>"Item Class: Body Armours" -> the trade site's category "armour.chest".</summary>
internal static class TradeCategories
{
    static readonly (string Class, string Category)[] Map =
    {
        ("Body Armour", "armour.chest"), ("Helmet", "armour.helmet"), ("Glove", "armour.gloves"), ("Boot", "armour.boots"),
        ("Quiver", "armour.quiver"), ("Shield", "armour.shield"), ("Foci", "armour.focus"), ("Focus", "armour.focus"),
        ("Buckler", "armour.buckler"), ("Amulet", "accessory.amulet"), ("Ring", "accessory.ring"), ("Belt", "accessory.belt"),
        ("Claw", "weapon.claw"), ("Dagger", "weapon.dagger"), ("One Hand Sword", "weapon.onesword"), ("One Hand Axe", "weapon.oneaxe"),
        ("One Hand Mace", "weapon.onemace"), ("Spear", "weapon.spear"), ("Flail", "weapon.flail"), ("Two Hand Sword", "weapon.twosword"),
        ("Two Hand Axe", "weapon.twoaxe"), ("Two Hand Mace", "weapon.twomace"), ("Quartersta", "weapon.warstaff"),
        ("Talisman", "weapon.talisman"), ("Crossbow", "weapon.crossbow"), ("Bow", "weapon.bow"), ("Wand", "weapon.wand"),
        ("Sceptre", "weapon.sceptre"), ("Stave", "weapon.staff"), ("Staff", "weapon.staff"), ("Fishing Rod", "weapon.rod"), ("Support Gem", "gem.supportgem"),
        ("Meta Gem", "gem.metagem"), ("Gem", "gem.activegem"), ("Jewel", "jewel"), ("Life Flask", "flask.life"),
        ("Mana Flask", "flask.mana"), ("Charm", "flask.charm"), ("Waystone", "map.waystone"), ("Logbook", "map.logbook"),
        ("Tablet", "map.tablet"), ("Ultimatum", "map.ultimatum"), ("Breachstone", "map.breachstone"), ("Relic", "sanctum.relic"),
    };

    public static string Of(string itemClass)
    {
        foreach (var (cls, category) in Map)
            if (itemClass.Contains(cls, StringComparison.OrdinalIgnoreCase)) return category;
        return "";
    }
}

/// <summary>A copied mod found in the trade site's stat list.</summary>
/// <param name="Ids">Usually one; several when the site has the same wording more than once.</param>
/// <param name="Inverted">The site words it the other way ("10% reduced X" = "#% increased X" with -10).</param>
/// <param name="Values">The mod's numbers the site can filter by (not the fixed ones: "per 10 Dexterity").</param>
internal sealed record StatMatch(IReadOnlyList<string> Ids, bool Inverted, double[] Values);

/// <summary>The trade site's stat ids by wording, per group (explicit, implicit, pseudo...).</summary>
internal sealed partial class TradeStats
{
    /// <param name="Variant">"Local", "Jewel"... when the same wording means different things on different items.</param>
    /// <param name="Fixed">Per number in the text: its value, or null for a "#".</param>
    sealed record Stat(string Id, string Variant, double?[] Fixed);

    readonly Dictionary<string, Dictionary<string, List<Stat>>> _groups = new();

    public int Count { get; private set; }

    public static TradeStats Parse(string json)
    {
        var stats = new TradeStats();
        using var doc = JsonDocument.Parse(json);
        foreach (var group in doc.RootElement.GetProperty("result").EnumerateArray())
        {
            var byText = new Dictionary<string, List<Stat>>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in group.GetProperty("entries").EnumerateArray())
            {
                if (e.TryGetProperty("option", out _)) continue; // "Allocates #" and the like: picked from a list
                if (e.GetProperty("text").GetString() is not { } text || e.GetProperty("id").GetString() is not { } id) continue;
                var variant = VariantRegex().Match(text);
                if (variant.Success) text = text[..variant.Index];
                var key = Key(text);
                if (!byText.TryGetValue(key, out var list)) byText[key] = list = new List<Stat>();
                list.Add(new Stat(id, variant.Groups[1].Value, NumberRegex().Matches(text).Select(m => m.Value.EndsWith('#') ? null : (double?)Number(m.Value)).ToArray()));
                stats.Count++;
            }
            stats._groups[group.GetProperty("id").GetString() ?? ""] = byText;
        }
        return stats;
    }

    /// <summary>
    /// The trade ids of a copied mod. A fractured / crafted / desecrated mod is searched as the plain explicit one, so
    /// items that rolled it normally count too.
    /// </summary>
    public StatMatch? Resolve(string line, string group, string category)
    {
        var groups = group switch
        {
            "implicit" or "corrupted" => new[] { "implicit", "enchant" },
            "enchant" or "rune" or TradeItem.SkillGroup => new[] { group },
            _ => new[] { "explicit", group, "desecrated", "crafted", "fractured" },
        };
        // Where a wording has variants: the one for this kind of item first, then the general one.
        var kind = category.Split('.')[0] switch { "armour" => "Armour", "weapon" => "Weapons", "accessory" => "Jewellery", "jewel" => "Jewel", _ => category switch
        {
            "flask.charm" => "Charm", "flask.life" or "flask.mana" => "Flask", "map.tablet" => "Tablets", _ => "",
        } };
        // Local = changes the item's own numbers: an armour piece's defences, a weapon's attacks. Attack speed on gloves isn't.
        var local = kind == "Armour" && category != "armour.quiver" && DefenceRegex().IsMatch(line) || kind == "Weapons" && !DefenceRegex().IsMatch(line);
        var variants = (local ? new[] { "Local", kind, "", "Global" } : new[] { kind, "", "Global", "Local" }).Distinct();

        var one = line.Contains(" an additional ", StringComparison.Ordinal) ? line.Replace(" an additional ", " 1 additional ", StringComparison.Ordinal) : null;
        var flipped = FlipRegex().Replace(line, m => m.Value switch { "reduced" => "increased", "less" => "more", _ => "faster" });
        foreach (var g in groups.Distinct())
        {
            if (!_groups.TryGetValue(g, out var stats)) continue;
            foreach (var (wording, inverted) in new[] { (line, false), (one, false), (flipped != line ? flipped : null, true) })
            {
                if (string.IsNullOrEmpty(wording) || !stats.TryGetValue(Key(wording), out var found)) continue;
                var numbers = NumberRegex().Matches(wording).Select(m => Number(m.Value)).ToArray();
                var fitting = found.Where(s => s.Fixed.Length == numbers.Length && s.Fixed.Zip(numbers).All(p => p.First == null || Math.Abs(p.First.Value) == Math.Abs(p.Second))).ToList();
                foreach (var variant in variants)
                {
                    // "Grants # additional" before "Grants 1 additional".
                    var best = fitting.Where(s => s.Variant == variant).GroupBy(s => s.Fixed.Count(f => f == null)).OrderByDescending(s => s.Key).FirstOrDefault()?.ToList();
                    if (best == null) continue;
                    return new StatMatch(best.Select(s => s.Id).Distinct().ToList(), inverted, numbers.Where((_, i) => best[0].Fixed[i] == null).ToArray());
                }
            }
        }
        return null;
    }

    /// <summary>Wording without its numbers and plurals ("Has 2 Charm Slots" = "Has # Charm Slot").</summary>
    static string Key(string text) => PluralRegex().Replace(NumberRegex().Replace(BreakRegex().Replace(text, "\n"), "#"), "");
    static double Number(string text) => double.Parse(text.TrimStart('+'), NumberStyles.Float, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"[+-]?(?:\d+(?:\.\d+)?|#)")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"s\b")]
    private static partial Regex PluralRegex();

    [GeneratedRegex(@"\b(?:reduced|less|slower)\b")]
    private static partial Regex FlipRegex();

    [GeneratedRegex(@"Armour|Evasion|Energy Shield|Runic Ward|Block chance")]
    private static partial Regex DefenceRegex();

    [GeneratedRegex(@"\s*\n\s*")]
    private static partial Regex BreakRegex();

    [GeneratedRegex(@" \((Local|Global|Jewellery|Weapons|Armour|Jewel|Charm|Flask|Tablets)\)$")]
    private static partial Regex VariantRegex();
}
