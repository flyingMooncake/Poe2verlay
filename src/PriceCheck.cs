using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Poe2Verlay;

/// <summary>One line of the price check panel: something on the item that can be searched for, with its limits.</summary>
internal sealed class CheckRow
{
    /// <summary>Trade stat id, or "eq:es" for the site's equipment filters. Null = the site can't search for it.</summary>
    public string? Id;
    /// <summary>Several ids with the same wording: any of them.</summary>
    public IReadOnlyList<string> AnyOf = Array.Empty<string>();
    public string Text = "";
    /// <summary>"pseudo", "implicit", "rune", "fractured"... shown next to the text; "" for plain mods.</summary>
    public string Tag = "";
    /// <summary>"P1", "S3" from Ctrl+Alt+C, else how close the roll is to the best one ("87%"), or "".</summary>
    public string Tier = "";
    public double? Value, Min, Max;
    /// <summary>The site counts it the other way round ("reduced" as a negative "increased").</summary>
    public bool Inverted;
    public bool On;
    /// <summary>Behind "more filters": rarely what an item is bought for.</summary>
    public bool Hidden;
    /// <summary>How much it matters for the price; the least important goes first when nothing matches.</summary>
    public double Weight;
    /// <summary>What buyers in general pay for it, whatever the build: ticked too when the first search finds too much.</summary>
    public double Market;
    /// <summary>Unticked (or its min lowered) by the first search because too few items matched with it.</summary>
    public bool Relaxed;
}

/// <summary>
/// What a price check searches for, as ticked in the panel. Built from the copied item: defences and damage at maximum
/// quality (how the site compares them), totals for resistances / life / attributes, then every other mod. The rows
/// that make the price (by grade and build) start ticked, the rest is one click away.
/// </summary>
internal sealed partial class PriceCheck
{
    public required TradeItem Item;
    public ItemGrade? Grade;

    /// <summary>Unique name, base type and category; which of them is used depends on <see cref="ByBase"/>.</summary>
    public string? Name, Base, Category;
    /// <summary>Search this exact base instead of any item of its category.</summary>
    public bool ByBase;
    public string? Rarity;

    public int? ItemLevel, Quality, Sockets;
    public bool ItemLevelOn, QualityOn, SocketsOn;
    /// <summary>null = any, else only (not) corrupted items.</summary>
    public bool? Corrupted;

    public string Status = "available";
    /// <summary>The site's "listed" option ("1day", "1week"...), "" = any time.</summary>
    public string Listed = "";
    /// <summary>Only prices in exalted or divine orbs (leaves out odd-currency price fixers).</summary>
    public bool ExaltedDivineOnly;

    public readonly List<CheckRow> Rows = new();
    readonly Dictionary<string, JsonNode> _misc = new(), _map = new();

    public bool CanSwitchBase => Name == null && Base != null && Category != null;
    public IEnumerable<CheckRow> Ticked => Rows.Where(r => r.On && r.Id != null);

    /// <summary>
    /// Asks for less: unticks the least important stat, at the end lowers the defences / damage a bit. False when
    /// there is nothing left to give up.
    /// </summary>
    public bool Relax()
    {
        var stats = Ticked.Where(r => !r.Id!.StartsWith("eq:", StringComparison.Ordinal)).ToList();
        var properties = Ticked.Where(r => r.Id!.StartsWith("eq:", StringComparison.Ordinal)).ToList();
        if (stats.Count > (properties.Count > 0 ? 0 : 1))
        {
            var least = stats.MinBy(r => (r.Weight, r.Market))!;
            least.On = false;
            least.Relaxed = true;
            return true;
        }
        properties.RemoveAll(r => r.Relaxed || r.Min == null);
        foreach (var r in properties)
        {
            r.Min = Math.Floor(r.Min!.Value * 8.5) / 10;
            r.Relaxed = true;
        }
        return properties.Count > 0;
    }

    /// <summary>What else on the item is worth money: ticked too when the valuable mods alone match too many items.</summary>
    public IReadOnlyList<CheckRow> Extras() => Name != null ? Array.Empty<CheckRow>()
        : Rows.Where(r => !r.On && !r.Hidden && r.Id != null && r.Market >= 5).OrderByDescending(r => r.Market).Take(3).ToList();

    // ---------------------------------------------------------------- the search

    public string ToJson()
    {
        static JsonObject Option(string value) => new() { ["option"] = value };
        static JsonObject AtLeast(double value) => new() { ["min"] = value };
        static JsonObject Limits(CheckRow r)
        {
            var (min, max) = r.Inverted ? (-r.Max, -r.Min) : (r.Min, r.Max);
            var o = new JsonObject();
            if (min != null) o["min"] = min;
            if (max != null) o["max"] = max;
            return o;
        }

        var query = new JsonObject { ["status"] = Option(Status) };
        if (Name != null) query["name"] = Name;
        if (Base != null && (ByBase || Category == null)) query["type"] = Base;

        var type = new JsonObject();
        if (Category != null && query["type"] == null) type["category"] = Option(Category);
        if (Rarity != null) type["rarity"] = Option(Rarity);
        if (ItemLevelOn && ItemLevel is { } ilvl) type["ilvl"] = AtLeast(ilvl);
        if (QualityOn && Quality is { } quality) type["quality"] = AtLeast(quality);

        var equipment = new JsonObject();
        if (SocketsOn && Sockets is { } sockets) equipment["rune_sockets"] = AtLeast(sockets);
        var and = new JsonArray();
        var groups = new JsonArray { new JsonObject { ["type"] = "and", ["filters"] = and } };
        foreach (var r in Ticked)
        {
            if (r.Id!.StartsWith("eq:", StringComparison.Ordinal))
            {
                equipment[r.Id[3..]] = Limits(r);
            }
            else if (r.AnyOf.Count > 1)
            {
                var any = new JsonArray();
                foreach (var id in r.AnyOf) any.Add(new JsonObject { ["id"] = id, ["value"] = Limits(r) });
                groups.Add(new JsonObject { ["type"] = "count", ["value"] = AtLeast(1), ["filters"] = any });
            }
            else
            {
                and.Add(new JsonObject { ["id"] = r.Id, ["value"] = Limits(r) });
            }
        }
        query["stats"] = groups;

        var misc = new JsonObject();
        foreach (var (k, v) in _misc) misc[k] = v.DeepClone();
        if (Corrupted is { } c) misc["corrupted"] = Option(c ? "true" : "false");
        var map = new JsonObject();
        foreach (var (k, v) in _map) map[k] = v.DeepClone();
        var trade = new JsonObject { ["collapse"] = Option("true") }; // one listing per seller
        if (Listed.Length > 0) trade["indexed"] = Option(Listed);
        if (ExaltedDivineOnly) trade["price"] = Option("exalted_divine");

        var filters = new JsonObject();
        foreach (var (name, group) in new[] { ("type_filters", type), ("equipment_filters", equipment), ("misc_filters", misc), ("map_filters", map), ("trade_filters", trade) })
            if (group.Count > 0) filters[name] = new JsonObject { ["filters"] = group };
        query["filters"] = filters;
        return new JsonObject { ["query"] = query, ["sort"] = new JsonObject { ["price"] = "asc" } }.ToJsonString();
    }

