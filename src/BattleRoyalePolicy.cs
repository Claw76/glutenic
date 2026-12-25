using DeadworksManaged.Api;

/// <param name="Team">The combat team, which nobody else is on.</param>
public sealed record BattleRoyaleEntrant(ulong Key, int Team, string Name, bool Eliminated = false);

/// <summary>Decides who is still in the match. Nobody returns after an elimination, even if the engine respawns them.</summary>
public sealed class BattleRoyaleState
{
	private List<BattleRoyaleEntrant> _entrants = [];

	public IReadOnlyList<BattleRoyaleEntrant> Entrants => _entrants;
	public bool Started => _entrants.Count > 0;
	public int AliveCount => _entrants.Count(e => !e.Eliminated);
	public bool Finished => Started && AliveCount <= 1;

	/// <summary>Null while the match runs, and after a draw.</summary>
	public BattleRoyaleEntrant? Winner => AliveCount == 1 ? _entrants.First(e => !e.Eliminated) : null;

	public bool Start(IEnumerable<BattleRoyaleEntrant> entrants)
	{
		if (Started)
			return false;
		_entrants = [.. entrants.DistinctBy(e => e.Key)];
		return Started;
	}

	public BattleRoyaleEntrant? Find(ulong key) => _entrants.Find(e => e.Key == key);

	public bool IsEliminated(ulong key) => Find(key)?.Eliminated == true;

	/// <summary>Eliminates everyone who is missing from <paramref name="present"/>, and returns them.</summary>
	public IReadOnlyList<BattleRoyaleEntrant> Observe(IReadOnlySet<ulong> present)
	{
		List<BattleRoyaleEntrant> eliminated = [];
		if (Finished)
			return eliminated;
		for (int i = 0; i < _entrants.Count; i++)
			if (!_entrants[i].Eliminated && !present.Contains(_entrants[i].Key))
				eliminated.Add(_entrants[i] = _entrants[i] with { Eliminated = true });
		return eliminated;
	}
}

internal static class BattleRoyalePolicy
{
	public const string Rules =
		"Everyone fights alone and the last survivor wins. Tough Crates give a random item. "
		+ "There are no troopers or objectives, and there is no shrinking circle.";

	public static ulong PlayerKey(ulong steamId, int slot) =>
		steamId != 0 ? steamId : 0x8000000000000000UL | (uint)slot;

	private static readonly HashSet<string> Objectives = new(StringComparer.OrdinalIgnoreCase)
	{
		"npc_trooper", "npc_trooper_boss", "npc_boss_tier1", "npc_boss_tier2", "npc_boss_tier3", "npc_boss_tier3core",
		"npc_barrack_boss", "npc_base_defense_sentry", "npc_midboss",
	};

	public static bool IsObjective(string? designerName) => designerName != null && Objectives.Contains(designerName);

	/// <summary>Seasonal versions have a suffix.</summary>
	public static bool IsToughCrate(string? subclass) =>
		subclass?.StartsWith("citadel_breakable_prop_tough_crate", StringComparison.OrdinalIgnoreCase) == true;

	/// <summary>Ordinary shop items of every tier that this hero can use and does not own.</summary>
	public static List<LootItem> EligibleItems(Heroes hero, IReadOnlyCollection<string> owned, int totalSlots) =>
		[.. LootboxCatalog.Items.Where(item => LootboxCatalog.IsEligible(item, LootPool.Random, item.Tier, null, hero, owned, totalSlots))];

	public static bool TryPickItem(
		Heroes hero, IReadOnlyCollection<string> owned, int totalSlots, Random rng, out LootItem item, out string reason)
	{
		var items = EligibleItems(hero, owned, totalSlots);
		item = items.Count > 0 ? items[rng.Next(items.Count)] : null!;
		reason = items.Count > 0 ? ""
			: owned.Count >= totalSlots ? $"Inventory full ({owned.Count}/{totalSlots})."
			: "No eligible items for this hero.";
		return items.Count > 0;
	}
}

/// <summary>What the engine does not know about a running Battle Royale.</summary>
internal sealed class SavedBattleRoyale
{
	public List<BattleRoyaleEntrant> Entrants { get; set; } = [];
	public bool OutcomeApplied { get; set; }
	/// <summary>Entity handles of Tough Crates that nobody has broken yet.</summary>
	public List<uint> IntactCrates { get; set; } = [];
}
