using Glutenic.Content;

/// <summary>The shop items in Valve's data, without unused, test and seasonal ones.</summary>
internal sealed class ItemData
{
	private readonly KvNode _abilities;
	private readonly HashSet<string> _neverDrafted;
	private readonly Dictionary<string, Dictionary<string, KvNode>> _resolved = [];

	public ItemData(KvNode abilities, KvNode heroes)
	{
		_abilities = abilities;
		_neverDrafted = heroes["hero_base"]?["m_mapItemDraftBucketing"]?.Members
			.Where(item => item.Value["m_flWeight"]?.Number == 0).Select(item => item.Key).ToHashSet() ?? [];
	}

	/// <summary>Whether Street Brawl never offers this item.</summary>
	public bool IsNeverDrafted(string name) => _neverDrafted.Contains(name);

	/// <summary>Item names with their members, including inherited ones.</summary>
	public IEnumerable<(string Name, IReadOnlyDictionary<string, KvNode> Members)> Items()
	{
		foreach (var (name, item) in _abilities.Members)
			if (item.IsObject && !name.StartsWith('_') && item["_not_pickable"] == null
				&& Resolve(name) is var members && IsActive(name, members))
				yield return (name, members);
	}

	private static bool IsActive(string name, Dictionary<string, KvNode> item)
	{
		bool IsTrue(string member) => item.GetValueOrDefault(member) is { IsTrue: true };
		return item.GetValueOrDefault("m_eAbilityType")?.Text == "EAbilityType_Item"
			&& item.GetValueOrDefault("m_iItemTier") is { IsEmpty: false }
			&& !IsTrue("m_bDisabled")
			&& !IsTrue("m_bInDevelopment")
			&& !name.StartsWith("item_projectile_test")
			// Keep Valve's seasonal items as they are, including their upgrades.
			&& !item.ContainsKey("m_eChristmasBrokerTier")
			&& item.GetValueOrDefault("m_strShopIconLarge")?.Text?.Contains("/seasonal/christmas/") != true;
	}

	private Dictionary<string, KvNode> Resolve(string name)
	{
		if (_resolved.TryGetValue(name, out var merged))
			return merged;
		_resolved[name] = merged = [];
		if (_abilities[name] is not { IsObject: true } entry)
			return merged;
		var parents = (entry["_multibase"]?.Items ?? []).Append(entry["_base"]);
		foreach (var parent in parents)
			if (parent?.Text is { Length: > 0 } key)
				foreach (var (member, value) in Resolve(key))
					merged[member] = value;
		foreach (var (member, value) in entry.Members)
			merged[member] = value;
		return merged;
	}
}
