using SPTarkov.Server.Core.Models.Eft.Common;

namespace CustomLootPool.Services;

/// <summary>How many loose loot spots a map rolls. Fixed = spots that spawn outside the roll (forced and always-spawn ones)</summary>
internal readonly record struct LooseBudget(double Mean, int Rollable, double Fixed)
{
    internal static LooseBudget Of(LooseLoot? loot)
    {
        var spawnpoints = loot?.Spawnpoints?.ToList() ?? [];
        // Entries sharing a template id are places of one spot, which spawns once
        double always = spawnpoints.Where(sp => sp.Template?.IsAlwaysSpawn == true)
            .GroupBy(sp => sp.Template!.Id)
            .Sum(places => Math.Min(1, places.Sum(sp => sp.Probability ?? 1)));
        int forced = loot?.SpawnpointsForced?.Select(sp => sp.Template?.Id).Distinct().Count() ?? 0;
        return new(
            loot?.SpawnpointCount?.Mean ?? 0,
            spawnpoints.Count(sp => sp.Template?.IsAlwaysSpawn != true && (sp.Probability ?? 0) is > 0 and < 1),
            always + forced);
    }

    /// <summary>
    /// Loose loot can't pick more spots than the map has, so a x50 multiplier usually means "every spot" rather than 50x the items.
    /// The server takes the fixed spots out of the multiplied count; Lots of Loot rolls them on top (fixedUseBudget = false)
    /// </summary>
    internal double Ratio(double baseMultiplier, double multiplier, bool fixedUseBudget)
    {
        double baseline = Math.Min(baseMultiplier * Mean - Fixed, Rollable);
        double current = Math.Min(multiplier * Mean - (fixedUseBudget ? Fixed : 0), Rollable);
        return baseline > 0 && current > 0 ? current / baseline : 1;
    }
}