    // ---------------------------------------------------------------- building it from an item

    /// <param name="baseOf">Base type in a magic item's name ("Hale Sapphire Ring of X" -> "Sapphire Ring").</param>
    /// <param name="grade">Graded magic / rare item: its valuable mods start ticked.</param>
    public static PriceCheck Create(TradeItem item, TradeStats stats, BuildProfile? build, AppSettings s, Func<string, string?> baseOf, ItemGrade? grade)
    {
        var check = new PriceCheck { Item = item, Grade = grade, Status = string.IsNullOrEmpty(s.TradeStatus) ? "available" : s.TradeStatus };

        if (item.ItemClass.Contains("Ultimatum", StringComparison.OrdinalIgnoreCase))
        {
            check.Base = item.Name;
            if (item.UltimatumHint != null) check._map["ultimatum_hint"] = new JsonObject { ["option"] = item.UltimatumHint };
            if (item.AreaLevel is { } area) check._misc["area_level"] = new JsonObject { ["min"] = area };
            return check;
        }
        if (item.IsGem)
        {
            check.Base = item.BaseType ?? item.Name;
            if (item.GemLevel is { } level) check._misc["gem_level"] = new JsonObject { ["min"] = level };
            check.Corrupted = item.Corrupted;
            check.Quality = item.Quality;
            check.QualityOn = item.Quality >= 20;
            return check;
        }

        var category = item.Category;
        var gear = category.Length > 0 && !category.StartsWith("map.", StringComparison.Ordinal) && category != "sanctum.relic";
        check.Corrupted = item.Corrupted ? null : false; // buyers of a clean item don't want a corrupted one
        if (!item.Mirrored) check._misc["mirrored"] = new JsonObject { ["option"] = "false" };
        if (item.Sockets > 0) check.Sockets = item.Sockets;
        if (item.Quality > 20) check.Quality = item.Quality;

        if (item.IsUnique)
        {
            if (item.Unidentified || item.BaseType == null) check.Base = item.BaseType ?? item.Name;
            else { check.Name = item.Name; check.Base = item.BaseType; }
            check.ByBase = true;
            check.Rarity = "unique";
            new RowBuilder(check, stats, build, s).AddUnique();
            return check;
        }

        check.Base = item.SkillAmuletBase ?? (item.Rarity == "Magic" ? baseOf(item.Name) ?? item.Name : item.BaseType ?? item.Name);
        if (gear)
        {
            check.Category = category;
            check.ItemLevel = item.ItemLevel is { } ilvl ? Math.Min(ilvl, 82) : null; // no mod needs more than 82
            // The base decides what can roll on a jewel, and which skills a skill amulet can grant.
            check.ByBase = item.SkillAmuletBase != null || category == "jewel" || category.StartsWith("flask.", StringComparison.Ordinal);
        }
        if (item.Rarity == "Normal" && gear && item.SkillAmuletBase == null)
        {
            // A white base: what matters is the base and its item level (crafting).
            check.ByBase = true;
            check.Rarity = "normal";
            check.ItemLevelOn = true;
            check.SocketsOn = item.Sockets > 2;
            check.QualityOn = check.Quality != null;
            return check;
        }
        if (gear || item.Rarity is "Rare" or "Magic") check.Rarity = "nonunique";
        new RowBuilder(check, stats, build, s).AddAll();
        return check;
    }

    /// <summary>Importance of a stat for the price, scaled by the build when one is set.</summary>
    static double WeightFor(string key, BuildProfile? build)
    {
        var weight = 3.0;
        foreach (var (pattern, w) in Importance)
        {
            if (!pattern.IsMatch(key)) continue;
            weight = w;
            break;
        }
        if (build == null) return weight;

        var minionStat = key.Contains("Minion", StringComparison.Ordinal) || key.Contains("Allies in your Presence", StringComparison.Ordinal) ||
                         key.Contains("Command", StringComparison.Ordinal) || key.Contains("Puppet Master", StringComparison.Ordinal);
        if (build.Minion && minionStat) weight *= 1.6;
        else if (build.Minion && key.Contains("Attack", StringComparison.Ordinal)) weight *= 0.4;
        else if (build.Minion && key.Contains("Spell", StringComparison.Ordinal)) weight *= 0.6;
        if (build.ChaosInoculation && key.Contains("maximum Life", StringComparison.Ordinal)) weight = 0;
        if (build.EnergyShield && key.Contains("Energy Shield", StringComparison.Ordinal)) weight *= 1.3;
        if (build.Rarity && key.Contains("Rarity of Items", StringComparison.Ordinal)) weight *= 1.5;
        if (build.GearStats.Contains(key)) weight *= 1.3;
        return weight;
    }

