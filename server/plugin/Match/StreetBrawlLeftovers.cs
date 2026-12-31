using DeadworksManaged.Api;

/// <summary>
/// Street Brawl changes these settings of the game and never puts them back. A Normal match on the same server
/// would have one lane, no starting souls, and no neutrals, crates or power-ups.
/// </summary>
internal static class StreetBrawlLeftovers
{
	/// <summary>Found in build 6965 by comparing all settings of a Normal match before and after a Street Brawl.</summary>
	internal static readonly string[] Names =
	[
		"citadel_active_lane", "citadel_allow_pausing", "citadel_bot_passive_gold_enabled", "citadel_crate_spawn_enabled",
		"citadel_koth_enabled", "citadel_neutral_spawn_enabled", "citadel_npc_disable_cockroaches",
		"citadel_player_starting_gold", "citadel_powerup_spawn_enabled",
	];

	// Belongs to the process, like the settings. A hot reload replaces this class but not the slot.
	private const string Slot = "Glutenic.BeforeStreetBrawl";

	internal static Dictionary<string, string> Read() => Names.Select(name => (name, cvar: ConVar.Find(name)))
		.Where(s => s.cvar is { IsValid: true }).ToDictionary(s => s.name, s => s.cvar!.GetString());

	/// <summary>Call this before the engine learns the rules of a new map.</summary>
	public static void Prepare(MatchRules rules)
	{
		var before = AppDomain.CurrentDomain.GetData(Slot) as Dictionary<string, string>;
		if (rules == MatchRules.StreetBrawl)
		{
			if (before == null)
				AppDomain.CurrentDomain.SetData(Slot, Read());
			return;
		}
		if (before == null)
			return;
		foreach (var (name, value) in before)
			if (ConVar.Find(name) is { IsValid: true } cvar && cvar.GetString() != value)
			{
				Console.WriteLine($"[MatchEngine] {name}: {cvar.GetString()} -> {value}");
				cvar.SetString(value);
			}
		AppDomain.CurrentDomain.SetData(Slot, null);
	}
}
