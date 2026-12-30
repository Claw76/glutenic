using DeadworksManaged.Api;

public enum LootItemType { Weapon = 0, Vitality = 1, Spirit = 2 }

public sealed record LootItem(
	string Name,
	string DisplayName,
	string Description,
	string Effects,
	string IconSrc,
	int Tier,
	LootItemType Type,
	bool RequiresStreetBrawl,
	bool RequiresChargedAbility,
	bool ExcludedFromStreetBrawlDraft,
	Heroes[] DisabledHeroes);

/// <summary>A box key: tier, plus optional category in TypeAndTier layout.</summary>
public readonly record struct LootBox(int Tier, LootItemType? Type)
{
	public override string ToString() => Type is { } t ? $"Tier {Tier} {t}" : $"Tier {Tier}";
}

/// <summary>Box availability computed from pool, layout, hero eligibility, owned items and capacity.</summary>
public readonly record struct LootBoxOption(LootBox Box, int Price, bool Enabled, string? DisabledReason, int EligibleCount);

public static class LootboxCatalog
{
	public const int MinTier = 1;
	public const int MaxTier = 5;
	public const int DefaultItemSlots = 9;
	public const int MaxItemSlots = 12;
	public static readonly int[] TierPrices = [0, 800, 1600, 3200, 6400, 9999];

	private static Dictionary<string, LootItem> _items = [];

	/// <summary>Empty until <see cref="Use"/>.</summary>
	public static IReadOnlyCollection<LootItem> Items => _items.Values;

	public static void Use(IEnumerable<LootItem> items) =>
		_items = items.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);

	private static readonly HashSet<Heroes> ChargedHeroes =
	[
		Heroes.Astro, Heroes.Hornet, Heroes.Kelvin, Heroes.Mirage, Heroes.Necro, Heroes.Priest,
		Heroes.Shiv, Heroes.Viper, Heroes.Wraith,
	];

	public static int TierPrice(int tier) => tier >= MinTier && tier <= MaxTier ? TierPrices[tier] : 0;
	public static int HalfPrice(int value) => value / 2;
	public static LootItem? FindItem(string? name) => !string.IsNullOrWhiteSpace(name) && _items.TryGetValue(name, out var item) ? item : null;
	public static string DisplayName(string itemName) => FindItem(itemName)?.DisplayName ?? itemName;

	public static bool IsEligible(
		LootItem item, LootPool pool, int tier, LootItemType? type, Heroes hero,
		IReadOnlyCollection<string> owned, int totalSlots = DefaultItemSlots, string? excludeItem = null) =>
		item.Tier == tier && (type ?? item.Type) == item.Type
		&& !(pool == LootPool.Random ? item.RequiresStreetBrawl : item.ExcludedFromStreetBrawlDraft)
		&& (!item.RequiresChargedAbility || ChargedHeroes.Contains(hero))
		&& !item.DisabledHeroes.Contains(hero)
		&& !item.Name.Equals(excludeItem, StringComparison.OrdinalIgnoreCase)
		&& owned.Count < totalSlots && !OwnedContains(owned, item.Name);

	public static bool OwnedContains(IReadOnlyCollection<string> owned, string itemName) =>
		owned.Contains(itemName, StringComparer.OrdinalIgnoreCase);

	public static List<LootItem> EligibleItems(
		LootboxSettings settings, LootBox box, Heroes hero, IReadOnlyCollection<string> owned,
		int totalSlots = DefaultItemSlots, string? excludeItem = null) =>
		settings.Layout == BoxLayout.TypeAndTier && box.Type == null ? [] : [.. Items.Where(item => IsEligible(item, settings.Pool,
			box.Tier, settings.Layout == BoxLayout.TypeAndTier ? box.Type : null, hero, owned, totalSlots, excludeItem))];

	private static IEnumerable<LootBox> Boxes(BoxLayout layout) =>
		from tier in Enumerable.Range(MinTier, MaxTier)
		from type in layout == BoxLayout.Tier ? [null] : Enum.GetValues<LootItemType>().Cast<LootItemType?>()
		select new LootBox(tier, type);

	public static LootBoxOption EvaluateBox(
		LootboxSettings settings, LootBox box, Heroes hero, IReadOnlyCollection<string> owned,
		int totalSlots = DefaultItemSlots)
	{
		int price = TierPrice(box.Tier);
		int count = EligibleItems(settings, box, hero, owned, totalSlots).Count;
		string? reason = price == 0 ? $"Tier must be {MinTier}-{MaxTier}."
			: settings.Layout == BoxLayout.Tier && box.Type.HasValue ? "Tier layout uses one box per tier."
			: settings.Layout == BoxLayout.TypeAndTier && !box.Type.HasValue ? "Choose Weapon, Vitality or Spirit."
			: count > 0 ? null
			: owned.Count >= totalSlots ? $"Inventory full ({owned.Count}/{totalSlots} item slots)."
			: EligibleItems(settings, box, hero, [], totalSlots).Count > 0 ? "All eligible items for this box are already owned."
			: $"No eligible {(settings.Pool == LootPool.StreetBrawl ? "Street Brawl draft" : "shop")} items for {box} and this hero.";
		return new LootBoxOption(box, price, reason == null, reason, reason == null ? count : 0);
	}

	public static IReadOnlyList<LootBoxOption> EvaluateBoxes(
		LootboxSettings settings, Heroes hero, IReadOnlyCollection<string> owned, int totalSlots = DefaultItemSlots) =>
		[.. Boxes(settings.Layout).Select(box => EvaluateBox(settings, box, hero, owned, totalSlots))];

	public static string TypeLabel(LootItemType type) => type.ToString();

	public static string PoolLabel(LootPool pool) => pool == LootPool.StreetBrawl ? "Street Brawl" : "Random";
	public static string LayoutLabel(BoxLayout layout) => layout == BoxLayout.TypeAndTier ? "Type and tier" : "Tier only";
}