    /// <summary>Base importance per kind of stat, first match wins.</summary>
    static readonly (Regex Pattern, double Weight)[] Importance =
    {
        (new(@"Level of all .*(Skills|Gems)"), 10),
        (new(@"^Minions deal #% increased Damage$|^Allies in your Presence deal #% increased Damage$"), 9),
        (new(@"Movement Speed"), 9),
        (new(@"Spirit"), 8),
        (new(@"Puppet Master"), 8),
        (new(@"Critical"), 7),
        (new(@"increased (Cast|Attack|Skill) Speed"), 7),
        (new(@"maximum (Life|Energy Shield)$"), 7),
        (new(@"increased .*Damage"), 7),
        (new(@"Cooldown Recovery|Command Skill"), 6),
        (new(@"Rarity of Items"), 6),
        (new(@"^Minions |Allies in your Presence"), 5),
        (new(@"Adds # to # .*Damage"), 5),
        (new(@"Strength|Dexterity|Intelligence|all Attributes"), 3),
        (new(@"Mana|Regenerat|Leech|Accuracy|Stun|Light Radius|Thorns|Gold|Killed|Charm|Flask|Rally|Recoup"), 2),
    };

    /// <summary>Mods already counted in an armour piece's defences.</summary>
    [GeneratedRegex(@"^# to (Armour|Evasion Rating|maximum Energy Shield|maximum Runic Ward)$|^#% increased (Armour|Evasion Rating|Energy Shield|Runic Ward|Block chance|Armour and Evasion|Armour and Energy Shield|Evasion and Energy Shield|Armour, Evasion and Energy Shield)$")]
    private static partial Regex LocalDefence();

    /// <summary>Mods already counted in a weapon's damage per second, speed and crit.</summary>
    [GeneratedRegex(@"^Adds # to # (Physical|Fire|Cold|Lightning) Damage$|^#% increased (Physical Damage|Attack Speed|Critical Hit Chance)$|^#% to Critical Hit Chance$")]
    private static partial Regex LocalAttack();

    [GeneratedRegex(@"^#% to ((?:all Elemental|All|Fire|Cold|Lightning|Chaos)(?: and (?:Fire|Cold|Lightning|Chaos))?) Resistances?$")]
    private static partial Regex Resistance();

    [GeneratedRegex(@"^# to (all Attributes|(?:Strength|Dexterity|Intelligence)(?: and (?:Strength|Dexterity|Intelligence))?)$")]
    private static partial Regex Attribute();

    sealed class RowBuilder
    {
        readonly PriceCheck _check;
        readonly TradeItem _item;
        readonly TradeStats _stats;
        readonly BuildProfile? _build;
        readonly AppSettings _s;
        readonly double _share;
        /// <summary>The mods that make the item's grade; null = not graded, everything can count.</summary>
        readonly Dictionary<TradeMod, double>? _valuable;
        readonly Dictionary<CheckRow, TradeMod> _from = new();

        public RowBuilder(PriceCheck check, TradeStats stats, BuildProfile? build, AppSettings s)
        {
            (_check, _item, _stats, _build, _s) = (check, check.Item, stats, build, s);
            _share = Math.Clamp(s.TradeMinPercent, 50, 100) / 100.0;
            _valuable = check.Grade?.Valuable.ToDictionary(v => v.Mod, v => v.Weight);
        }

        bool Attacks => _item.AttacksPerSecond > 0;
        bool Wanted(Func<string, bool> test) => _valuable == null || _valuable.Keys.Any(m => test(m.Key));

        /// <summary>
        /// The least a search asks for: the set share of the value. Small whole numbers (skill levels, +1 projectile)
        /// stay as they are: 4 levels is not 5.
        /// </summary>
        double Least(double v)
        {
            if (v is > 0 and <= 10 && v == Math.Floor(v)) return v;
            var least = v - Math.Abs(v) * (1 - _share);
            return Math.Abs(v) >= 10 ? Math.Floor(least) : Math.Floor(least * 10 + 1e-9) / 10;
        }

        CheckRow Row(string id, string text, double value, string tag = "", bool hidden = false) =>
            new() { Id = id, Text = text, Value = value, Min = Least(value), Tag = tag, Hidden = hidden };

        static string Num(double v) => Fmt.Number(Math.Round(v, Math.Abs(v) >= 10 ? 0 : 2));

        // ------------------------------------------------ magic and rare items

        public void AddAll()
        {
            var used = new HashSet<TradeMod>();
            AddDefences(used);
            AddDamage(used);
            AddTotals(used);
            AddMods(used);
            AddEmptyAffixes();
            TickBest();
        }

        /// <summary>
        /// A property as the site compares it: at 20% quality (or more if it has it). Corrupted and mirrored items
        /// can't get more quality, so they count as they are.
        /// </summary>
        double AtMaxQuality(double value)
        {
            var now = _item.Quality ?? 0;
            var best = _item.Corrupted || _item.Mirrored ? now : Math.Max(20, now);
            return value / (1 + now / 100.0) * (1 + best / 100.0);
        }

        void AddDefences(HashSet<TradeMod> used)
        {
            if (!_item.IsArmourPiece) return;
            foreach (var m in _item.Mods.Where(m => LocalDefence().IsMatch(m.Key))) used.Add(m);
            var on = Wanted(LocalDefence().IsMatch);
            foreach (var (id, name, value) in new[]
                     { ("es", "Energy Shield", _item.EnergyShield), ("ar", "Armour", _item.Armour), ("ev", "Evasion", _item.Evasion), ("ward", "Runic Ward", _item.Ward) })
            {
                if (value <= 0) continue;
                var total = AtMaxQuality(value);
                var row = Row("eq:" + id, $"{name}: {Num(total)}", total);
                var enough = total >= (id is "es" or "ward" ? 40 : 100);
                row.On = on && enough;
                row.Market = enough ? 8 : 0;
                _check.Rows.Add(row);
            }
            if (_item.Block > 0) _check.Rows.Add(Row("eq:block", $"Block: {Num(_item.Block)}%", _item.Block, hidden: true));
        }

