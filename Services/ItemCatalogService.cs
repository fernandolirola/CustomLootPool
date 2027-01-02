using CustomLootPool.Models;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Items;
using SPTarkov.Server.Core.Services.Locales;

namespace CustomLootPool.Services;

public sealed record CatalogItem(string Id, string Name, string ShortName, string ParentId, string ParentName, int Width, int Height)
{
    /// <summary>Set when this stands for a whole category: the items it covers</summary>
    public IReadOnlyList<CatalogItem>? Members { get; init; }
    public bool IsCategory => Members is not null;
    internal IReadOnlyList<CatalogItem> Items => Members ?? [this];
    public string IconUrl => $"https://assets.tarkov.dev/{Id}-icon.webp";
    public string ImageUrl => $"https://assets.tarkov.dev/{Id}-grid-image.webp";
}

/// <summary>Item names come from the server's locale, not the page language</summary>
[Injectable(InjectionType.Singleton)]
public sealed class ItemCatalogService(TemplateTable templateTable, LocaleService localeService, ItemFilterService? itemFilterService = null)
{
    private Dictionary<string, CatalogItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, CatalogItem> _groups = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _englishNames = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _categoryNames = new(StringComparer.OrdinalIgnoreCase);

    public static readonly IReadOnlyDictionary<string, string> MapNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["bigmap"] = "Customs",
        ["factory4_day"] = "Factory (day)",
        ["factory4_night"] = "Factory (night)",
        ["interchange"] = "Interchange",
        ["laboratory"] = "The Lab",
        ["labyrinth"] = "Labyrinth",
        ["lighthouse"] = "Lighthouse",
        ["rezervbase"] = "Reserve",
        ["sandbox"] = "Ground Zero",
        ["sandbox_high"] = "Ground Zero (21+)",
        ["shoreline"] = "Shoreline",
        ["tarkovstreets"] = "Streets of Tarkov",
        ["woods"] = "Woods",
        ["icebreaker"] = "Icebreaker",
        ["terminal"] = "Terminal",
        ["laboratory_dark"] = "The Lab (blackout)",
        ["laboratory_event"] = "Infected Lab",
        ["factory_event"] = "Infected Factory",
        ["sandbox_start"] = "Ground Zero (first raid)",
    };

    private static readonly Dictionary<string, string> PortugueseMapNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["factory4_day"] = "Factory (dia)",
        ["factory4_night"] = "Factory (noite)",
        ["laboratory_dark"] = "The Lab (apag\u00e3o)",
        ["laboratory_event"] = "Lab infectado",
        ["factory_event"] = "Factory infectada",
        ["sandbox_start"] = "Ground Zero (primeira raid)",
    };

    public static string MapName(string id, bool portuguese = false) =>
        (portuguese ? PortugueseMapNames.GetValueOrDefault(id) : null) ?? MapNames.GetValueOrDefault(id) ?? id;

    public void Build()
    {
        var locale = localeService.GetLocaleDb();
        var english = localeService.GetLocaleDb("en");
        var items = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var englishNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The locale has empty names for some entries, such as the mechanical keys category
        string? LocaleName(MongoId id) => locale.GetValueOrDefault($"{id} Name") is { Length: > 0 } name ? name : null;
        var categoryNames = templateTable.Items
            .Where(kv => !string.Equals(kv.Value.Type, "Item", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(
                kv => kv.Key.ToString(),
                kv => LocaleName(kv.Key) ?? SplitCamel(kv.Value.Name ?? kv.Key.ToString()),
                StringComparer.OrdinalIgnoreCase);

        foreach ((MongoId id, TemplateItem template) in templateTable.Items)
        {
            if (!string.Equals(template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string key = id.ToString();
            string name = LocaleName(id) ?? template.Name ?? key;
            string shortName = locale.GetValueOrDefault($"{key} ShortName") ?? string.Empty;
            string parentId = LootCategories.Current(template.Parent.ToString());
            string parentName = categoryNames.GetValueOrDefault(parentId, parentId);

            items[key] = new CatalogItem(
                key,
                name,
                shortName,
                parentId,
                parentName,
                template.Properties?.Width ?? 1,
                template.Properties?.Height ?? 1
            );

            if (english.TryGetValue($"{key} Name", out var en))
            {
                englishNames[key] = en;
            }
        }

        _groups = BuildGroups(items, categoryNames);
        foreach (string id in _groups.Keys)
        {
            if (english.TryGetValue($"{id} Name", out var en)) englishNames[id] = en;
        }
        _items = items;
        _categoryNames = categoryNames;
        _englishNames = englishNames;
    }

    private static readonly HashSet<string> GenericCategories = new(StringComparer.OrdinalIgnoreCase) { "Item", "CompoundItem", "StackableItem", "SearchableItem" };

    /// <summary>Categories only cover items a player can normally find: in the handbook, not blacklisted and not for quests</summary>
    private Dictionary<string, CatalogItem> BuildGroups(Dictionary<string, CatalogItem> items, Dictionary<string, string> names)
    {
        var handbook = templateTable.Handbook?.Items?.Where(item => item.Price > 0).Select(item => item.Id).ToHashSet();
        var members = new Dictionary<string, List<CatalogItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, item) in items)
        {
            var tpl = new MongoId(id);
            if (templateTable.Items[tpl].Properties?.QuestItem == true || handbook?.Contains(tpl) == false
                || itemFilterService?.IsLootableItemBlacklisted(tpl) == true || itemFilterService?.IsItemBlacklisted(tpl) == true) continue;
            var current = templateTable.Items[tpl].Parent;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int depth = 0; depth < 32 && templateTable.Items.TryGetValue(current, out var category); depth++)
            {
                string group = LootCategories.Current(current.ToString());
                if (!GenericCategories.Contains(category.Name ?? "") && seen.Add(group))
                {
                    if (!members.TryGetValue(group, out var list)) members[group] = list = [];
                    list.Add(item);
                }
                current = category.Parent;
            }
        }
        return members.ToDictionary(pair => pair.Key, pair => Group(pair.Key, names.GetValueOrDefault(pair.Key, pair.Key), pair.Value), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Its parent is the category itself, so "similar items" means the pools that already hold its items</summary>
    internal static CatalogItem Group(string id, string name, List<CatalogItem> members) => new(id, name, "", id, name, 1, 1) { Members = members };

    /// <summary>Picks up items other mods add after the server started</summary>
    public void EnsureFresh()
    {
        if (templateTable.Items.Count(kv => string.Equals(kv.Value.Type, "Item", StringComparison.OrdinalIgnoreCase)) != _items.Count)
        {
            Build();
        }
    }

    public CatalogItem? Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return _items.GetValueOrDefault(id.Trim()) ?? _groups.GetValueOrDefault(id.Trim());
    }

    public string NameOf(string id) => Get(id)?.Name ?? id;

    public string CategoryName(string id) => _categoryNames.GetValueOrDefault(id) ?? Get(id)?.Name ?? id;

    private static string SplitCamel(string name)
    {
        var spaced = System.Text.RegularExpressions.Regex.Replace(name.Replace('_', ' '), "(?<=[a-z])(?=[A-Z])", " ");
        return spaced.Length > 0 ? char.ToUpperInvariant(spaced[0]) + spaced[1..] : spaced;
    }

    public bool Exists(string id) => _items.ContainsKey(id) || _groups.ContainsKey(id);

    public IEnumerable<CatalogItem> Search(string? text, int max = 40)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        text = text.Trim();

        if (Get(text) is { } exact)
        {
            return [exact];
        }

        var groups = _groups.Values
            .Select(group => (group, score: Score(group, text)))
            .Where(x => x.score >= 50)
            .OrderByDescending(x => x.score)
            .ThenBy(x => x.group.Name)
            .Take(5)
            .Select(x => x.group)
            .ToList();
        return groups.Concat(_items.Values
            .Select(item => (item, score: Score(item, text)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ThenBy(x => x.item.Name)
            .Take(max - groups.Count)
            .Select(x => x.item));
    }

    private int Score(CatalogItem item, string text)
    {
        var en = _englishNames.GetValueOrDefault(item.Id) ?? string.Empty;

        if (item.ShortName.Equals(text, StringComparison.OrdinalIgnoreCase)) return 100;
        if (item.Name.Equals(text, StringComparison.OrdinalIgnoreCase) || en.Equals(text, StringComparison.OrdinalIgnoreCase)) return 90;
        if (item.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase) || en.StartsWith(text, StringComparison.OrdinalIgnoreCase)) return 70;
        if (item.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || en.Contains(text, StringComparison.OrdinalIgnoreCase)) return 50;
        if (item.ShortName.Contains(text, StringComparison.OrdinalIgnoreCase)) return 40;
        if (item.Id.StartsWith(text, StringComparison.OrdinalIgnoreCase)) return 30;
        return 0;
    }
}
