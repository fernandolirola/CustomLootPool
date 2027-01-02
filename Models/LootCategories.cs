namespace CustomLootPool.Models;

internal static class LootCategories
{
    internal const string BarterItem = "5448eb774bdc2d0a728b4567";

    /// <summary>5.0 left only locked crates and cases here, and almost no map loot, so its parent category stands in for it</summary>
    internal const string Other = "590c745b86f7743cc433c5f2";

    internal static string Current(string category) => category.Equals(Other, StringComparison.OrdinalIgnoreCase) ? BarterItem : category;
}