        void AddDamage(HashSet<TradeMod> used)
        {
            if (Attacks)
            {
                foreach (var m in _item.Mods.Where(m => LocalAttack().IsMatch(m.Key))) used.Add(m);
                var on = Wanted(LocalAttack().IsMatch);
                var physical = AtMaxQuality(_item.PhysicalDps);
                var total = physical + _item.ElementalDps;
                var both = physical > 0 && _item.ElementalDps > 0;
                if (both)
                {
                    var row = Row("eq:dps", $"Total DPS: {Num(total)}", total);
                    row.On = on && total >= 20;
                    _check.Rows.Add(row);
                }
                foreach (var (id, name, value) in new[] { ("pdps", "Physical DPS", physical), ("edps", "Elemental DPS", _item.ElementalDps) })
                {
                    if (value <= 0) continue;
                    var main = value / total >= 0.67; // what the weapon is bought for, not a small extra
                    var row = Row("eq:" + id, $"{name}: {Num(value)}", value, hidden: value / total < 0.15);
                    row.On = on && main && value >= 20;
                    _check.Rows.Add(row);
                }
                _check.Rows.Add(Row("eq:aps", $"Attacks per Second: {Num(_item.AttacksPerSecond)}", _item.AttacksPerSecond));
                if (_item.CritChance > 0) _check.Rows.Add(Row("eq:crit", $"Critical Hit Chance: {Num(_item.CritChance)}%", _item.CritChance));
                if (_item.ReloadTime > 0)
                    _check.Rows.Add(new CheckRow { Id = "eq:reload_time", Text = $"Reload Time: {Num(_item.ReloadTime)}", Value = _item.ReloadTime, Max = _item.ReloadTime, Hidden = true });
            }
            if (_item.Spirit > 0 && _item.Category == "weapon.sceptre")
            {
                foreach (var m in _item.Mods.Where(m => m.Key is "#% increased Spirit" or "# to Spirit")) used.Add(m);
                var row = Row("eq:spirit", $"Spirit: {Num(_item.Spirit)}", _item.Spirit);
                row.On = Wanted(k => k.Contains("Spirit", StringComparison.Ordinal));
                _check.Rows.Add(row);
            }
        }

        /// <summary>The site's totals over the whole item, implicits and runes included.</summary>
        void AddTotals(HashSet<TradeMod> used)
        {
            double fire = 0, cold = 0, lightning = 0, chaos = 0, str = 0, dex = 0, intel = 0, life = 0, mana = 0, es = 0, esPercent = 0, speed = 0;
            bool onlyBase = true, lifeMod = false, manaMod = false;
            foreach (var m in _item.Mods)
            {
                if (used.Contains(m) || m.Values.Length == 0) continue;
                var v = m.Values[0];
                if (Resistance().Match(m.Key) is { Success: true } res)
                {
                    var kinds = res.Groups[1].Value;
                    var all = kinds.StartsWith("all", StringComparison.OrdinalIgnoreCase);
                    if (all || kinds.Contains("Fire", StringComparison.Ordinal)) fire += v;
                    if (all || kinds.Contains("Cold", StringComparison.Ordinal)) cold += v;
                    if (all || kinds.Contains("Lightning", StringComparison.Ordinal)) lightning += v;
                    if (kinds is "All" || kinds.Contains("Chaos", StringComparison.Ordinal)) chaos += v;
                    if (m.Group is not ("implicit" or "rune" or "enchant")) onlyBase = false;
                }
                else if (Attribute().Match(m.Key) is { Success: true } attribute)
                {
                    var kinds = attribute.Groups[1].Value;
                    if (kinds is "all Attributes" || kinds.Contains("Strength", StringComparison.Ordinal)) str += v;
                    if (kinds is "all Attributes" || kinds.Contains("Dexterity", StringComparison.Ordinal)) dex += v;
                    if (kinds is "all Attributes" || kinds.Contains("Intelligence", StringComparison.Ordinal)) intel += v;
                }
                else if (m.Key == "# to maximum Life") { life += v; lifeMod = true; }
                else if (m.Key == "# to maximum Mana") { mana += v; manaMod = true; }
                else if (m.Key == "# to maximum Energy Shield") es += v;
                else if (m.Key == "#% increased maximum Energy Shield") esPercent += v;
                else if (m.Key == "#% increased Movement Speed") speed += v;
                else continue;
                used.Add(m);
            }

            void Total(string id, string text, double value, double weight, double market = 0, bool hidden = false)
            {
                if (value <= 0) return;
                _check.Rows.Add(new CheckRow
                {
                    Id = "pseudo.pseudo_" + id, Text = string.Format(CultureInfo.InvariantCulture, text, Num(value)), Value = value, Min = Least(value),
                    Tag = "total", Weight = weight, Market = market, Hidden = hidden,
                });
            }

            double OfTotal(string key) => _valuable == null || _valuable.Keys.Any(m => m.Key == key) ? WeightFor(key, _build) : 0;
            var resistance = _valuable == null ? (onlyBase ? 0 : 5 * (_build?.UnderCap.Count > 0 ? 1.6 : 1))
                : _valuable.FirstOrDefault(p => p.Key.Group == ItemGrader.TotalResistanceGroup).Value;
            Total("increased_movement_speed", "{0}% increased Movement Speed", speed, OfTotal("#% increased Movement Speed"), speed >= 15 ? 9 : 0);
            // Strength gives life and intelligence mana: the site's totals count that too.
            if (lifeMod) Total("total_life", "+{0} total maximum Life", life + 2 * str, life >= 20 ? OfTotal("# to maximum Life") : 0, life >= 40 ? 7 : 0);
            Total("total_energy_shield", "+{0} total maximum Energy Shield", es, OfTotal("# to maximum Energy Shield"), es >= 25 ? 6 : 0);
            Total("increased_energy_shield", "{0}% total increased maximum Energy Shield", esPercent, OfTotal("#% increased maximum Energy Shield"), esPercent >= 15 ? 7 : 0);
            Total("total_elemental_resistance", "+{0}% total Elemental Resistance", fire + cold + lightning, fire + cold + lightning >= 20 ? resistance : 0, fire + cold + lightning >= 25 ? 6.5 : 0);
            Total("total_chaos_resistance", "+{0}% total to Chaos Resistance", chaos, chaos >= 10 ? resistance : 0, chaos >= 10 ? 5.5 : 0);
            var kindsOfRes = new[] { fire, cold, lightning }.Count(v => v > 0);
            if (kindsOfRes > 0)
            {
                Total("total_fire_resistance", "+{0}% total to Fire Resistance", fire, 0, hidden: true);
                Total("total_cold_resistance", "+{0}% total to Cold Resistance", cold, 0, hidden: true);
                Total("total_lightning_resistance", "+{0}% total to Lightning Resistance", lightning, 0, hidden: true);
            }
            if (manaMod) Total("total_mana", "+{0} total maximum Mana", mana + 2 * intel, 0);
            if (str > 0 && str == dex && dex == intel)
            {
                Total("total_all_attributes", "+{0} total to all Attributes", str, 0);
            }
            else
            {
                Total("total_strength", "+{0} total to Strength", str, 0);
                Total("total_dexterity", "+{0} total to Dexterity", dex, 0);
                Total("total_intelligence", "+{0} total to Intelligence", intel, 0);
            }
        }

