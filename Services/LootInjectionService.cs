using System.Reflection;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using SPTarkov.Server.Core.Helpers.InRaid;
using CustomLootPool.Models;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Generators.Loot;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Services.Server;
using SPTarkov.Server.Core.Services.Items;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Server.Core.Utils.Json;

namespace CustomLootPool.Services;

public sealed record SimResult(string MapId, string MapName, int Raids, double StaticPerRaid, double LoosePerRaid, string? Error = null, HeatSample? Spatial = null);

public sealed record ItemWarning(string Pt, string En, bool Blocking);

public sealed record MultiplierInfo(string MapId, string MapName, double Static, double Loose)
{
    public bool Changed => Math.Abs(Static - 1) > 0.01 || Math.Abs(Loose - 1) > 0.01;
}

public sealed record PoolCategory(string Id, string Name, string Path, int ItemCount);

public sealed record PoolItem(CatalogItem Item, double AveragePercent, int Places);

public sealed record SimilarPool(string CategoryName, List<PoolItem> Items, List<string> Containers, int Spots);

public sealed record MapReach(string MapId, string MapName, int ContainerTypes, List<string> ContainerNames, int Spawnpoints);

public sealed record QualityTierShare(int Tier, double Before, double After);

/// <summary>Averages over every container type and loose loot spot of the map, each one counted once</summary>
public sealed record QualityPreviewRow(string MapId, string MapName, double ValueBefore, double ValueAfter, List<QualityTierShare> Tiers);

