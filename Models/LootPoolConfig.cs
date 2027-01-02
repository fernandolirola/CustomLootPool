using System.Text.Json.Serialization;

namespace CustomLootPool.Models;

public enum TargetMode
{
    /// <summary>Only containers / spawn points that already hold items of the same category</summary>
    Similar,
    All,
    Selected,
    Categories,
}

public enum ScheduleMode
{
    Always,
    Dates,
    Weekends,
}

public class LootPoolConfig
{
    public bool Enabled { get; set; } = true;
    public bool Debug { get; set; } = false;

    public string Language { get; set; } = "en";

    /// <summary>Divide each chance by the map's loot multiplier ratio, so the amount per raid stays close to vanilla</summary>
    public bool CompensateLootMultipliers { get; set; } = false;

    public List<LootEntry> Entries { get; set; } = [];

    public QualitySettings Quality { get; set; } = new();
}

public enum QualityBasis
{
    Value,
    Rarity,
}

public class QualityValues
{
    internal QualityValues Copy() => new()
    {
        ValueTiers = ValueTiers.Select(tier => new ValueTier { From = tier.From, Multiplier = tier.Multiplier }).ToList(),
        CommonMultiplier = CommonMultiplier,
        RareMultiplier = RareMultiplier,
        SuperrareMultiplier = SuperrareMultiplier,
    };

    /// <summary>Sorted by From; the first tier starts at 0 roubles</summary>
    public List<ValueTier> ValueTiers { get; set; } =
    [
        new() { From = 0, Multiplier = 1 },
        new() { From = 10000, Multiplier = 1 },
        new() { From = 50000, Multiplier = 2 },
        new() { From = 150000, Multiplier = 3 },
    ];

    public double CommonMultiplier { get; set; } = 1;
    public double RareMultiplier { get; set; } = 1;
    public double SuperrareMultiplier { get; set; } = 2;
}