        void AddMods(HashSet<TradeMod> used)
        {
            var mods = _item.Mods.Where(m => !used.Contains(m)).ToList();
            for (var i = 0; i < mods.Count; i++)
            {
                var mod = mods[i];
                if (mod.Group == TradeItem.SkillGroup)
                {
                    AddSkill(mod);
                    continue;
                }
                var row = ModRow(mod);
                // Mods that the site writes on several lines.
                for (var more = 1; row.Id == null && more <= 4 && i + more < mods.Count && mods[i + more].Group == mod.Group; more++)
                {
                    var parts = mods.GetRange(i, more + 1);
                    var whole = mod with
                    {
                        Line = string.Join('\n', parts.Select(m => m.Line)), Values = parts.SelectMany(m => m.Values).ToArray(),
                        Low = parts.Select(m => m.Low).FirstOrDefault(v => v != null), High = parts.Select(m => m.High).FirstOrDefault(v => v != null),
                    };
                    if (ModRow(whole) is not { Id: not null } joined) continue;
                    row = joined;
                    i += more;
                    break;
                }
                if (row.Id == null && mod.Values.Length == 0) continue; // flavour text

                // The same stat from a prefix and a suffix (rarity...): one row, summed, as the site counts it.
                var same = row.Id == null ? null : _check.Rows.FirstOrDefault(r => r.Id == row.Id);
                if (same is { Value: { } a } && row.Value is { } b)
                {
                    same.Text = TradeText(mod.Line, a + b);
                    same.Value = a + b;
                    same.Min = Least(a + b);
                    same.Tier = string.Join("+", new[] { same.Tier, row.Tier }.Where(t => t.Length > 0));
                    same.Weight = Math.Max(same.Weight, row.Weight);
                    continue;
                }
                _check.Rows.Add(row);
            }
        }

        static string TradeText(string line, double sum) => new Regex(@"\d+(?:\.\d+)?").Replace(line, Num(sum), 1);

        CheckRow ModRow(TradeMod mod)
        {
            var found = _stats.Resolve(mod.Line, mod.Group, _item.Category);
            var kind = mod.Group is "explicit" or "unique" or "sanctified" ? "" : mod.Group;
            var row = new CheckRow
            {
                Id = found?.Ids[0],
                AnyOf = found?.Ids ?? Array.Empty<string>(),
                Inverted = found?.Inverted == true,
                Text = mod.Line.Replace("\n", " / "),
                Tag = kind,
                Tier = mod.Affix != null && mod.Tier != null ? $"{mod.Affix[0]}{mod.Tier}"
                    : !_item.IsUnique && (kind is "" or "fractured" or "crafted" or "desecrated") && ItemGrader.RollShare(_item.Category, mod) is { } share ? $"{Math.Floor(share * 100 + 1e-9):0}%" : "",
                // Implicits come with the base, runes and enchants can be changed: not what the price is made of.
                Hidden = found == null || kind is "implicit" or "rune" or "enchant",
            };
            _from[row] = mod;
            if (found is { Values: { Length: > 0 } values })
            {
                // "Adds 10 to 20" is searched by its average. "Reduced" keeps the item's wording; ToJson turns it round.
                var value = mod.Key.Contains("# to #", StringComparison.Ordinal) && values.Length >= 2 ? (values[0] + values[1]) / 2 : values[0];
                row.Value = value;
                row.Min = Least(value);
            }
            if (!row.Hidden && !(row.Value <= 0))
            {
                row.Weight = _valuable == null ? WeightFor(mod.Key, _build) : _valuable.GetValueOrDefault(mod);
                row.Market = WeightFor(mod.Key, null);
            }
            return row;
        }

        /// <summary>The granted skill at its level or higher: what a skill amulet is bought for.</summary>
        void AddSkill(TradeMod mod)
        {
            var ids = _stats.Resolve(mod.Line, TradeItem.SkillGroup, _item.Category)?.Ids ?? Array.Empty<string>();
            var row = Row(ids.FirstOrDefault() ?? "", mod.Line, mod.Values[0], "skill", hidden: _item.SkillAmuletBase == null);
            if (ids.Count == 0) row.Id = null;
            row.AnyOf = ids;
            row.Min = mod.Values[0];
            if (_item.SkillAmuletBase != null) row.Weight = 20;
            _check.Rows.Insert(0, row);
        }

