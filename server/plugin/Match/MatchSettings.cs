public enum MatchRules { Normal, StreetBrawl }

/// <summary>Only these map/rules pairs can be requested from the engine.</summary>
public sealed record MatchTarget
{
	public static readonly MatchTarget Brawl = new("dl_midtown", "Midtown", MatchRules.StreetBrawl, 4);
	public static readonly MatchTarget Midtown = new("dl_midtown", "Midtown", MatchRules.Normal, 6);
	public static readonly MatchTarget Harbor = new("dl_harbor", "Harbor", MatchRules.Normal, 4);
	public static readonly IReadOnlyList<MatchTarget> All = [Brawl, Midtown, Harbor];

	public string Map { get; }
	public string MapName { get; }
	public MatchRules Rules { get; }
	public int TeamSize { get; }

	private MatchTarget(string map, string mapName, MatchRules rules, int teamSize) =>
		(Map, MapName, Rules, TeamSize) = (map, mapName, rules, teamSize);

	public static MatchTarget Find(string map, MatchRules rules) =>
		All.First(t => t.Map == map && t.Rules == rules);

	public bool RequiresReload(string loadedMap, MatchRules? initializedRules) =>
		Map != loadedMap || Rules != initializedRules;
}

public enum LootPool { Random, StreetBrawl }
public enum BoxLayout { Tier, TypeAndTier }
public sealed record LootboxSettings(LootPool Pool = LootPool.Random, BoxLayout Layout = BoxLayout.Tier);

// Multipliers relative to unmodified gameplay. Charge speed is the effective target,
// including any reduction the engine already applies to the recharge interval.
public sealed record MayhemSettings(
	double AbilityCooldown = 0.5,
	double UltimateCooldown = 0.7,
	double ItemCooldown = 1,
	double ChargeSpeed = 2,
	double ReloadSpeed = 1,
	double FireRate = 1.5,
	double AbilityDuration = 1);

public sealed record HarborBalanceSettings;

public sealed record BattleRoyaleSettings;

public sealed record FreeForAllSettings(int KillLimit = 15);

/// <summary>Shop, modifier, Battle Royale and Free For All changes do not change the engine target.</summary>
public sealed record MatchSettings(
	MatchTarget Target,
	LootboxSettings? Lootboxes = null,
	MayhemSettings? Mayhem = null,
	HarborBalanceSettings? HarborBalance = null,
	BattleRoyaleSettings? BattleRoyale = null,
	FreeForAllSettings? FreeForAll = null)
{
	public bool UsesDraft => Target.Rules == MatchRules.StreetBrawl;
	/// <summary>Lobby sides only decide where players start.</summary>
	public bool EveryoneAlone => BattleRoyale != null || FreeForAll != null;
	public string Name => BattleRoyale != null ? "Battle Royale" : FreeForAll != null ? "Free For All" : UsesDraft ? "Street Brawl" : Lootboxes != null ? "Lootboxes" : "Normal";
	public string Title => EveryoneAlone ? Name : $"{Name} {Target.TeamSize}v{Target.TeamSize}";

	public string? StartBlockerFor(bool harborAvailable) => this switch
	{
		{ BattleRoyale: not null, Lootboxes: not null } => "Battle Royale cannot be combined with Lootboxes.",
		{ BattleRoyale: not null, Target: var target } when target != MatchTarget.Midtown => "Battle Royale requires Normal 6v6 on Midtown.",
		{ BattleRoyale: not null, FreeForAll: not null } => "Choose either Battle Royale or Free For All.",
		{ FreeForAll: not null, Target: var target } when target != MatchTarget.Midtown => "Free For All requires Normal 6v6 on Midtown.",
		{ UsesDraft: true, Lootboxes: not null } => "Lootboxes require Normal rules.",
		{ HarborBalance: not null, Target: var target } when target != MatchTarget.Harbor => "Harbor Balance requires the Harbor map.",
		{ Target: var target } when target == MatchTarget.Harbor && !harborAvailable => "Harbor installation is not verified.",
		_ => null,
	};
}