/// <summary>Multiplies the weight of map loot by value tier or rarity; the amount of items that spawn is unchanged</summary>
public class QualitySettings : QualityValues
{
    public bool Enabled { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public QualityBasis Basis { get; set; } = QualityBasis.Value;

    /// <summary>Empty = every map</summary>
    public List<string> Maps { get; set; } = [];

    public bool Containers { get; set; } = true;
    public bool LooseLoot { get; set; } = true;
    public bool Bots { get; set; } = false;
    public bool Airdrops { get; set; } = false;

    /// <summary>Expensive keys would otherwise flood drawers and jackets</summary>
    public bool ExcludeKeys { get; set; } = true;

    /// <summary>Maps with their own tiers and multipliers; the others use the shared ones</summary>
    public Dictionary<string, QualityValues> MapOverrides { get; set; } = [];

    internal string? OverrideKey(string? mapId) => mapId is null ? null : MapOverrides.Keys.FirstOrDefault(key => key.Equals(mapId, StringComparison.OrdinalIgnoreCase));

    internal QualityValues ValuesFor(string? mapId) => OverrideKey(mapId) is { } key ? MapOverrides[key] : this;

    /// <summary>Gives the target maps the values of a map, or the shared ones when that map has none</summary>
    internal void CopyMapValues(string? from, IEnumerable<string> to)
    {
        var source = OverrideKey(from) is { } key ? MapOverrides[key] : null;
        foreach (string map in to.Where(map => !map.Equals(from, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            if (OverrideKey(map) is { } old) MapOverrides.Remove(old);
            if (source is not null) MapOverrides[map] = source.Copy();
        }
    }

    internal bool AllowsMap(string? mapId) => Maps.Count == 0 || (mapId is not null && Maps.Contains(mapId, StringComparer.OrdinalIgnoreCase));
}

public class ValueTier
{
    /// <summary>Lowest price in roubles (flea, or handbook when the flea has none)</summary>
    public int From { get; set; }

    public double Multiplier { get; set; } = 1;
}

public class LootEntry
{
    /// <summary>Item ID, or the ID of an item category to cover every item in it</summary>
    public string Tpl { get; set; } = string.Empty;

    /// <summary>Informational only, the item is identified by Tpl</summary>
    public string? Name { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Empty = every map</summary>
    public List<string> Maps { get; set; } = [];

    internal bool AllowsMap(string? mapId) => Maps.Count == 0 || (mapId is not null && Maps.Contains(mapId, StringComparer.OrdinalIgnoreCase));

    public ScheduleSettings Schedule { get; set; } = new();

    /// <summary>Removes the item from containers, loose loot, bots and airdrops instead of adding it</summary>
    public bool Block { get; set; } = false;

    /// <summary>Extra copies at random loose loot spots every raid</summary>
    public bool Guaranteed { get; set; } = false;
    public int GuaranteedCount { get; set; } = 1;

    /// <summary>Overrides GuaranteedCount on specific maps</summary>
    public Dictionary<string, int> GuaranteedMaps { get; set; } = [];

    internal int CopiesOn(string mapId) => !Guaranteed ? 0 : GuaranteedMaps.TryGetValue(mapId, out int count) ? count : GuaranteedCount;

    /// <summary>Gives the target maps the same per-map values as the source map</summary>
    internal void CopyMapValues(string from, IEnumerable<string> to)
    {
        var targets = to.Where(map => !map.Equals(from, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var chances in new[] { Static.MapChances, Loose.MapChances, Bots.MapChances, Bots.ScavChance.MapChances, Bots.PmcChance.MapChances, Bots.BossChance.MapChances, Airdrops.MapChances })
            Copy(chances);
        Copy(GuaranteedMaps);

        void Copy<T>(Dictionary<string, T> values)
        {
            bool custom = values.TryGetValue(from, out var value);
            foreach (string map in targets)
            {
                if (custom) values[map] = value!;
                else values.Remove(map);
            }
        }
    }

    public StaticLootSettings Static { get; set; } = new();
    public LooseLootSettings Loose { get; set; } = new();
    public BotLootSettings Bots { get; set; } = new();
    public AirdropSettings Airdrops { get; set; } = new();
}

public class ScheduleSettings
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ScheduleMode Mode { get; set; } = ScheduleMode.Always;

    /// <summary>Month and day, "MM-dd". The window can wrap around the new year</summary>
    public string From { get; set; } = "12-01";
    public string To { get; set; } = "12-31";
}

public class StaticLootSettings
{
    public bool Enabled { get; set; } = true;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TargetMode Mode { get; set; } = TargetMode.Similar;

    public List<string> Containers { get; set; } = [];

    public List<string> Categories { get; set; } = [];

    /// <summary>Chance (0-90%) that each item rolled inside a matching container is this item</summary>
    public double ChancePercent { get; set; } = 1.0;

    /// <summary>Overrides ChancePercent on specific maps</summary>
    [JsonConverter(typeof(MapChancesConverter))]
    public Dictionary<string, double> MapChances { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class LooseLootSettings
{
    public bool Enabled { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TargetMode Mode { get; set; } = TargetMode.Similar;

    public List<string> Categories { get; set; } = [];

    /// <summary>Chance (0-90%) that a matching spawn point, once it spawns, spawns this item</summary>
    public double ChancePercent { get; set; } = 1.0;

    [JsonConverter(typeof(MapChancesConverter))]
    public Dictionary<string, double> MapChances { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum BotKind
{
    Scav,
    Pmc,
    Boss,
}

public class ChanceSettings
{
    public double ChancePercent { get; set; } = 0.5;

    [JsonConverter(typeof(MapChancesConverter))]
    public Dictionary<string, double> MapChances { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class BotLootSettings
{
    public bool Enabled { get; set; } = false;

    public bool Scavs { get; set; } = true;
    public bool Pmcs { get; set; } = true;
    public bool Bosses { get; set; } = false;

    public bool Backpack { get; set; } = true;
    public bool Pockets { get; set; } = true;
    public bool Vest { get; set; } = true;

    /// <summary>Use ScavChance, PmcChance and BossChance instead of the shared chance</summary>
    public bool SeparateChances { get; set; } = false;
    public ChanceSettings ScavChance { get; set; } = new();
    public ChanceSettings PmcChance { get; set; } = new();
    public ChanceSettings BossChance { get; set; } = new();

    internal ChanceSettings SettingsOf(BotKind kind) => kind switch { BotKind.Scav => ScavChance, BotKind.Pmc => PmcChance, _ => BossChance };

    internal bool Allows(BotKind kind) => kind switch { BotKind.Scav => Scavs, BotKind.Pmc => Pmcs, _ => Bosses };

    /// <summary>Chance (0-90%) that each item rolled into the chosen slots is this item</summary>
    public double ChancePercent { get; set; } = 0.5;

    [JsonConverter(typeof(MapChancesConverter))]
    public Dictionary<string, double> MapChances { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class AirdropSettings
{
    public bool Enabled { get; set; } = false;

    /// <summary>Empty means all crate types, including crates added by other mods.</summary>
    public List<string> Types { get; set; } = [];

    /// <summary>Chance (0-100%) that an airdrop crate contains one of this item</summary>
    public double ChancePercent { get; set; } = 10;

    [JsonConverter(typeof(MapChancesConverter))]
    public Dictionary<string, double> MapChances { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