        /// <summary>Room for another mod, for items sold to be finished. Needs the affix list of Ctrl+Alt+C.</summary>
        void AddEmptyAffixes()
        {
            if (_item.Prefixes is not { } prefixes || _item.Suffixes is not { } suffixes || _item.Corrupted || _item.Mirrored ||
                _item.SkillAmuletBase != null || _item.Rarity != "Rare" || !_check.CanSwitchBase) return;
            var each = _item.Category == "jewel" ? 2 : 3;
            foreach (var (id, name, free) in new[] { ("prefix", "prefix", each - prefixes), ("suffix", "suffix", each - suffixes) })
                if (free > 0)
                    _check.Rows.Add(new CheckRow { Id = $"pseudo.pseudo_number_of_empty_{id}_mods", Text = $"{free} empty {name}{(free > 1 ? "es" : "")}", Value = free, Min = free, Tag = "total", Hidden = true });
        }

        /// <summary>The few most valuable stats start ticked.</summary>
        void TickBest()
        {
            var most = Math.Clamp(_s.TradeMaxStats, 1, 8);
            var candidates = _check.Rows.Where(r => r.Id != null && r.Weight > 0).OrderByDescending(r => r.Weight).ToList();
            var chosen = candidates.Where(r => r.Weight >= 4).Take(most).ToList();
            if (chosen.Count == 0) chosen = candidates.Take(Math.Min(2, most)).ToList();
            foreach (var r in chosen) r.On = true;
        }

        // ------------------------------------------------ uniques

        /// <summary>
        /// A unique sells by name; only its rolls that vary matter. With the ranges of Ctrl+Alt+C the fixed ones are
        /// put away, and a unique with few variable rolls is searched with them.
        /// </summary>
        public void AddUnique()
        {
            if (_item.Unidentified) return;
            AddDefences(new HashSet<TradeMod>());
            AddDamage(new HashSet<TradeMod>());
            foreach (var row in _check.Rows) row.On = false;
            var properties = _check.Rows.ToHashSet();
            AddMods(new HashSet<TradeMod>());
            var ranges = _item.Mods.Any(m => m.Low != null);
            foreach (var row in _check.Rows.Where(r => !properties.Contains(r)))
            {
                row.Weight = 1;
                var mod = _from.GetValueOrDefault(row);
                var (low, high) = (mod?.Low ?? 0, mod?.High ?? 0);
                if (row.Value < 0 && low >= 0) (low, high) = (-high, -low); // "-15(10-20)%"
                if (low == high || row.Value is not { } value || value < low || value > high)
                {
                    if (ranges) row.Hidden = true;
                    continue;
                }
                // A share of the roll's range, not of its value: 95 of 90-100 is an average roll.
                var least = value - (high - low) * (1 - _share);
                row.Min = Math.Max(low, Math.Abs(value) >= 10 ? Math.Floor(least) : Math.Floor(least * 10 + 1e-9) / 10);
                row.Weight = 1 + (value - low) / (high - low);
            }
            var open = _check.Rows.Where(r => !r.Hidden && r.Id != null && !properties.Contains(r)).ToList();
            if (ranges && open.Count <= 3) foreach (var r in open) r.On = true;
        }
    }
}

/// <summary>One offer found by a search.</summary>
internal sealed class TradeListing
{
    public double Amount;
    public string Currency = "";
    /// <summary>In divine by poe.ninja's rates; null = a currency we have no price for.</summary>
    public double? Divine;
    public DateTime Listed;
    public string Seller = "";
    /// <summary>Bought without meeting the seller.</summary>
    public bool Instant;
    public bool Online;
    public int? ItemLevel;
    public string Title = "";
    /// <summary>Properties and mods, for the preview of the item.</summary>
    public readonly List<(string Text, string Kind)> Lines = new();

    public string Price => $"{Fmt.Number(Amount)} {Currency switch { "divine" => "div", "exalted" => "ex", "chaos" => "c", _ => Currency }}";

    public string Age
    {
        get
        {
            var t = DateTime.UtcNow - Listed;
            return t.TotalMinutes < 1 ? "now" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes}m" : t.TotalDays < 1 ? $"{(int)t.TotalHours}h" : $"{(int)t.TotalDays}d";
        }
    }
}

/// <summary>What a trade search found.</summary>
internal sealed class TradeResult
{
    public string SearchId = "", Url = "";
    public int Total;
    public List<string> Hashes = new();
    /// <summary>The cheapest offers, by poe.ninja's rates.</summary>
    public List<TradeListing> Listings = new();
    /// <summary>Copies of the same price by one seller count once; the middle of the ten cheapest is what it sells for.</summary>
    public double? Estimate
    {
        get
        {
            var known = Listings.Where(l => l.Divine != null).Select(l => l.Divine!.Value).OrderBy(v => v).Take(10).ToList();
            return known.Count == 0 ? null : known[known.Count / 2];
        }
    }

    /// <summary>Most cheap offers ask for odd currencies: usually price fixing.</summary>
    public bool OddPrices => Listings.Count >= 10 && Listings.Count(l => l.Currency is "divine" or "exalted" or "chaos" or "mirror") * 2 < Listings.Count;
}

/// <summary>What a currency item goes for in the trade site's bulk exchange, per piece.</summary>
internal sealed record CurrencyQuote(double Divine, double Cheapest, int Sellers);

/// <summary>Searches the trade site and reads the cheapest offers.</summary>
internal sealed partial class TradeChecker : IDisposable
{
    readonly TradeApi _api = new();
    readonly Dictionary<string, (DateTime At, TradeResult Result)> _recent = new();
    TradeStats? _stats;
    Dictionary<string, string> _currency = new();
    List<string> _bases = new();
    DateTime _dataLoaded;

    public const int PageSize = 10;

    static string CacheFile(string name) => Path.Combine(AppSettings.Dir, "cache", $"trade-{name}.json");

