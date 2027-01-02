using SPTarkov.Server.Core.Models.Eft.Common;
using System.Reflection;
using CustomLootPool.Models;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Generators.Loot;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Services;
using SPTarkov.Server.Core.Services.Bot;
using SPTarkov.Server.Core.Services.InRaid;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Services.Profile;
using SPTarkov.Server.Core.Callbacks;

namespace CustomLootPool.Services;

/// <summary>Bot inventories and airdrops are generated on demand, so they are reached through small Harmony patches</summary>
[Injectable(InjectionType.Singleton)]
public class ExtraLootService(
    ItemCatalogService catalog,
    PresetHelper presetHelper,
    ICloner cloner,
    ISptLogger<ExtraLootService> logger,
    ProfileActivityService profileActivityService,
    LootInjectionService injection
)
{
    private static readonly HashSet<string> ScavRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "assault", "marksman", "cursedassault", "crazyassaultevent", "assaultgroup", "assaulttutorial",
    };

    internal static ExtraLootService? Instance { get; private set; }

    /// <summary>Map of the raid being generated, used by the map filter for bots and airdrops</summary>
    private static readonly AsyncLocal<string?> RequestMap = new();
    public string? CurrentMap => RequestMap.Value;

    internal static IDisposable EnterMap(string? map)
    {
        var previous = RequestMap.Value;
        RequestMap.Value = map?.ToLowerInvariant();
        return new MapScope(() => RequestMap.Value = previous);
    }
    private sealed class MapScope(Action restore) : IDisposable { public void Dispose() => restore(); }
    private IDisposable EnterSession(MongoId session) => EnterMap(profileActivityService.GetProfileActivityRaidData(session)?.RaidConfiguration?.Location);

    public void EnablePatches()
    {
        Instance = this;
        foreach (AbstractPatch patch in new AbstractPatch[] { new BotRequestPatch(), new AirdropRequestPatch(), new BotLootPatch(), new AirdropPatch(), new AirdropQualityPatch(), new LooseCasePatch() }
            .Concat(ProgressiveBotLootPatch.Target is null ? [] : new AbstractPatch[] { new ProgressiveBotLootPatch() }))
        {
            try
            {
                patch.Enable();
            }
            catch (Exception ex)
            {
                logger.Warning($"{ConfigService.LogPrefix} {patch.GetType().Name}: {ex.Message}");
            }
        }
    }

    private IEnumerable<LootEntry> Active(Func<LootEntry, bool> filter) => injection.EntriesFor(CurrentMap).Where(entry => !entry.Block && filter(entry));

    internal Dictionary<MongoId, double> AddBotLoot(string role, bool isPmc, string lootType, Dictionary<MongoId, double> pool)
    {
        // The secure container only holds the bot's own spare ammo and meds
        if (pool.Count == 0 || lootType == "SecuredContainer")
        {
            return pool;
        }

        var blocks = injection.BlocksFor(CurrentMap);
        if (blocks.Any)
        {
            pool = pool.Where(pair => !blocks.Removes(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        Func<BotLootSettings, bool>? slot = lootType switch
        {
            "Backpack" => b => b.Backpack,
            "Pocket" => b => b.Pockets,
            "Vest" => b => b.Vest,
            _ => null,
        };
        if (slot is null || pool.Count == 0)
        {
            return pool;
        }

        // The server passes its loot cache key, which is "role/difficulty" for bots with difficulty variants
        role = role.Split('/')[0];
        BotKind? kind = isPmc ? BotKind.Pmc
            : role.StartsWith("boss", StringComparison.OrdinalIgnoreCase) || role.StartsWith("follower", StringComparison.OrdinalIgnoreCase) ? BotKind.Boss
            : ScavRoles.Contains(role) ? BotKind.Scav : null;

        var entries = kind is not { } type ? [] : Active(e => e.Bots.Enabled && slot(e.Bots) && e.Bots.Allows(type))
            .Select(entry => (item: catalog.Get(entry.Tpl)!, chance: entry.Bots.SeparateChances
                ? LootInjectionService.ChanceFor(entry.Bots.SettingsOf(type).ChancePercent, entry.Bots.SettingsOf(type).MapChances, CurrentMap)
                : LootInjectionService.ChanceFor(entry.Bots.ChancePercent, entry.Bots.MapChances, CurrentMap)))
            .ToList();
        foreach (var (item, _) in entries.Where(entry => entry.chance <= 0))
        {
            pool = pool.Where(pair => !injection.Covers(item, pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        if (pool.Count == 0)
        {
            return pool;
        }

        if (injection.QualityFor(CurrentMap, quality => quality.Bots) is { } multiplier)
        {
            pool = QualityWeights.Apply(pool, multiplier).Where(pair => pair.Value > 0).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        var requested = entries.Where(entry => entry.chance > 0).SelectMany(entry =>
        {
            var members = entry.item.Items.Where(member => !blocks.Forbids(member.Id)).ToList();
            return members.Select(member => new KeyValuePair<MongoId, double>(new(member.Id), entry.chance / members.Count));
        }).ToList();
        return requested.Count == 0 ? pool : PoolWeights.Calculate(pool, requested)
            .Where(pair => pair.Value > 0).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    internal IEnumerable<List<Item>> AddAirdropLoot(IEnumerable<List<Item>> pool, string crateTemplate)
    {
        var blocks = injection.BlocksFor(CurrentMap);
        var entries = Active(e => e.Airdrops.Enabled && AirdropTypes.Matches(e.Airdrops, crateTemplate))
            .Select(e => (item: catalog.Get(e.Tpl)!, chance: LootInjectionService.ChanceFor(e.Airdrops.ChancePercent, e.Airdrops.MapChances, CurrentMap)))
            .ToList();
        var never = entries.Where(entry => entry.chance <= 0).Select(entry => entry.item).ToList();
        if (blocks.Any || never.Count > 0)
        {
            pool = pool.Where(items => items.Count == 0 || !(blocks.Removes(items[0].Template) || never.Any(item => injection.Covers(item, items[0].Template)))).ToList();
        }

        var extra = new List<List<Item>>();
        foreach (var (item, chance) in entries)
        {
            var choices = item.Items.Where(member => !blocks.Forbids(member.Id)).ToList();
            if (choices.Count > 0 && Random.Shared.NextDouble() * 100 < chance)
                extra.Add(CreateItem(new MongoId(choices[Random.Shared.Next(choices.Count)].Id)));
        }

        // Placed first so the crate always has room for them
        return extra.Count == 0 ? pool : extra.Concat(pool).ToList();
    }

    private const string WeaponCategoryId = "5422acb9af1c889c16000029";
    private const int AirdropRerolls = 6;

    /// <summary>
    /// Crates draw their items without weights, so each item is drawn again among extra rolls of the same kind,
    /// using the quality multipliers. The number of items, weapons and armors stays the same
    /// </summary>
    internal List<List<Item>> ApplyAirdropQuality(List<List<Item>> crate, Func<IEnumerable<List<Item>>> reroll)
    {
        if (injection.QualityFor(CurrentMap, quality => quality.Airdrops) is not { } multiplier || crate.Count == 0) return crate;
        (bool, bool) Kind(List<Item> items) => (items.Count > 1, injection.AncestorsOf(items[0].Template).Contains(WeaponCategoryId));
        var candidates = Enumerable.Range(0, AirdropRerolls).SelectMany(_ => reroll()).Where(items => items.Count > 0 && multiplier(items[0].Template) is not null)
            .GroupBy(Kind).ToDictionary(group => group.Key, group => group.ToList());
        return crate.Select(items =>
        {
            if (items.Count == 0 || multiplier(items[0].Template) is not { } own || !candidates.TryGetValue(Kind(items), out var others)) return items;
            double total = own + others.Sum(other => multiplier(other[0].Template) ?? 0);
            double roll = Random.Shared.NextDouble() * total - own;
            if (total <= 0 || roll < 0) return items;
            foreach (var other in others)
            {
                roll -= multiplier(other[0].Template) ?? 0;
                if (roll >= 0) continue;
                // Removed so the same rolled item can't be placed twice
                others.Remove(other);
                return other;
            }
            return items;
        }).ToList();
    }

    private List<Item> CreateItem(MongoId tpl)
    {
        if (presetHelper.HasPreset(tpl) && presetHelper.GetDefaultPreset(tpl) is { Items.Count: > 0 } preset)
        {
            var items = cloner.Clone(preset.Items)!.ReplaceIDs().ToList();
            var ids = items.Select(i => i.Id.ToString()).ToHashSet();
            var root = items.First(i => i.ParentId is null || !ids.Contains(i.ParentId));
            root.ParentId = null;
            root.SlotId = null;
            // Airdrop loot is found in raid; presets came without that flag
            root.Upd ??= new Upd();
            root.Upd.SpawnedInSession = true;
            items.Remove(root);
            items.Insert(0, root);
            return items;
        }

        return [new Item { Id = new MongoId(), Template = tpl, Upd = new Upd { StackObjectsCount = 1, SpawnedInSession = true } }];
    }

    private sealed class BotRequestPatch : AbstractPatch
    {
        protected override MethodBase? GetTargetMethod() =>
            typeof(BotCallbacks).GetMethod(nameof(BotCallbacks.GenerateBots));

        [PatchPrefix]
        public static void Prefix(MongoId sessionID, out IDisposable? __state) => __state = Instance?.EnterSession(sessionID);
        [PatchFinalizer]
        public static Exception? Finalizer(Exception? __exception, IDisposable? __state) { __state?.Dispose(); return __exception; }
    }

    private sealed class AirdropRequestPatch : AbstractPatch
    {
        protected override MethodBase? GetTargetMethod() => typeof(LocationCallbacks).GetMethod(nameof(LocationCallbacks.GetAirdropLoot));
        [PatchPrefix]
        public static void Prefix(MongoId sessionID, out IDisposable? __state) => __state = Instance?.EnterSession(sessionID);
        [PatchFinalizer]
        public static Exception? Finalizer(Exception? __exception, IDisposable? __state) { __state?.Dispose(); return __exception; }
    }

    private sealed class BotLootPatch : AbstractPatch
    {
        protected override MethodBase? GetTargetMethod() =>
            typeof(BotLootCacheService).GetMethod(nameof(BotLootCacheService.GetLootFromCache));

        [PatchPostfix]
        public static void Postfix(string botRole, bool isPmc, string lootType, ref Dictionary<MongoId, double> __result)
        {
            if (Instance is { } service && __result is not null)
            {
                __result = service.AddBotLoot(botRole, isPmc, lootType, __result);
            }
        }
    }

    /// <summary>Acid's Progressive Bot System picks loot from its own copy of the server's cache during raids</summary>
    private sealed class ProgressiveBotLootPatch : AbstractPatch
    {
        internal static MethodBase? Target => AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("ProgressiveBotSystem.Services.CustomBotLootCacheService"))
            .FirstOrDefault(type => type is not null)?.GetMethod("GetLootFromCache");

        protected override MethodBase? GetTargetMethod() => Target;

        [PatchPostfix]
        public static void Postfix(string botRole, bool isPmc, string lootType, ref Dictionary<MongoId, double> __result) =>
            BotLootPatch.Postfix(botRole, isPmc, lootType, ref __result);
    }

    /// <summary>Some mods fill the cases lying on the map after the spots are drawn, so blocked items are also removed from inside them</summary>
    private sealed class LooseCasePatch : AbstractPatch
    {
        protected override MethodBase? GetTargetMethod() => typeof(LocationLootGenerator).GetMethod(nameof(LocationLootGenerator.GenerateDynamicLoot));

        [PatchPostfix]
        public static void Postfix(string locationName, List<SpawnpointTemplate> __result)
        {
            if (Instance is { } service && __result is not null)
            {
                service.StripCases(locationName, __result);
            }
        }
    }

    internal void StripCases(string map, List<SpawnpointTemplate> spawns)
    {
        var blocks = injection.BlocksFor(map);
        if (!blocks.Any) return;
        foreach (var spawn in spawns)
        {
            if (spawn.Items?.ToList() is not { Count: > 1 } items) continue;
            // Only items lying in a case, not weapon parts or loaded ammo. Lots of Loot sets the slot but no location
            var removed = items.Skip(1).Where(item => (item.SlotId == "main" || item.Location?.Value is ItemLocation) && blocks.Removes(item.Template)).Select(item => item.Id.ToString()).ToHashSet();
            if (removed.Count == 0) continue;
            for (int before = 0; before != removed.Count;)
            {
                before = removed.Count;
                removed.UnionWith(items.Where(item => item.ParentId is { } parent && removed.Contains(parent)).Select(item => item.Id.ToString()));
            }

            spawn.Items = items.Where(item => !removed.Contains(item.Id.ToString())).ToList();
        }
    }

    private sealed class AirdropQualityPatch : AbstractPatch
    {
        [ThreadStatic]
        private static bool _rerolling;

        protected override MethodBase? GetTargetMethod() => typeof(LootGenerator).GetMethod(nameof(LootGenerator.CreateRandomLoot));

        [PatchPostfix]
        public static void Postfix(LootGenerator __instance, LootRequest options, ref IEnumerable<List<Item>> __result)
        {
            if (_rerolling || options is not AirdropLootRequest || Instance is not { } service) return;
            _rerolling = true;
            try { __result = service.ApplyAirdropQuality(__result.ToList(), () => __instance.CreateRandomLoot(options)); }
            catch (Exception ex) { service.Warn(ex); }
            finally { _rerolling = false; }
        }
    }

    private void Warn(Exception ex) => logger.Warning($"{ConfigService.LogPrefix} Airdrop loot quality skipped: {ex.Message}");

    private sealed class AirdropPatch : AbstractPatch
    {
        protected override MethodBase? GetTargetMethod() =>
            // the two-argument overload only calls this one, so patching both would add the loot twice
            typeof(AirdropService).GetMethod("GetLootThatFitsContainer", BindingFlags.Instance | BindingFlags.NonPublic,
                [typeof(Item), typeof(IEnumerable<List<Item>>), typeof(int)]);

        [PatchPrefix]
        public static void Prefix(Item container, ref IEnumerable<List<Item>> crateLootPool)
        {
            if (Instance is { } service)
            {
                crateLootPool = service.AddAirdropLoot(crateLootPool, container.Template.ToString());
            }
        }
    }
}
