using DeadworksManaged.Api;

/// <summary>
/// Writes the engine settings the lobby depends on, and reads the loaded map back into it.
/// An unavailable ConVar is logged and never stops the lobby.
/// </summary>
internal static class EngineSettings
{
	public static void SetMatchIntroForced(bool enabled) => Try("citadel_match_intro_force_enabled", cvar =>
	{
		int target = enabled ? 1 : 0;
		if (cvar.GetInt() == target)
			return;
		cvar.SetInt(target);
		Console.WriteLine($"[BrawlLobby] citadel_match_intro_force_enabled={cvar.GetInt()}");
	});

	public static void SetTrooperSpawning(bool enabled) => SetBool("citadel_trooper_spawn_enabled", enabled);

	public static void EnableDuplicateHeroes() => SetBool("citadel_allow_duplicate_heroes", true);

	/// <summary>
	/// Street Brawl sets cheat-protected <c>host_timescale = 0.5</c> for round-end slow-mo.
	/// Reloading the map or starting a new round mid-slow-mo leaves it stuck at 0.5 across
	/// changelevel because <c>FCVAR_CHEAT</c> blocks normal reset. Writing the ConVar directly
	/// restores normal 64 Hz server speed.
	/// </summary>
	public static void ResetHostTimescale() => Try("host_timescale", cvar =>
	{
		float current = cvar.GetFloat();
		if (MathF.Abs(current - 1f) <= 0.001f)
			return;
		cvar.SetFloat(1f);
		Console.WriteLine($"[BrawlLobby] Reset host_timescale {current:0.##} -> 1.0");
	});

	public static void SyncLoadedMatch(LobbyState state)
	{
		try
		{
			state.SetLoadedMatch(Server.MapName, MatchEngine.CurrentRules);
		}
		catch
		{
			// Outside a live map load, keep the previous loaded state.
		}
	}

	public static void SyncHarborAvailability(LobbyState state)
	{
		try
		{
			bool valid = Server.IsMapValid(MatchTarget.Harbor.Map);
			state.SetHarborAvailability(valid, valid ? null : "Harbor (dl_harbor.vpk) is not installed on the server.");
		}
		catch
		{
			state.SetHarborAvailability(false, "Harbor installation could not be verified.");
		}
	}

	private static void SetBool(string name, bool enabled) => Try(name, cvar =>
	{
		if (cvar.GetBool() == enabled)
			return;
		cvar.SetBool(enabled);
		Console.WriteLine($"[BrawlLobby] {name}={cvar.GetBool()}");
	});

	private static void Try(string name, Action<ConVar> change)
	{
		try
		{
			if (ConVar.Find(name) is { IsValid: true } cvar)
				change(cvar);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[BrawlLobby] Failed to set {name}: {ex.Message}");
		}
	}
}