/// <summary>
/// Map loot is lazy-loaded by SPT, so items are injected through LazyLoad transformers
/// that run whenever SPT builds the loot data, instead of editing the database once
/// </summary>
[Injectable(InjectionType.Singleton)]
public class LootInjectionService(
    LocationTable locationTable,
    TemplateTable templateTable,
    PresetHelper presetHelper,
    ICloner cloner,
    ConfigService configService,
    ItemCatalogService catalog,
    IServiceProvider services,
    LocationConfig locationConfig,
    ItemFilterService itemFilterService,
    SeasonalEventService seasonalEventService,
    ContainerPositions containerPositions,
    ISptLogger<LootInjectionService> logger
)
{
    private const double MaxChance = 90;

    [ThreadStatic]
    private static bool _bypass;

    /// <summary>Lets the simulation inject an unsaved entry without touching the live config</summary>
    [ThreadStatic]
    private static LootEntry? _simEntry;

    [ThreadStatic]
    private static List<LootEntry>? _simEntries;

    [ThreadStatic]
    private static bool? _simCompensate;

    [ThreadStatic]
    private static QualitySettings? _simQuality;

    private const string KeyCategoryId = "543be5e94bdc2df1348b4568";
    private Dictionary<MongoId, double>? _handbookPrices;

    private static readonly SemaphoreSlim SimLock = new(1, 1);

    private Dictionary<string, double> _baseLoose = [];
    private Dictionary<string, double> _baseStatic = [];

    private readonly ConcurrentDictionary<string, int> _loggedRevision = new();
    private readonly Dictionary<string, Location> _maps = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, Location> Maps => _maps;

    /// <summary>Called before Lots of Loot applies its preset (PostLoad + 99999), so these are the multipliers it replaces</summary>
    public void SnapshotBaseMultipliers()
    {
        _baseLoose = new Dictionary<string, double>(locationConfig.LooseLootMultiplier, StringComparer.OrdinalIgnoreCase);
        _baseStatic = new Dictionary<string, double>(locationConfig.StaticLootMultiplier, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Runs after other mods so their items are known and their weight rounding (Lots of Loot) happens before ours</summary>
    public void Register()
    {

        foreach ((string key, Location location) in locationTable.GetDictionary())
        {
            if (location is null || (location.StaticLoot is null && location.LooseLoot is null))
            {
                continue;
            }

            string mapId = (location.Base?.Id ?? key).ToLowerInvariant();
            if (mapId is "hideout" or "privatearea" or "develop" or "suburbs" or "terminal_ui" or "lighthouse2" or "town")
            {
                continue;
            }

            _maps[mapId] = location;

            location.StaticLoot?.AddTransformer(data =>
            {
                if (!_bypass && data is not null)
                {
                    SafeRun(mapId, "static", () => ApplyStatic(mapId, data));
                }

                return data;
            });

            // Items the server puts in one fixed container, outside the container's own pool
            location.StaticContainers?.AddTransformer(data =>
            {
                if (!_bypass && data is not null)
                {
                    SafeRun(mapId, "forced", () => ApplyForced(mapId, data));
                }

                return data;
            });

            location.LooseLoot?.AddTransformer(data =>
            {
                if (!_bypass && data is not null)
                {
                    SafeRun(mapId, "loose", () => ApplyLoose(mapId, data));
                }

                return data;
            });
        }

        logger.Info($"{ConfigService.LogPrefix} " + configService.L($"Ganchos de loot registrados em {_maps.Count} mapas", $"Loot hooks registered on {_maps.Count} maps"));
    }

    public void InvalidateCaches()
    {
        foreach (var location in _maps.Values)
        {
            InvokeClear(location.StaticLoot);
            InvokeClear(location.StaticContainers);
            InvokeClear(location.LooseLoot);
        }
    }

    private static void InvokeClear(object? lazyLoad)
    {
        lazyLoad?.GetType().GetMethod("Clear", Type.EmptyTypes)?.Invoke(lazyLoad, null);
    }

    private void SafeRun(string mapId, string kind, Func<List<string>> action)
    {
        try
        {
            var summary = action();
            if (_simEntry is not null)
            {
                return;
            }

            var cfg = configService.Config;
            var logKey = $"{mapId}:{kind}";

            // Other mods (e.g. quest or loot browsers) read every map, so the per-map summary is debug only
            if (summary.Count > 0 && cfg.Debug && _loggedRevision.GetValueOrDefault(logKey) != configService.Revision)
            {
                _loggedRevision[logKey] = configService.Revision;
                logger.Info($"{ConfigService.LogPrefix} {MapName(mapId)} ({kind}): {string.Join(", ", summary)}");
            }
        }
        catch (Exception ex)
        {
            logger.Error($"{ConfigService.LogPrefix} " + configService.L($"Erro ao injetar loot {kind} em {mapId}", $"Failed to inject {kind} loot on {mapId}") + $": {ex.Message}");
        }
    }

    private string MapName(string id) => ItemCatalogService.MapName(id, configService.IsPortuguese);

    internal IEnumerable<LootEntry> EntriesFor(string? mapId)
    {
        if (_simEntries is { } simulated)
        {
            return simulated.Where(entry => catalog.Exists(entry.Tpl) && entry.AllowsMap(mapId)
                && (ReferenceEquals(entry, _simEntry) || (entry.Enabled && IsActiveNow(entry.Schedule))));
        }

        var cfg = configService.Config;
        if (!cfg.Enabled)
        {
            return [];
        }

        return cfg.Entries.Where(e =>
            e.Enabled
            && catalog.Exists(e.Tpl)
            && e.AllowsMap(mapId)
            && IsActiveNow(e.Schedule)
        );
    }

    public static bool IsActiveNow(ScheduleSettings schedule) => IsActiveOn(schedule, DateTime.Now);

    public static bool IsActiveOn(ScheduleSettings schedule, DateTime date)
    {
        switch (schedule.Mode)
        {
            case ScheduleMode.Weekends:
                return date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            case ScheduleMode.Dates:
                if (!TryParseDay(schedule.From, out int from) || !TryParseDay(schedule.To, out int to))
                {
                    return true;
                }

                int today = date.Month * 100 + date.Day;
                return from <= to ? today >= from && today <= to : today >= from || today <= to;
            default:
                return true;
        }
    }

    private static bool TryParseDay(string? value, out int day)
    {
        day = 0;
        var parts = value?.Split('-', '/');
        if (parts is not { Length: 2 } || !int.TryParse(parts[0], out int month) || !int.TryParse(parts[1], out int dom)
            || month is < 1 or > 12 || dom is < 1 or > 31)
        {
            return false;
        }

        day = month * 100 + dom;
        return true;
    }

    public static double ChanceFor(double fallback, Dictionary<string, double>? perMap, string? mapId)
    {
        return perMap is not null && mapId is not null && perMap.TryGetValue(mapId, out double chance) ? chance : fallback;
    }

    private static double ClampChance(double chance) => Math.Clamp(chance, 0.00001, MaxChance);

    private bool IsQuestItem(MongoId tpl) => templateTable.Items.TryGetValue(tpl, out var template) && template.IsQuestItem();

    internal bool Covers(CatalogItem item, MongoId tpl) => item.IsCategory ? AncestorsOf(tpl).Contains(item.Id) : item.Id.Equals(tpl.ToString(), StringComparison.OrdinalIgnoreCase);

    /// <summary>"Never spawn" entries. Quest items always stay, or their quests could not be finished</summary>
    internal sealed class BlockRules(LootInjectionService owner, List<CatalogItem> blocked)
    {
        public bool Any => blocked.Count > 0;
        public bool Removes(MongoId tpl) => blocked.Any(item => owner.Covers(item, tpl)) && !owner.IsQuestItem(tpl);

        /// <summary>An item blocked by itself is never added back; one inside a blocked category can be, by its own card</summary>
        public bool Forbids(string tpl) => blocked.Any(item => !item.IsCategory && item.Id.Equals(tpl, StringComparison.OrdinalIgnoreCase));
    }

    internal BlockRules BlocksFor(string? mapId) => new(this, EntriesFor(mapId).Where(entry => entry.Block).Select(entry => catalog.Get(entry.Tpl)!).ToList());

    internal Func<MongoId, double?>? QualityFor(string? mapId, Func<QualitySettings, bool> source)
    {
        var cfg = configService.Config;
        var quality = _simQuality ?? (cfg.Enabled ? cfg.Quality : null);
        return quality is { Enabled: true } && quality.AllowsMap(mapId) && source(quality) ? QualityMultiplierFor(quality, mapId) : null;
    }

    /// <summary>Flea price, or the handbook price when the flea has none</summary>
    public double PriceOf(MongoId tpl)
    {
        if (templateTable.Prices?.TryGetValue(tpl, out double price) == true && price > 0) return price;
        _handbookPrices ??= templateTable.Handbook?.Items?.GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.First().Price ?? 0) ?? [];
        return _handbookPrices.GetValueOrDefault(tpl);
    }

    private string? RarityOf(MongoId tpl) => templateTable.Items.TryGetValue(tpl, out var template) ? template.Properties?.RarityPvE : null;

    /// <summary>Quest items and excluded keys are pinned, so boosting the rest of a shared spot can't make them rarer</summary>
    private Func<MongoId, double?> QualityMultiplierFor(QualitySettings quality, string? mapId)
    {
        var values = quality.ValuesFor(mapId);
        return tpl => (templateTable.Items.TryGetValue(tpl, out var template) && template.IsQuestItem()) || (quality.ExcludeKeys && AncestorsOf(tpl).Contains(KeyCategoryId)) ? null
            : quality.Basis == QualityBasis.Value ? QualityWeights.ForValue(values.ValueTiers, PriceOf(tpl))
            : QualityWeights.ForRarity(values, RarityOf(tpl));
    }

    private List<string> ApplyStatic(string mapId, Dictionary<MongoId, StaticLootDetails> data)
    {
        var entries = EntriesFor(mapId)
            .Where(e => !e.Block && e.Static.Enabled)
            .Select(e => (entry: e, item: catalog.Get(e.Tpl)!, chance: ChanceFor(e.Static.ChancePercent, e.Static.MapChances, mapId) / (Compensate ? StaticRatio(mapId) : 1)))
            .ToList();
        var blocks = BlocksFor(mapId);
        var quality = QualityFor(mapId, q => q.Containers);
        if (entries.Count == 0 && quality is null && !blocks.Any) return [];
        var counts = new int[entries.Count];
        int boosted = 0;
        foreach (var (containerId, details) in data)
        {
            if (details?.ItemDistribution is null) continue;
            var pool = details.ItemDistribution.ToList();
            if (pool.Count == 0) continue;
            var requested = new List<KeyValuePair<MongoId, double>>();
            var never = new List<CatalogItem>();
            for (int i = 0; i < entries.Count; i++)
            {
                var (entry, item, chance) = entries[i];
                if (!StaticMatches(entry.Static, containerId, pool, item)) continue;
                if (chance <= 0) { never.Add(item); counts[i]++; continue; }
                var fitting = item.Items.Where(member => Fits(containerId, member) && !blocks.Forbids(member.Id)).ToList();
                if (fitting.Count == 0) continue;
                requested.AddRange(fitting.Select(member => new KeyValuePair<MongoId, double>(new(member.Id), ClampChance(chance / fitting.Count))));
                counts[i]++;
            }
            if (requested.Count == 0 && quality is null && never.Count == 0 && !blocks.Any) continue;
            var original = pool.GroupBy(item => item.Tpl).ToDictionary(group => group.Key, group => group.Sum(item => (double)(item.RelativeProbability ?? 0)));
            int before = original.Count;
            original = original.Where(pair => !Removed(pair.Key, blocks, never)).ToDictionary(pair => pair.Key, pair => pair.Value);
            bool removed = original.Count < before;
            if (removed && original.Values.Sum() <= 0)
            {
                // Nothing is left to roll, and the server can't draw from an empty pool, so the container rolls zero items
                details.ItemDistribution = [];
                details.ItemCountDistribution = [new ItemCountDistribution { Count = 0, RelativeProbability = 1 }];
                continue;
            }
            if (requested.Count == 0 && ((!removed && quality is null) || original.Values.Sum() <= 0)) continue;
            // Quality goes first, so the configured items still get exactly their requested share
            if (quality is not null)
            {
                original = QualityWeights.Apply(original, quality);
                boosted++;
            }
            var weights = requested.Count > 0 ? PoolWeights.Calculate(original, requested) : Percentages(original);
            details.ItemDistribution = weights.Where(pair => pair.Value > 0).Select(pair =>
            {
                var distribution = pool.FirstOrDefault(item => item.Tpl == pair.Key)
                    ?? new ItemDistribution { Tpl = pair.Key, ExtensionData = [] };
                distribution.RelativeProbability = (float)Math.Max(1, Math.Round(pair.Value * 100000));
                return distribution;
            }).ToList();
        }
        var summary = entries.Select((entry, i) => $"{entry.item.Name} → {counts[i]} " + configService.L("tipos de contêiner", "container types")).ToList();
        if (boosted > 0) summary.Add(configService.L($"qualidade em {boosted} tipos de contêiner", $"quality on {boosted} container types"));
        return summary;
    }

    private List<string> ApplyForced(string mapId, StaticContainerDetails data)
    {
        var blocks = BlocksFor(mapId);
        if (blocks.Any) data.StaticForced = data.StaticForced?.Where(forced => !blocks.Removes(forced.ItemTpl)).ToList()!;
        return [];
    }

    private bool Removed(MongoId tpl, BlockRules blocks, List<CatalogItem> never) =>
        blocks.Removes(tpl) || (never.Any(item => Covers(item, tpl)) && !IsQuestItem(tpl));

    private static Dictionary<T, double> Percentages<T>(Dictionary<T, double> weights) where T : notnull
    {
        double total = weights.Values.Sum();
        return weights.ToDictionary(pair => pair.Key, pair => total > 0 ? pair.Value / total * 100 : 0);
    }
    private bool StaticMatches(StaticLootSettings settings, MongoId containerId, List<ItemDistribution> pool, CatalogItem item)
    {
        return settings.Mode switch
        {
            TargetMode.All => true,
            TargetMode.Selected => settings.Containers.Any(c => c.Equals(containerId.ToString(), StringComparison.OrdinalIgnoreCase)),
            _ => PoolHasCategory(pool, TargetCategories(settings.Mode, settings.Categories, item)),
        };
    }

    private bool PoolHasCategory(List<ItemDistribution> pool, HashSet<string> categories)
    {
        return categories.Count > 0 && pool.Any(d => AncestorsOf(d.Tpl).Overlaps(categories));
    }

    private bool Fits(MongoId containerId, CatalogItem item)
    {
        if (item.Members is { } members)
        {
            return members.Any(member => Fits(containerId, member));
        }

        if (!templateTable.Items.TryGetValue(containerId, out var container) || container.Properties?.Grids is null)
        {
            return true;
        }

        foreach (var grid in container.Properties.Grids)
        {
            int h = grid.Properties?.CellsH ?? 0;
            int v = grid.Properties?.CellsV ?? 0;
            if ((h >= item.Width && v >= item.Height) || (h >= item.Height && v >= item.Width))
            {
                return true;
            }
        }

        return false;
    }

    private List<string> ApplyLoose(string mapId, LooseLoot data)
    {
        var entries = EntriesFor(mapId).Where(e => !e.Block && (e.Loose.Enabled || e.CopiesOn(mapId) > 0)).ToList();
        var blocks = BlocksFor(mapId);
        var quality = QualityFor(mapId, q => q.LooseLoot);
        var summary = new List<string>();
        if ((entries.Count == 0 && quality is null && !blocks.Any) || data.Spawnpoints is null) return summary;
        var spawnpoints = data.Spawnpoints.ToList();
        data.Spawnpoints = spawnpoints;
        double ratio = Compensate ? LooseRatio(mapId, LooseBudget.Of(data)) : 1;
        var forced = new List<Spawnpoint>();
        var originals = spawnpoints.Where(sp => sp.Template?.Items is not null && sp.ItemDistribution is not null && sp.Template.IsAlwaysSpawn != true && sp.ItemDistribution.Sum(item => item.RelativeProbability ?? 0) > 0)
            .Select(sp => (sp, parents: sp.Template!.Items!.Where(item => item.ComposedKey is not null).SelectMany(item => AncestorsOf(item.Template)).ToHashSet(StringComparer.OrdinalIgnoreCase)))
            .ToList();
        foreach (var entry in entries.Where(entry => entry.CopiesOn(mapId) > 0).GroupBy(entry => entry.Tpl).Select(group => group.MaxBy(entry => entry.CopiesOn(mapId))!))
        {
            var item = catalog.Get(entry.Tpl)!;
            var choices = item.Items.Where(member => !blocks.Forbids(member.Id)).ToArray();
            if (choices.Length == 0) continue;
            var mode = entry.Loose.Enabled ? entry.Loose.Mode : TargetMode.Similar;
            var categories = TargetCategories(mode, entry.Loose.Categories, item);
            var matching = originals.Where(o => mode == TargetMode.All || o.parents.Overlaps(categories)).ToList();
            if (matching.Count == 0) matching = originals;
            int copies = entry.CopiesOn(mapId);
            for (int copy = 0; copy < copies; copy++)
            {
                // Each copy draws from its own share of the spots, so two copies never land on the same one
                int index = copy;
                string id = $"customlootpool_guaranteed_{item.Id}" + (copy == 0 ? "" : $"_{copy}");
                var spots = matching.Count >= copies ? matching.Where((_, i) => i % copies == index).ToList() : matching;
                forced.AddRange(spots.Select((point, i) => BuildForcedSpawnpoint(point.sp, choices[Random.Shared.Next(choices.Length)], id, i)));
            }
            summary.Add($"{item.Name} → {copies} " + configService.L("garantido", "guaranteed"));
        }
        int count = 0;
        var emptied = new HashSet<Spawnpoint>(ReferenceEqualityComparer.Instance);
        var sources = entries.Where(entry => entry.Loose.Enabled).Select(entry =>
        {
            var item = catalog.Get(entry.Tpl)!;
            return (entry, item, targets: TargetCategories(entry.Loose.Mode, entry.Loose.Categories, item), chance: ChanceFor(entry.Loose.ChancePercent, entry.Loose.MapChances, mapId));
        }).ToList();
        foreach (var (sp, parents) in originals)
        {
            var here = sources.Where(source => source.entry.Loose.Mode == TargetMode.All || parents.Overlaps(source.targets)).ToList();
            var never = here.Where(source => source.chance <= 0).Select(source => source.item).ToList();
            if (here.Count == 0 && quality is null && !blocks.Any) continue;
            var roots = sp.Template!.Items!.Where(item => item.ComposedKey is not null).GroupBy(item => item.ComposedKey!).ToDictionary(group => group.Key, group => group.First());
            var distributions = sp.ItemDistribution!.Where(item => item.ComposedKey?.Key is not null && roots.ContainsKey(item.ComposedKey.Key)).ToList();
            var original = distributions.GroupBy(item => roots[item.ComposedKey!.Key!].Template.ToString())
                .ToDictionary(group => group.Key, group => group.Sum(item => item.RelativeProbability ?? 0));
            if (original.Values.Sum() <= 0) continue;
            int before = original.Count;
            original = original.Where(pair => !Removed(new MongoId(pair.Key), blocks, never)).ToDictionary(pair => pair.Key, pair => pair.Value);
            if (original.Count < before)
            {
                distributions = distributions.Where(item => original.ContainsKey(roots[item.ComposedKey!.Key!].Template.ToString())).ToList();
                if (original.Values.Sum() <= 0) { emptied.Add(sp); continue; }
            }
            var matching = here.Where(source => source.chance > 0).SelectMany(source => LooseRequests(source.item, source.chance / ratio, original, blocks))
                .GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.Max(pair => pair.Value));
            if (matching.Count == 0 && quality is null && original.Count == before) continue;
            if (quality is not null) original = QualityWeights.Apply(original, tpl => quality(new MongoId(tpl)));
            var weights = matching.Count > 0 ? PoolWeights.Calculate(original, matching) : original;
            foreach (var (tpl, chance) in matching)
            {
                if (original.ContainsKey(tpl)) continue;
                string key = $"customlootpool_{tpl}";
                var items = BuildLooseItems(catalog.Get(tpl)!, key);
                sp.Template.Items = sp.Template.Items!.Concat(items).ToList();
                roots[key] = items.First(item => item.ComposedKey == key);
                distributions.Add(new LooseLootItemDistribution { ComposedKey = new ComposedKey { Key = key }, RelativeProbability = 1 });
            }
            foreach (var group in distributions.GroupBy(item => roots[item.ComposedKey!.Key!].Template.ToString()))
            {
                double total = group.Sum(item => item.RelativeProbability ?? 0);
                int alternatives = group.Count();
                foreach (var item in group)
                    item.RelativeProbability = weights[group.Key] * (total > 0 ? (item.RelativeProbability ?? 0) / total : 1.0 / alternatives);
            }
            sp.ItemDistribution = distributions.Where(item => item.RelativeProbability > 0).ToList();
            count++;
        }
        if (blocks.Any)
        {
            // Spots that always spawn skip the loop above
            emptied.UnionWith(spawnpoints.Where(sp => sp.Template?.IsAlwaysSpawn == true && !StripBlocked(sp, blocks)));
            data.SpawnpointsForced = data.SpawnpointsForced?.Where(sp => StripBlocked(sp, blocks)).ToList();
        }
        if (emptied.Count > 0) data.Spawnpoints = spawnpoints.Where(sp => !emptied.Contains(sp)).ToList();
        if (forced.Count > 0) data.SpawnpointsForced = (data.SpawnpointsForced ?? []).Concat(forced).ToList();
        if (count > 0) summary.Add($"{count} " + configService.L("pontos de spawn ajustados", "spawn points adjusted") + (quality is null ? "" : configService.L(" (com qualidade)", " (with quality)")));
        return summary;
    }

    /// <summary>A whole category would put hundreds of items in every spot, so each spot gets a few random ones, different every raid</summary>
    private const int CategoryItemsPerSpot = 3;

    private static IEnumerable<KeyValuePair<string, double>> LooseRequests(CatalogItem item, double chance, Dictionary<string, double> original, BlockRules blocks)
    {
        var allowed = item.Items.Where(member => !blocks.Forbids(member.Id)).ToList();
        var chosen = allowed.Where(member => original.ContainsKey(member.Id)).ToList();
        int missing = Math.Min(CategoryItemsPerSpot - chosen.Count, allowed.Count - chosen.Count);
        while (missing > 0)
        {
            var pick = allowed[Random.Shared.Next(allowed.Count)];
            if (chosen.Contains(pick)) continue;
            chosen.Add(pick);
            missing--;
        }
        return chosen.Select(member => new KeyValuePair<string, double>(member.Id, ClampChance(chance / chosen.Count)));
    }

    /// <summary>False when the spot has nothing left to spawn</summary>
    private static bool StripBlocked(Spawnpoint sp, BlockRules blocks)
    {
        if (sp.Template?.Items?.ToList() is not { Count: > 0 } items) return true;
        if (sp.ItemDistribution is null) return !blocks.Removes(items[0].Template);
        var removed = items.Where(item => item.ComposedKey is not null && blocks.Removes(item.Template)).Select(item => item.ComposedKey!).ToHashSet();
        if (removed.Count == 0) return true;
        sp.ItemDistribution = sp.ItemDistribution.Where(item => item.ComposedKey?.Key is not { } key || !removed.Contains(key)).ToList();
        return sp.ItemDistribution.Any();
    }

    /// <summary>
    /// SPT spawns one forced spawnpoint per template id, drawn among entries sharing that id,
    /// so every candidate spot gets the same id and the item lands on one of them each raid
    /// </summary>
    private Spawnpoint BuildForcedSpawnpoint(Spawnpoint source, CatalogItem item, string id, int index)
    {
        var template = cloner.Clone(source.Template)!;
        var items = BuildLooseItems(item, id);
        var root = items.First(i => i.ComposedKey == id);
        items.Remove(root);
        items.Insert(0, root);

        template.Id = id;
        template.IsAlwaysSpawn = true;
        template.Root = root.Id.ToString();
        template.Items = items;

        return new Spawnpoint
        {
            LocationId = $"{source.LocationId}_clp{index}",
            Probability = 1,
            Template = template,
            ItemDistribution = [new() { ComposedKey = new() { Key = id }, RelativeProbability = 1 }],
        };
    }

    private List<SptLootItem> BuildLooseItems(CatalogItem item, string composedKey)
    {
        var tpl = new MongoId(item.Id);

        // Weapons / armor need their parts, use the default preset when there is one
        if (presetHelper.HasPreset(tpl) && presetHelper.GetDefaultPreset(tpl) is { Items.Count: > 0 } preset)
        {
            var cloned = cloner.Clone(preset.Items)!.ReplaceIDs().ToList();
            var ids = cloned.Select(i => i.Id.ToString()).ToHashSet();
            var lootItems = cloned.Select(i => i.ToLootItem()).ToList();
            var root = lootItems.FirstOrDefault(i => i.ParentId is null || !ids.Contains(i.ParentId)) ?? lootItems[0];
            root.ParentId = null;
            root.SlotId = null;
            root.ComposedKey = composedKey;
            return lootItems;
        }

        return
        [
            new SptLootItem
            {
                Id = new MongoId(),
                Template = tpl,
                ComposedKey = composedKey,
                Upd = new Upd { StackObjectsCount = 1 },
            },
        ];
    }

    public async Task<List<SimResult>> Simulate(LootEntry entry, int raids, bool compensate, Action<string>? progress = null, CancellationToken ct = default, LootPoolConfig? context = null, string? spatialMap = null)
    {
        if (raids is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(raids));
        var results = new List<SimResult>();
        var item = catalog.Get(entry.Tpl);
        if (item is null)
        {
            return results;
        }

        await SimLock.WaitAsync(ct);
        try
        {
            using var scope = services.CreateScope();
            // Explicitly pair a fresh generator with its own counter; never change the live raid's counter.
            var counter = new CounterTrackerHelper();
            var resolved = scope.ServiceProvider.GetRequiredService<LocationLootGenerator>();
            var generator = (LocationLootGenerator)ActivatorUtilities.CreateInstance(scope.ServiceProvider, resolved.GetType(), counter);
            var simulationConfig = configService.CloneConfigOf(context ?? new LootPoolConfig { Entries = [entry] });
            int index = context?.Entries.IndexOf(entry) ?? 0;
            if (index < 0) { simulationConfig.Entries.Add(ConfigService.Clone(entry)); index = simulationConfig.Entries.Count - 1; }
            var sim = simulationConfig.Entries[index];
            sim.Enabled = true;
            var counted = item.Items.Select(member => new MongoId(member.Id)).ToHashSet();

            var maps = _maps
                .Where(m => entry.AllowsMap(m.Key))
                .Where(m => spatialMap is null || m.Key.Equals(spatialMap, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => MapName(m.Key))
                .ToList();

            foreach ((string mapId, Location location) in maps)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(MapName(mapId));

                var spatial = new Dictionary<(double X, double Y, double Z, string Source), HeatPoint>();
                int missing = 0;
                int missingContainers = 0;
                int CountLoot(SpawnpointTemplate spawn, string source)
                {
                    int count = spawn.Items?.Count(it => counted.Contains(it.Template)) ?? 0;
                    if (spatialMap is not null && count > 0)
                    {
                        var position = source == "container" ? containerPositions.Resolve(mapId, spawn.Id, spawn.Position) : spawn.Position;
                        string? containerTpl = source == "container"
                            ? (spawn.Items?.FirstOrDefault(i => i.Id.ToString() == spawn.Root) ?? spawn.Items?.FirstOrDefault())?.Template.ToString()
                            : null;
                        string name = source == "container" ? (containerTpl is null ? "Container" : catalog.NameOf(containerTpl)) : "Loose loot";
                        if (ToHeatPoint(position, source, name, containerTpl) is { } point)
                        {
                            var key = (Math.Round(point.X, 1), Math.Round(point.Y, 1), Math.Round(point.Z, 1), source);
                            spatial[key] = point with { Weight = (spatial.GetValueOrDefault(key)?.Weight ?? 0) + count };
                        }
                        else { missing += count; if (source == "container") missingContainers += count; }
                    }
                    return count;
                }

                var (st, lo, error) = await Task.Run(() =>
                {
                    int staticCount = 0, looseCount = 0;
                    _simEntry = sim;
                    _simEntries = simulationConfig.Entries;
                    _simCompensate = compensate;
                    _simQuality = context is null ? configService.Config.Quality : simulationConfig.Quality;
                    try
                    {
                        for (int i = 0; i < raids; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var ammo = cloner.Clone(location.StaticAmmo) ?? [];
                            var counts = SimulationRaid.Run(counter, locationConfig.LootMaxSpawnLimits.GetValueOrDefault(mapId),
                                () => generator.GenerateStaticContainers(mapId, ammo).Sum(sp => CountLoot(sp, "container")),
                                () => location.LooseLoot?.Value is { } loose
                                    ? generator.GenerateDynamicLoot(cloner.Clone(loose)!, ammo, mapId).Sum(sp => CountLoot(sp, "loose"))
                                    : 0);
                            staticCount += counts.Static;
                            looseCount += counts.Loose;
                        }

                        return (staticCount, looseCount, (string?)null);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // Other loot generators can throw on maps they don't know (e.g. Lots of Loot on Icebreaker)
                        logger.Warning($"{ConfigService.LogPrefix} Simulation skipped {mapId}: {ex.GetType().Name}: {ex.Message}");
                        return (0, 0, (string?)ex.Message);
                    }
                    finally
                    {
                        _simEntry = null;
                        _simEntries = null;
                        _simCompensate = null;
                        _simQuality = null;
                    }
                }, ct);

                results.Add(new SimResult(mapId, MapName(mapId), raids, (double)st / raids, (double)lo / raids, error,
                    spatialMap is null || error is not null ? null : new HeatSample(spatial.Values.ToList(), missing, missingContainers)));
            }
        }
        finally
        {
            SimLock.Release();
        }

        return results;
    }

    /// <summary>Computed on the data before injection, otherwise the item itself would make every pool look "similar"</summary>
    public async Task<List<MapReach>> Preview(LootEntry entry)
    {
        await EnsurePoolIndex();
        var index = _poolIndex!.Result;
        var result = new List<MapReach>();
        if (catalog.Get(entry.Tpl) is not { } item)
        {
            return result;
        }

        var looseTargets = TargetCategories(entry.Loose.Mode, entry.Loose.Categories, item);

        foreach (string mapId in _maps.Keys.OrderBy(MapName))
        {
            if (!entry.AllowsMap(mapId))
            {
                continue;
            }

            var containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (entry.Static.Enabled)
            {
                containers = EligibleContainers(index, entry.Static, item, mapId);
            }

            int points = 0;
            if (entry.Loose.Enabled)
            {
                if (entry.Loose.Mode == TargetMode.All)
                {
                    points = index.LooseSpotCount.GetValueOrDefault(mapId);
                }
                else
                {
                    points = SpotsForCategories(index, mapId, looseTargets).Count;
                }
            }

            var names = containers.Select(catalog.NameOf).Distinct().OrderBy(n => n).ToList();
            result.Add(new MapReach(mapId, MapName(mapId), containers.Count, names, points));
        }

        return result;
    }

    private HashSet<string> EligibleContainers(PoolIndex index, StaticLootSettings settings, CatalogItem item, string mapId)
    {
        var onMap = index.MapContainers.GetValueOrDefault(mapId) ?? [];
        IEnumerable<string> candidates = settings.Mode switch
        {
            TargetMode.All => onMap,
            TargetMode.Selected => settings.Containers.Where(onMap.Contains),
            _ => TargetCategories(settings.Mode, settings.Categories, item)
                .SelectMany(category => (index.StaticContainers.GetValueOrDefault(category) ?? [])
                    .Where(pair => pair.Value.Contains(mapId)).Select(pair => pair.Key)),
        };
        return candidates.Where(id => Fits(new MongoId(id), item)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<int> SpotsForCategories(PoolIndex index, string mapId, IEnumerable<string> categories) =>
        categories.SelectMany(category => index.LooseSpots.GetValueOrDefault(category)?.GetValueOrDefault(mapId) ?? []).ToHashSet();

    private static HeatPoint? ToHeatPoint(Vector3? position, string source, string name, string? tpl = null) =>
        position is { } p && float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)
            // Zero vectors in stock container records are placeholders, not world positions.
            && !(source == "container" && p.X == 0 && p.Y == 0 && p.Z == 0)
            ? new(p.X, p.Y, p.Z, source, name, 1, string.IsNullOrEmpty(tpl) ? null : tpl) : null;

    public async Task<HeatSample> HeatLocations(LootEntry entry, string mapId)
    {
        await EnsurePoolIndex();
        if (!_maps.ContainsKey(mapId) || entry.Block || !entry.AllowsMap(mapId) || catalog.Get(entry.Tpl) is not { } item)
            return new([]);
        var index = _poolIndex!.Result;
        var points = new List<HeatPoint>();
        int missing = 0, missingContainers = 0;
        void Add(HeatPoint? point) { if (point is null) missing++; else points.Add(point); }
        if (entry.Static.Enabled && ChanceFor(entry.Static.ChancePercent, entry.Static.MapChances, mapId) > 0)
        {
            var allowed = EligibleContainers(index, entry.Static, item, mapId);
            foreach (var (container, point) in index.ContainerPositions.GetValueOrDefault(mapId) ?? [])
                if (allowed.Contains(container)) { Add(point); if (point is null) missingContainers++; }
        }
        if ((entry.Loose.Enabled && ChanceFor(entry.Loose.ChancePercent, entry.Loose.MapChances, mapId) > 0) || entry.CopiesOn(mapId) > 0)
        {
            var positions = index.LoosePositions.GetValueOrDefault(mapId) ?? [];
            var targets = TargetCategories(entry.Loose.Enabled ? entry.Loose.Mode : TargetMode.Similar, entry.Loose.Categories, item);
            var matching = entry.Loose.Enabled && entry.Loose.Mode == TargetMode.All
                ? positions.Keys.ToHashSet()
                : SpotsForCategories(index, mapId, targets);
            if (entry.CopiesOn(mapId) > 0 && !matching.Any(positions.ContainsKey)) matching = positions.Keys.ToHashSet();
            foreach (int id in matching) if (positions.TryGetValue(id, out var point)) Add(point);
        }
        return new(points, missing, missingContainers);
    }

    private List<(string Id, string Name)>? _containerCache;

    public async Task<List<(string Id, string Name)>> AllContainers()
    {
        await EnsurePoolIndex();
        return _containerCache ??= _poolIndex!.Result.MapContainers.Values
            .SelectMany(ids => ids)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(id => (id, catalog.NameOf(id)))
            .OrderBy(c => c.Item2)
            .ToList();
    }

    private bool Compensate => _simCompensate ?? configService.Config.CompensateLootMultipliers;

    public static bool LotsOfLootInstalled { get; } =
        AppDomain.CurrentDomain.GetAssemblies().Any(a => string.Equals(a.GetName().Name, "LotsofLoot", StringComparison.OrdinalIgnoreCase));

    private static double Multiplier(Dictionary<string, double> source, string mapId)
    {
        if (source.TryGetValue(mapId, out var value) || source.TryGetValue("default", out value))
        {
            return value;
        }

        return 1;
    }

    public double StaticRatio(string mapId)
    {
        double baseValue = Multiplier(_baseStatic, mapId);
        return baseValue > 0 ? Multiplier(locationConfig.StaticLootMultiplier, mapId) / baseValue : 1;
    }

    private double LooseRatio(string mapId, LooseBudget budget) =>
        budget.Ratio(Multiplier(_baseLoose, mapId), Multiplier(locationConfig.LooseLootMultiplier, mapId), fixedUseBudget: !LotsOfLootInstalled);

    public List<MultiplierInfo>? GetMultipliers()
    {
        if (!PoolIndexReady)
        {
            return null;
        }

        var stats = _poolIndex!.Result.LooseStats;
        return _maps.Keys
            .OrderBy(MapName)
            .Select(map => new MultiplierInfo(map, MapName(map), StaticRatio(map), LooseRatio(map, stats.GetValueOrDefault(map))))
            .ToList();
    }

    public List<ItemWarning> GetItemWarnings(string tplId)
    {
        var warnings = new List<ItemWarning>();
        if (catalog.Get(tplId) is not { IsCategory: false })
        {
            return warnings;
        }

        var tpl = new MongoId(tplId);

        if (itemFilterService.IsLootableItemBlacklisted(tpl))
        {
            warnings.Add(new(
                "Bloqueado pela blacklist de loot do servidor (configs/item.json → lootableItemBlacklist): nunca vai spawnar.",
                "Blocked by the server loot blacklist (configs/item.json → lootableItemBlacklist): it will never spawn.",
                true));
        }

        if (!seasonalEventService.SeasonalEventEnabled() && seasonalEventService.GetInactiveSeasonalEventItems().Contains(tpl))
        {
            warnings.Add(new(
                "Item de evento sazonal: o servidor só deixa spawnar enquanto o evento estiver ativo.",
                "Seasonal event item: the server only lets it spawn while its event is active.",
                true));
        }

        if (itemFilterService.IsItemBlacklisted(tpl))
        {
            warnings.Add(new(
                "Está na blacklist geral de itens do servidor (itens sem uso ou quebrados). Pode não funcionar no jogo.",
                "On the server's general item blacklist (unused or broken items). It may not work in game.",
                false));
        }

        if (templateTable.Items.TryGetValue(tpl, out var template) && template.IsQuestItem())
        {
            warnings.Add(new(
                "Item de quest: fora da quest dele pode se comportar de forma estranha.",
                "Quest item: outside its quest it may behave oddly.",
                false));
        }

        var limited = locationConfig.LootMaxSpawnLimits
            .Where(kv => kv.Value is not null && kv.Value.TryGetValue(tpl, out _))
            .Select(kv => $"{MapName(kv.Key)} ({kv.Value[tpl]})")
            .ToList();
        if (limited.Count > 0)
        {
            warnings.Add(new(
                $"O servidor limita quantos spawnam por raid em: {string.Join(", ", limited)}.",
                $"The server caps how many spawn per raid on: {string.Join(", ", limited)}.",
                false));
        }

        return warnings;
    }

    private const string RootItemId = "54009119af1c881c07000029";

    private readonly ConcurrentDictionary<MongoId, HashSet<string>> _ancestors = new();

    /// <summary>Every category above the item (direct parent first), without the generic root "Item"</summary>
    public HashSet<string> AncestorsOf(MongoId tpl)
    {
        return _ancestors.GetOrAdd(tpl, t =>
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = t;
            for (int depth = 0; depth < 32 && templateTable.Items.TryGetValue(current, out var template); depth++)
            {
                var parent = template.Parent.ToString();
                if (string.IsNullOrEmpty(parent) || parent == RootItemId)
                {
                    break;
                }

                result.Add(LootCategories.Current(parent));
                current = template.Parent;
            }

            return result;
        });
    }

    private HashSet<string> TargetCategories(TargetMode mode, List<string> categories, CatalogItem item)
    {
        return mode == TargetMode.Categories
            ? categories.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.ParentId };
    }

    private sealed class ItemStat
    {
        public Dictionary<string, (string Map, string Place, double Share)> Contributions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public double Share => Contributions.Values.Sum(value => value.Share);
        public int Pools => Contributions.Count;
        public HashSet<string> Places => Contributions.Values.Select(value => value.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void AddStat(Dictionary<string, ItemStat> bucket, string tpl, double share, string place, string map)
    {
        if (!bucket.TryGetValue(tpl, out var stat))
        {
            stat = new ItemStat();
            bucket[tpl] = stat;
        }

        string key = map + ":" + place;
        stat.Contributions[key] = (map, place, stat.Contributions.GetValueOrDefault(key).Share + share);
    }

    private sealed class PoolIndex
    {
        public Dictionary<string, List<(string Container, HeatPoint? Point)>> ContainerPositions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<int, HeatPoint?>> LoosePositions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, HashSet<string>>> StaticContainers { get; } = [];
        // Summed share of the pools each item appears in, used to rank the examples
        public Dictionary<string, Dictionary<string, ItemStat>> StaticItems { get; } = [];
        public Dictionary<string, Dictionary<string, HashSet<int>>> LooseSpots { get; } = [];
        public Dictionary<string, Dictionary<string, ItemStat>> LooseItems { get; } = [];
        public Dictionary<string, LooseBudget> LooseStats { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> MapContainers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> LooseSpotCount { get; } = new(StringComparer.OrdinalIgnoreCase);
        // Raw weights per container type and per loose loot spot, for the quality preview
        public Dictionary<string, List<Dictionary<MongoId, double>>> StaticPools { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<Dictionary<MongoId, double>>> LoosePools { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private Task<PoolIndex>? _poolIndex;
    private readonly Lock _poolIndexLock = new();

    public bool PoolIndexReady => _poolIndex is { IsCompletedSuccessfully: true };

    public async Task WarmPoolIndexAsync()
    {
        try { await EnsurePoolIndex(); }
        catch (Exception ex) { logger.Warning($"{ConfigService.LogPrefix} Pool preview unavailable; retry from the page: {ex.Message}"); }
    }

    public Task EnsurePoolIndex()
    {
        lock (_poolIndexLock)
        {
            if (_poolIndex is null || _poolIndex.IsFaulted || _poolIndex.IsCanceled) _poolIndex = Task.Run(BuildPoolIndex);
            return _poolIndex;
        }
    }

    private PoolIndex BuildPoolIndex()
    {
        var index = new PoolIndex();
        _bypass = true;
        try
        {
            foreach ((string mapId, Location location) in _maps)
            {
                index.ContainerPositions[mapId] = (RawValue(location.StaticContainers)?.StaticContainers ?? [])
                    .Where(c => c.Template?.Items is not null && c.Probability.GetValueOrDefault(1) > 0)
                    .Select(c =>
                    {
                        var root = c.Template!.Items!.FirstOrDefault(i => i.Id.ToString() == c.Template.Root) ?? c.Template.Items!.FirstOrDefault();
                        string tpl = root?.Template.ToString() ?? "";
                        return (tpl, ToHeatPoint(containerPositions.Resolve(mapId, c.Template.Id, c.Template.Position), "container", catalog.NameOf(tpl), tpl));
                    }).ToList();
                foreach ((MongoId containerId, StaticLootDetails details) in RawValue(location.StaticLoot) ?? [])
                {
                    var pool = details?.ItemDistribution?.ToList() ?? [];
                    double total = pool.Sum(d => (double)(d.RelativeProbability ?? 0));
                    if (total <= 0)
                    {
                        continue;
                    }

                    if (!index.MapContainers.TryGetValue(mapId, out var mapContainers))
                    {
                        mapContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        index.MapContainers[mapId] = mapContainers;
                    }

                    mapContainers.Add(containerId.ToString());
                    PoolList(index.StaticPools, mapId).Add(pool.GroupBy(d => d.Tpl).ToDictionary(g => g.Key, g => g.Sum(d => (double)(d.RelativeProbability ?? 0))));

                    foreach (var dist in pool)
                    {
                        foreach (string category in AncestorsOf(dist.Tpl))
                        {
                            var containers = Bucket(index.StaticContainers, category);
                            if (!containers.TryGetValue(containerId.ToString(), out var maps))
                            {
                                maps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                containers[containerId.ToString()] = maps;
                            }

                            maps.Add(mapId);
                            AddStat(Bucket(index.StaticItems, category), dist.Tpl.ToString(), (dist.RelativeProbability ?? 0) / total, containerId.ToString(), mapId);
                        }
                    }
                }

                var looseLoot = RawValue(location.LooseLoot);
                var allSpawnpoints = looseLoot?.Spawnpoints?.ToList() ?? [];
                index.LoosePositions[mapId] = [];
                index.LooseStats[mapId] = LooseBudget.Of(looseLoot);

                for (int spIndex = 0; spIndex < allSpawnpoints.Count; spIndex++)
                {
                    var sp = allSpawnpoints[spIndex];
                    if (sp.Template?.Items is null || sp.ItemDistribution is null || sp.Template.IsAlwaysSpawn == true)
                    {
                        continue;
                    }

                    index.LooseSpotCount[mapId] = index.LooseSpotCount.GetValueOrDefault(mapId) + 1;
                    if (sp.ItemDistribution.Sum(d => d.RelativeProbability ?? 0) > 0)
                        index.LoosePositions[mapId][spIndex] = ToHeatPoint(sp.Template.Position, "loose", "Loose loot");

                    var weights = sp.ItemDistribution
                        .Where(d => d.ComposedKey?.Key is not null)
                        .GroupBy(d => d.ComposedKey!.Key!)
                        .ToDictionary(g => g.Key, g => g.Sum(d => d.RelativeProbability ?? 0));
                    double total = weights.Values.Sum();
                    var roots = sp.Template.Items.Where(i => i.ComposedKey is not null).ToList();
                    if (total > 0)
                    {
                        PoolList(index.LoosePools, mapId).Add(roots.GroupBy(r => r.Template)
                            .ToDictionary(g => g.Key, g => g.Sum(r => weights.GetValueOrDefault(r.ComposedKey!))));
                    }

                    foreach (var root in roots)
                    {
                        foreach (string category in AncestorsOf(root.Template))
                        {
                            var spots = Bucket(index.LooseSpots, category);
                            if (!spots.TryGetValue(mapId, out var set))
                            {
                                set = [];
                                spots[mapId] = set;
                            }

                            set.Add(spIndex);

                            if (total > 0)
                            {
                                AddStat(Bucket(index.LooseItems, category), root.Template.ToString(), weights.GetValueOrDefault(root.ComposedKey!) / total, $"{mapId}:{spIndex}", mapId);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            _bypass = false;
        }

        return index;
    }

    /// <summary>
    /// Builds the value with only SPT's own transformers, so mods that log on every read (Lots of Loot) stay quiet
    /// </summary>
    private static T? RawValue<T>(LazyLoad<T>? lazy) where T : class
    {
        if (lazy is null)
        {
            return null;
        }

        try
        {
            var fields = typeof(LazyLoad<T>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
            var deserialize = fields.FirstOrDefault(f => f.FieldType == typeof(Func<T>))?.GetValue(lazy) as Func<T>;
            var transformers = fields.FirstOrDefault(f => f.FieldType == typeof(List<Func<T?, T?>>))?.GetValue(lazy) as List<Func<T?, T?>>;
            if (deserialize is not null && transformers is not null)
            {
                var spt = typeof(LazyLoad<T>).Assembly;
                T? value = deserialize();
                foreach (var transformer in transformers.ToList())
                {
                    if (transformer.Method.DeclaringType?.Assembly == spt)
                    {
                        value = transformer(value);
                    }
                }

                return value;
            }
        }
        catch
        {
        }

        return lazy.Value;
    }

    private static List<Dictionary<MongoId, double>> PoolList(Dictionary<string, List<Dictionary<MongoId, double>>> source, string mapId)
    {
        if (!source.TryGetValue(mapId, out var list))
        {
            list = [];
            source[mapId] = list;
        }

        return list;
    }

    /// <summary>Tier shares and the average item value per map, before and after the given quality settings</summary>
    public List<QualityPreviewRow>? QualityPreview(QualitySettings quality)
    {
        if (!PoolIndexReady)
        {
            return null;
        }

        var index = _poolIndex!.Result;
        int tierCount = quality.Basis == QualityBasis.Value ? quality.ValueTiers.Count : 4;
        int TierOf(MongoId tpl) => quality.Basis == QualityBasis.Value
            ? QualityWeights.ValueTierOf(quality.ValueTiers, PriceOf(tpl))
            : QualityWeights.RarityTierOf(RarityOf(tpl));

        var rows = new List<QualityPreviewRow>();
        foreach (string mapId in _maps.Keys.Where(quality.AllowsMap).OrderBy(MapName))
        {
            var pools = (quality.Containers ? index.StaticPools.GetValueOrDefault(mapId) ?? [] : [])
                .Concat(quality.LooseLoot ? index.LoosePools.GetValueOrDefault(mapId) ?? [] : [])
                .ToList();
            if (pools.Count == 0)
            {
                continue;
            }

            // Columns use the shared tiers, so maps with their own tiers stay comparable
            var multiplier = QualityMultiplierFor(quality, mapId);
            var before = new double[tierCount];
            var after = new double[tierCount];
            double valueBefore = 0, valueAfter = 0;
            foreach (var pool in pools)
            {
                Accumulate(pool, before, ref valueBefore);
                Accumulate(QualityWeights.Apply(pool, multiplier), after, ref valueAfter);
            }

            rows.Add(new QualityPreviewRow(mapId, MapName(mapId), valueBefore / pools.Count, valueAfter / pools.Count,
                Enumerable.Range(0, tierCount).Select(tier => new QualityTierShare(tier, before[tier] / pools.Count * 100, after[tier] / pools.Count * 100)).ToList()));
        }

        return rows;

        void Accumulate(IReadOnlyDictionary<MongoId, double> pool, double[] shares, ref double value)
        {
            double total = pool.Values.Sum();
            if (total <= 0) return;
            foreach (var (tpl, weight) in pool)
            {
                shares[TierOf(tpl)] += weight / total;
                value += weight / total * PriceOf(tpl);
            }
        }
    }

    private static Dictionary<string, T> Bucket<T>(Dictionary<string, Dictionary<string, T>> source, string key)
    {
        if (!source.TryGetValue(key, out var bucket))
        {
            bucket = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            source[key] = bucket;
        }

        return bucket;
    }

    public List<PoolCategory>? GetPoolCategories()
    {
        if (!PoolIndexReady)
        {
            return null;
        }

        var index = _poolIndex!.Result;
        return index.StaticItems.Keys
            .Union(index.LooseItems.Keys, StringComparer.OrdinalIgnoreCase)
            .Select(id => new PoolCategory(
                id,
                catalog.CategoryName(id),
                CategoryPath(id),
                (index.StaticItems.GetValueOrDefault(id)?.Keys ?? Enumerable.Empty<string>())
                    .Union(index.LooseItems.GetValueOrDefault(id)?.Keys ?? Enumerable.Empty<string>())
                    .Count()))
            .OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private string CategoryPath(string id)
    {
        var chain = AncestorsOf(new MongoId(id)).Reverse().Select(catalog.CategoryName).Append(catalog.CategoryName(id));
        return string.Join(" > ", chain);
    }

    public SimilarPool? GetSimilarPool(LootEntry entry, bool loose)
    {
        if (!PoolIndexReady || catalog.Get(entry.Tpl) is not { } item)
        {
            return null;
        }

        var index = _poolIndex!.Result;
        bool MapAllowed(string map) => entry.AllowsMap(map);
        var targets = loose
            ? TargetCategories(entry.Loose.Mode, entry.Loose.Categories, item)
            : TargetCategories(entry.Static.Mode, entry.Static.Categories, item);

        // A parent and a child category can both be selected, the same item's stats are only counted once
        var stats = new Dictionary<string, ItemStat>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in targets)
        {
            foreach (var (tpl, stat) in (loose ? index.LooseItems : index.StaticItems).GetValueOrDefault(category) ?? [])
            {
                if (!stats.TryGetValue(tpl, out var filtered)) { filtered = new ItemStat(); stats[tpl] = filtered; }
                foreach (var pair in stat.Contributions.Where(pair => MapAllowed(pair.Value.Map)))
                    filtered.Contributions.TryAdd(pair.Key, pair.Value);
            }
        }

        var others = stats
            .Where(kv => !kv.Key.Equals(item.Id, StringComparison.OrdinalIgnoreCase) && kv.Value.Pools > 0)
            .OrderByDescending(kv => kv.Value.Share)
            .Select(kv => catalog.Get(kv.Key) is { } other
                ? new PoolItem(other, kv.Value.Share / kv.Value.Pools * 100, kv.Value.Places.Count)
                : null)
            .OfType<PoolItem>()
            .ToList();

        var containers = new List<string>();
        int spots = 0;
        if (loose)
        {
            foreach (var map in _maps.Keys.Where(MapAllowed))
            {
                spots += SpotsForCategories(index, map, targets).Count;
            }
        }
        else
        {
            containers = targets
                .SelectMany(category => index.StaticContainers.GetValueOrDefault(category) ?? [])
                .Where(kv => kv.Value.Any(MapAllowed) && Fits(new MongoId(kv.Key), item))
                .Select(kv => catalog.NameOf(kv.Key))
                .Distinct()
                .OrderBy(n => n)
                .ToList();
        }

        string categoryName = string.Join(", ", targets.Select(catalog.CategoryName).OrderBy(n => n));
        return new SimilarPool(categoryName, others, containers, spots);
    }
}