    /// <summary>Stat ids, currency names and bases: from the cache, refreshed once a day.</summary>
    async Task EnsureDataAsync()
    {
        if (_stats != null && (DateTime.UtcNow - _dataLoaded).TotalHours < 24) return;
        async Task<string> Load(string name)
        {
            var file = CacheFile(name);
            if (File.Exists(file) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalHours < 24) return File.ReadAllText(file);
            var r = await _api.GetAsync("data", "/api/trade2/data/" + name);
            if (r.Status != 200) throw new TradeException($"trade data '{name}': HTTP {r.Status}");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            AtomicFile.WriteAllText(file, r.Body);
            return r.Body;
        }

        var stats = TradeStats.Parse(await Load("stats"));
        var currency = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var doc = JsonDocument.Parse(await Load("static")))
        {
            foreach (var group in doc.RootElement.GetProperty("result").EnumerateArray())
                foreach (var e in group.GetProperty("entries").EnumerateArray())
                    if (e.GetProperty("id").GetString() is { } id && e.GetProperty("text").GetString() is { Length: > 0 } text)
                        currency.TryAdd(id, text);
        }

        var bases = new HashSet<string>(StringComparer.Ordinal);
        using (var doc = JsonDocument.Parse(await Load("items")))
        {
            foreach (var group in doc.RootElement.GetProperty("result").EnumerateArray())
                foreach (var e in group.GetProperty("entries").EnumerateArray())
                    if (!e.TryGetProperty("name", out _) && e.GetProperty("type").GetString() is { Length: > 0 } type) bases.Add(type);
        }
        _currency = currency;
        _bases = bases.OrderByDescending(b => b.Length).ToList(); // longest first: "Time-Lost Sapphire" before "Sapphire"
        _stats = stats;
        _dataLoaded = DateTime.UtcNow;
        Log.Write($"trade data: {stats.Count} stats, {currency.Count} currency names, {_bases.Count} bases");
    }

    public async Task<PriceCheck> CreateAsync(TradeItem item, BuildProfile? build, AppSettings s, ItemGrade? grade)
    {
        await EnsureDataAsync();
        return PriceCheck.Create(item, _stats!, build, s, name => _bases.FirstOrDefault(b => name.Contains(b, StringComparison.Ordinal)), grade);
    }

    /// <summary>Over this many matches the cheapest ones say little about the item: it's narrowed down.</summary>
    const int TooMany = 150;

    /// <summary>
    /// Searches what is ticked. <paramref name="adjust"/> (the automatic first search): unticks the least important stat
    /// while fewer than three items match, and ticks what else is worth money when far too many do. The offers come page
    /// by page with <see cref="FetchAsync"/>.
    /// </summary>
    public async Task<TradeResult> SearchAsync(PriceCheck check, string league, bool adjust)
    {
        var result = await SearchAsync(check.ToJson(), league);
        if (!adjust) return result;
        if (result.Total > TooMany && check.Extras() is { Count: > 0 } extras)
        {
            foreach (var r in extras) r.On = true;
            while (true)
            {
                var narrow = await SearchAsync(check.ToJson(), league);
                if (narrow.Total >= 3) return narrow;
                var last = extras.LastOrDefault(r => r.On);
                if (last != null) (last.On, last.Relaxed) = (false, true);
                if (extras.All(r => !r.On)) return result;
            }
        }
        while (result.Total < 3 && check.Relax()) result = await SearchAsync(check.ToJson(), league);
        return result;
    }

    async Task<TradeResult> SearchAsync(string json, string league)
    {
        // The same search again (a tick on and off): no new request.
        var key = league + json;
        foreach (var old in _recent.Where(p => (DateTime.UtcNow - p.Value.At).TotalMinutes > 2).Select(p => p.Key).ToList()) _recent.Remove(old);
        if (_recent.TryGetValue(key, out var seen)) return seen.Result;

        var r = await _api.PostAsync("search", $"/api/trade2/search/poe2/{Uri.EscapeDataString(league)}", json);
        if (r.Status != 200) throw new TradeException("trade search: " + ErrorText(r));
        using var doc = JsonDocument.Parse(r.Body);
        var root = doc.RootElement;
        var id = root.GetProperty("id").GetString() ?? "";
        var result = new TradeResult
        {
            SearchId = id,
            Url = TradeWeb.SearchUrl(league, id),
            Hashes = root.GetProperty("result").EnumerateArray().Select(e => e.GetString() ?? "").Where(h => h.Length > 0).ToList(),
        };
        result.Total = root.TryGetProperty("total", out var t) ? t.GetInt32() : result.Hashes.Count;
        Log.Write($"trade search: {result.Total} results for {json}");
        _recent[key] = (DateTime.UtcNow, result);
        return result;
    }

    /// <summary>Reads the next offers of a search into it. False when there are no more.</summary>
    /// <param name="divineOf">poe.ninja price in divine of a currency, by its full name.</param>
    public async Task<bool> FetchAsync(TradeResult result, Func<string, double?> divineOf)
    {
        var next = result.Hashes.Take(PageSize).ToList();
        if (next.Count == 0) return false;
        var r = await _api.GetAsync("fetch", $"/api/trade2/fetch/{string.Join(',', next)}?query={result.SearchId}&realm=poe2");
        if (r.Status != 200) throw new TradeException("trade fetch: " + ErrorText(r));
        result.Hashes.RemoveRange(0, next.Count);
        using var doc = JsonDocument.Parse(r.Body);
        foreach (var entry in doc.RootElement.GetProperty("result").EnumerateArray())
        {
            if (ParseListing(entry) is not { } listing) continue;
            var name = _currency.TryGetValue(listing.Currency, out var n) ? n : listing.Currency;
            listing.Divine = listing.Currency == "divine" ? listing.Amount : divineOf(name) is { } each ? listing.Amount * each : null;
            result.Listings.Add(listing);
        }
        // The site sorts by its own currency rates; shown cheapest first by poe.ninja's.
        result.Listings = result.Listings.OrderBy(l => l.Divine ?? double.MaxValue).ToList();
        return true;
    }

    /// <summary>
    /// Price of a currency item that poe.ninja doesn't have (new in the league, or barely traded): the middle of the
    /// five cheapest sellers. Null = the trade site doesn't know the item; no sellers = a quote with Sellers 0.
    /// </summary>
    public async Task<CurrencyQuote?> ExchangeAsync(string name, string league, Func<string, double?> divineOf)
    {
        await EnsureDataAsync();
        var id = _currency.FirstOrDefault(p => p.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).Key;
        if (id == null) return null;
        var query = new JsonObject
        {
            ["query"] = new JsonObject
            {
                ["status"] = new JsonObject { ["option"] = "online" },
                ["have"] = new JsonArray("exalted", "chaos", "divine"), ["want"] = new JsonArray(id),
            },
            ["sort"] = new JsonObject { ["have"] = "asc" }, ["engine"] = "new",
        };
        var r = await _api.PostAsync("exchange", $"/api/trade2/exchange/poe2/{Uri.EscapeDataString(league)}", query.ToJsonString());
        if (r.Status != 200) throw new TradeException("trade exchange: " + ErrorText(r));
        using var doc = JsonDocument.Parse(r.Body);
        var prices = ParseExchange(doc.RootElement, currency => currency == "divine" ? 1 : divineOf(_currency.GetValueOrDefault(currency, currency)));
        Log.Write($"trade exchange: {name}: {prices.Count} sellers, {string.Join(" ", prices.Take(5).Select(p => p.ToString("0.#####", CultureInfo.InvariantCulture)))} div");
        if (prices.Count == 0) return new CurrencyQuote(0, 0, 0);
        var cheapest = prices.Take(5).ToList();
        return new CurrencyQuote(cheapest[cheapest.Count / 2], cheapest[0], prices.Count);
    }

    /// <summary>Best price per piece of every seller, in divine, cheapest first.</summary>
    static List<double> ParseExchange(JsonElement root, Func<string, double?> divineOf)
    {
        var prices = new List<double>();
        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object) return prices; // [] = nobody
        foreach (var seller in result.EnumerateObject())
        {
            var best = double.MaxValue;
            foreach (var offer in seller.Value.GetProperty("listing").GetProperty("offers").EnumerateArray())
            {
                var (pay, get) = (offer.GetProperty("exchange"), offer.GetProperty("item"));
                var pieces = get.GetProperty("amount").GetDouble();
                if (pieces > 0 && divineOf(pay.GetProperty("currency").GetString() ?? "") is { } each)
                    best = Math.Min(best, pay.GetProperty("amount").GetDouble() * each / pieces);
            }
            if (best < double.MaxValue) prices.Add(best);
        }
        prices.Sort();
        return prices;
    }

    /// <summary>One entry of the site's fetch answer; null when it is gone or has no price.</summary>
    public static TradeListing? ParseListing(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("listing", out var listing) ||
            !listing.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Object) return null;
        static string? Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var l = new TradeListing
        {
            Amount = price.GetProperty("amount").GetDouble(),
            Currency = Text(price, "currency") ?? "",
            Instant = listing.TryGetProperty("fee", out _),
            Listed = DateTime.TryParse(Text(listing, "indexed"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : DateTime.UtcNow,
        };
        if (listing.TryGetProperty("account", out var account))
        {
            l.Seller = Text(account, "lastCharacterName") ?? Text(account, "name") ?? "";
            l.Online = account.TryGetProperty("online", out var online) && online.ValueKind == JsonValueKind.Object;
        }
        if (!entry.TryGetProperty("item", out var item)) return l;

        if (item.TryGetProperty("ilvl", out var ilvl) && ilvl.TryGetInt32(out var level)) l.ItemLevel = level;
        var name = Text(item, "name");
        var type = Text(item, "typeLine") ?? Text(item, "baseType") ?? "";
        l.Title = Clean(string.IsNullOrEmpty(name) ? type : $"{name}, {type}");
        if (item.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Array)
            foreach (var p in properties.EnumerateArray())
            {
                var value = p.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() > 0 &&
                            values[0].ValueKind == JsonValueKind.Array && values[0].GetArrayLength() > 0 ? values[0][0].ToString() : "";
                var label = Clean(Text(p, "name") ?? "");
                if (value.Length > 0 && label.Length > 0 && label != "Item Level") l.Lines.Add(($"{label}: {value}", "property"));
            }
        foreach (var kind in new[] { "enchant", "rune", "implicit", "fractured", "explicit", "desecrated", "crafted", "mutated" })
        {
            if (!item.TryGetProperty(kind + "Mods", out var mods) || mods.ValueKind != JsonValueKind.Array) continue;
            foreach (var m in mods.EnumerateArray())
                if ((m.ValueKind == JsonValueKind.String ? m.GetString() : Text(m, "description")) is { Length: > 0 } text)
                    foreach (var line in Clean(text).Split('\n')) l.Lines.Add((line, kind));
        }
        if (item.TryGetProperty("corrupted", out var corrupted) && corrupted.ValueKind == JsonValueKind.True) l.Lines.Add(("Corrupted", "corrupted"));
        return l;
    }

    /// <summary>"[Resistances|Fire Resistance]" -> "Fire Resistance".</summary>
    public static string Clean(string text) => MarkupRegex().Replace(text, "$1");

    [GeneratedRegex(@"\[(?:[^\[\]|]*\|)?([^\[\]|]*)\]")]
    private static partial Regex MarkupRegex();

    /// <summary>A raw call of the trade API (self-test).</summary>
    public async Task<(TradeStats Stats, TradeApi Api)> OpenAsync()
    {
        await EnsureDataAsync();
        return (_stats!, _api);
    }

    static string ErrorText(TradeResponse r)
    {
        try
        {
            using var doc = JsonDocument.Parse(r.Body);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var m)) return m.GetString() ?? $"HTTP {r.Status}";
        }
        catch (JsonException)
        {
            // not JSON
        }
        return $"HTTP {r.Status}";
    }

    public void Dispose() => _api.Dispose();
}
