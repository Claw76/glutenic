using DeadworksManaged.Api;

/// <summary>
/// Admin settings for the next match. Chat commands and lobby buttons call the same methods,
/// and every change goes through <see cref="Configure"/>.
/// </summary>
internal sealed class LobbySettingsCommands(LobbyState state, Func<Caller, bool> checkOpen, Action refreshUi, PresetStore presets)
{
	private const string VariantsUsage =
		"Usage: /variants <default|corrupted|enhanced|vanilla> or /variants <amber|sapphire> <corrupted|enhanced|vanilla>";
	private const string LootboxesUsage =
		"Usage: /lootboxes [on|off|random|brawl|tier|typeandtier|pool <random|brawl>|layout <tier|typeandtier>]";

	private delegate bool Change(out string message);

	public static bool CanConfigureMatch(Caller caller) => caller.HasPermission(LobbyController.VariantConfigPermission);

	public static bool CanConfigureLootboxes(Caller caller) =>
		caller.HasPermission(LobbyController.LootboxConfigPermission) || CanConfigureMatch(caller);

	/// <summary>Checks the lobby and permission, applies one change, then tells everyone. Failures answer only the caller.</summary>
	private void Configure(Caller caller, string action, Change change, bool? allowed = null)
	{
		if (!checkOpen(caller))
			return;
		if (!(allowed ?? CanConfigureMatch(caller)))
		{
			caller.Reply($"[Lobby] Only an admin can {action}.");
			return;
		}
		if (!change(out string message))
		{
			caller.Reply($"[Lobby] {message}");
			return;
		}
		Chat.PrintToChatAll($"[Lobby] {caller.Name}: {message}");
		Console.WriteLine($"[BrawlLobby] {caller.Name}: {message}");
		refreshUi();
	}

	private static bool Fail(string text, out string message)
	{
		message = text;
		return false;
	}

	private string WithReloadHint(string message)
	{
		EngineSettings.SyncLoadedMatch(state);
		return state.NeedsReload ? message + " It loads when the match starts." : message;
	}

	// ─── Mode and map ──────────────────────────────────────────────────────

	public void Mode(Caller caller, string[] args) => Configure(caller, "change the match mode", (out string message) =>
	{
		if (args.Length == 0)
			return Fail($"Current match: {state.Settings.Title} on {state.Settings.Target.MapName} ({state.Settings.Target.Map}). Usage: /mode <brawl|normal|royale|ffa>", out message);
		return args[0].Trim().ToLowerInvariant() switch
		{
			"brawl" or "streetbrawl" or "street_brawl" => TryTarget(MatchTarget.Brawl, out message),
			"normal" or "standard" => TryTarget(
				state.Settings.Target == MatchTarget.Harbor ? MatchTarget.Harbor : MatchTarget.Midtown, out message),
			"royale" or "br" or "battleroyale" or "battle_royale" => TryBattleRoyale(out message),
			"ffa" or "freeforall" or "free_for_all" => TryFreeForAll(null, out message),
			_ => Fail("Unknown mode. Use: /mode brawl, /mode normal, /mode royale or /mode ffa", out message),
		};
	});

	public void Map(Caller caller, string[] args) => Configure(caller, "change the match map", (out string message) =>
	{
		if (args.Length == 0)
			return Fail($"Current map: {state.Settings.Target.MapName} ({state.Settings.Target.Map}). {state.HarborUnavailableReason ?? "Harbor is available."} Usage: /matchmap <midtown|harbor>", out message);
		return args[0].Trim().ToLowerInvariant() switch
		{
			"midtown" or "dl_midtown" => TryTarget(
				state.Settings.UsesDraft ? MatchTarget.Brawl : MatchTarget.Midtown, out message),
			"harbor" or "dl_harbor" => TryTarget(MatchTarget.Harbor, out message),
			_ => Fail("Unknown map. Use: /matchmap midtown or /matchmap harbor", out message),
		};
	});

	public void Target(Caller caller, MatchTarget target) =>
		Configure(caller, "change the match mode or map", (out string message) => TryTarget(target, out message));

	public void BattleRoyale(Caller caller) => Configure(caller, "change the match mode", TryBattleRoyale);

	private bool TryBattleRoyale(out string message)
	{
		if (!state.TryEnableBattleRoyale(out message))
			return false;
		message = WithReloadHint(message);
		return true;
	}

	/// <summary>A number selects the mode with that kill limit. Without one, says what is set.</summary>
	public void FreeForAll(Caller caller, string[] args)
	{
		if (args.Length > 0)
			Configure(caller, "change Free For All", (out string message) => args.Length == 1 && int.TryParse(args[0], out int limit)
				? TryFreeForAll(limit, out message) : Fail("Usage: /ffa <kill limit>, for example /ffa 15", out message));
		else if (checkOpen(caller))
			caller.Reply(state.Settings.FreeForAll is { } settings ? $"[Lobby] Free For All: {FreeForAllPolicy.Rules(settings)}"
				: "[Lobby] Free For All is off. An admin can select it with /ffa <kill limit>.");
	}

	public void SelectFreeForAll(Caller caller) =>
		Configure(caller, "change the match mode", (out string message) => TryFreeForAll(null, out message));

	private bool TryFreeForAll(int? killLimit, out string message)
	{
		if (!state.TryEnableFreeForAll(killLimit ?? (state.Settings.FreeForAll ?? new()).KillLimit, out message))
			return false;
		message = WithReloadHint(message);
		return true;
	}

	private bool TryTarget(MatchTarget target, out string message)
	{
		EngineSettings.SyncHarborAvailability(state);
		var next = state.Settings with
		{
			Target = target,
			HarborBalance = target == MatchTarget.Harbor ? state.Settings.HarborBalance : null,
			Lootboxes = target.Rules == MatchRules.StreetBrawl ? null : state.Settings.Lootboxes,
			BattleRoyale = null,
			FreeForAll = null,
		};
		if (!state.TryConfigure(next, out message))
			return false;
		message = WithReloadHint($"Match set to {state.Settings.Title} on {target.MapName}.")
			+ (target == MatchTarget.Harbor ? " Players still downloading the map must rejoin when their launcher is done." : "");
		return true;
	}

	/// <summary>No argument toggles.</summary>
	public void HarborBalance(Caller caller, params string[] args) => Configure(caller, "toggle Harbor Balance", (out string message) =>
	{
		if (state.Settings.Target != MatchTarget.Harbor)
			return Fail("Harbor Balance requires the Harbor map (/matchmap harbor).", out message);

		bool current = state.Settings.HarborBalance != null;
		bool? desired = args.Length == 0 ? !current : args[0].Trim().ToLowerInvariant() switch
		{
			"on" or "1" or "true" or "enable" or "enabled" => true,
			"off" or "0" or "false" or "disable" or "disabled" => false,
			"toggle" => !current,
			_ => null,
		};
		if (desired is not bool enabled)
			return Fail($"Harbor Balance is currently {(current ? "ON" : "OFF")}. Usage: /harborbalance [on|off]", out message);

		EngineSettings.SyncHarborAvailability(state);
		if (!state.TryConfigure(state.Settings with { HarborBalance = enabled ? new HarborBalanceSettings() : null }, out message))
			return false;
		message = $"Harbor Balance {(enabled ? "ON (Harbor trooper economy + 9m/17m vault warnings)" : "OFF (stock Normal ConVars)")}.";
		return true;
	});

	public void Rule(Caller caller, string key) => Configure(caller, "change match rules", (out string message) =>
	{
		if (!state.TryToggleRule(key))
			return Fail("Select Vanilla for at least one Street Brawl team first.", out message);
		var (rule, enabled) = key switch
		{
			"cc" => ("CC protection", state.CcProtection),
			"christmas" => ("Christmas Broker", state.ChristmasBroker),
			"warmup" => ("Warmup before the match", state.Warmup),
			_ => ("Vanilla 5% corrupted items", state.RareCorruption),
		};
		if (key == "christmas")
			MatchEngine.SetChristmasBroker(enabled);
		message = $"{rule}: {(enabled ? "ON" : "OFF")}";
		if (key == "warmup" && enabled != (state.WarmupMap || state.WarmupRunning))
			message += " (after the next map load, or now with /rematch)";
		return true;
	});

	// ─── Total Mayhem ──────────────────────────────────────────────────────

	public static string MayhemUsage { get; } =
		"Usage: /mayhem <on|off|reset> or /mayhem set <"
		+ string.Join("|", MayhemPolicy.Controls.Select(c => c.Key))
		+ "> <value>. Overrides: /mayhem <amber|sapphire|#slot> <key> <value|inherit> or /mayhem <target> reset";

	public void Mayhem(Caller caller, string[] args)
	{
		if (args.Length == 0 || args[0].Trim().ToLowerInvariant() is "status" or "show")
			ReplyMayhemStatus(caller);
		else
			ConfigureMayhem(caller, (out string message) => TryMayhem(args, out message));
	}

	public void ToggleMayhem(Caller caller) =>
		ConfigureMayhem(caller, (out string message) => state.TrySetMayhemEnabled(!state.MayhemEnabled, out message));

	/// <summary>Direction 0 makes a team or player inherit the setting again.</summary>
	public void AdjustMayhem(Caller caller, string key, int direction)
	{
		string target = ViewedMayhemTarget(caller);
		if (direction is not (-1 or 1) && (target == "all" || direction != 0))
			return;
		ConfigureMayhem(caller, (out string message) => target == "all"
			? state.TryAdjustMayhemValue(key, direction, out message)
			: state.EditOverride(target, key, direction switch { 1 => "step+", -1 => "step-", _ => "inherit" }, out message));
	}

	public void ResetMayhem(Caller caller)
	{
		string target = ViewedMayhemTarget(caller);
		ConfigureMayhem(caller, (out string message) => target == "all"
			? state.TryResetMayhem(out message)
			: state.EditOverride(target, "reset", "", out message));
	}

	/// <summary>Changes only which target this admin is looking at.</summary>
	public void CycleMayhemTarget(Caller caller)
	{
		if (state.Phase != LobbyPhase.Lobby || !CanConfigureMatch(caller)
			|| caller.Player is not { } player || state.GetMember(player.Slot) is not { } viewer)
			return;
		state.CycleMayhemTarget(viewer);
		refreshUi();
	}

	private void ConfigureMayhem(Caller caller, Change change) => Configure(caller, "change Total Mayhem settings", change);

	private string ViewedMayhemTarget(Caller caller) =>
		(caller.Player is { } player ? state.GetMember(player.Slot)?.MayhemTarget : null) ?? "all";

	private bool TryMayhem(string[] args, out string message)
	{
		string verb = args[0].Trim().ToLowerInvariant();
		if ((verb is "amber" or "sapphire" || verb.StartsWith('#')) &&
			(args.Length == 3 || (args.Length == 2 && args[1] == "reset")))
			return state.EditOverride(verb, args[1], args[^1], out message);
		if (args.Length == 1 && verb is "on" or "enable")
			return state.TrySetMayhemEnabled(true, out message);
		if (args.Length == 1 && verb is "off" or "disable")
			return state.TrySetMayhemEnabled(false, out message);
		if (args.Length == 1 && verb is "reset" or "defaults")
			return state.TryResetMayhem(out message);
		if (args.Length == (verb == "set" ? 3 : 2))
			return MayhemPolicy.TryParseCommandValue(args[^2], args[^1], out double value, out message)
				&& state.TrySetMayhemValue(args[^2], value, out message);
		return Fail(MayhemUsage, out message);
	}

	private void ReplyMayhemStatus(Caller caller)
	{
		bool admin = CanConfigureMatch(caller);
		caller.Reply(state.MayhemEnabled
			? "[Lobby] Total Mayhem: ON"
			: "[Lobby] Total Mayhem: OFF (base rules).");
		if (state.MayhemEnabled)
		{
			var member = caller.Player is { } player ? state.GetMember(player.Slot) : null;
			var effective = state.ResolveMayhem(member?.Team ?? LobbyTeam.Unassigned, member);
			foreach (string line in MayhemPolicy.DescribeLines(effective))
				caller.Reply($"[Lobby] {line}");
			if (admin)
				caller.Reply("[Lobby] Mayhem targets: " + string.Join(", ", state.Members.Select(m => $"#{m.Slot} {m.Name}")));
		}
		if (admin)
			caller.Reply($"[Lobby] {MayhemUsage}");
	}

	// ─── Lootboxes ─────────────────────────────────────────────────────────

	public void Lootboxes(Caller caller, string[] args)
	{
		string first = args.Length == 0 ? "status" : args[0].Trim().ToLowerInvariant();
		if (first == "status" && CanConfigureLootboxes(caller))
			ReplyLootboxStatus(caller);
		else
			ConfigureLootboxes(caller, (out string message) => TryLootboxes(first, args, out message));
	}

	public void EnableLootboxes(Caller caller) => ConfigureLootboxes(caller, TryEnableLootboxes);

	public void DisableLootboxes(Caller caller) => ConfigureLootboxes(caller, state.TryDisableLootboxes);

	public void CycleLootboxPool(Caller caller) => ConfigureLootboxes(caller, state.CycleLootboxPool);

	public void CycleLootboxLayout(Caller caller) => ConfigureLootboxes(caller, state.CycleLootboxLayout);

	private void ConfigureLootboxes(Caller caller, Change change) =>
		Configure(caller, "change Lootboxes settings", (out string message) =>
		{
			if (!change(out message))
				return false;
			message = WithReloadHint(message);
			return true;
		}, CanConfigureLootboxes(caller));

	private bool TryEnableLootboxes(out string message)
	{
		var current = state.Settings.Lootboxes ?? new LootboxSettings();
		return state.TryEnableLootboxes(current.Pool, current.Layout, out message);
	}

	private bool TryLootboxes(string first, string[] args, out string message)
	{
		switch (first)
		{
			case "on" or "enable":
				return TryEnableLootboxes(out message);
			case "off" or "disable":
				return state.TryDisableLootboxes(out message);
			case "pool":
				return args.Length == 2 && TryParsePool(args[1], out var namedPool)
					? state.TrySetLootboxPool(namedPool, out message)
					: Fail("Usage: /lootboxes pool <random|brawl>", out message);
			case "layout":
				return args.Length == 2 && TryParseLayout(args[1], out var namedLayout)
					? state.TrySetLootboxLayout(namedLayout, out message)
					: Fail("Usage: /lootboxes layout <tier|typeandtier>", out message);
		}
		if (args.Length == 1 && TryParseLayout(first, out var layout))
			return state.TrySetLootboxLayout(layout, out message);
		if (args.Length > 2 || !TryParsePool(first, out var pool))
			return Fail(LootboxesUsage, out message);
		if (args.Length == 1)
			return state.TrySetLootboxPool(pool, out message);
		return TryParseLayout(args[1], out layout)
			? state.TryEnableLootboxes(pool, layout, out message)
			: Fail("Unknown box layout. Use tier or typeandtier.", out message);
	}

	private void ReplyLootboxStatus(Caller caller)
	{
		var settings = state.Settings;
		caller.Reply(settings.Lootboxes is { } loot
			? $"[Lobby] Lootboxes: {LootboxCatalog.PoolLabel(loot.Pool)} pool / {LootboxCatalog.LayoutLabel(loot.Layout)} boxes ({settings.Title})."
			: $"[Lobby] Lootboxes are off ({settings.Title}).");
		caller.Reply($"[Lobby] {LootboxesUsage}");
	}

	private static bool TryParsePool(string raw, out LootPool pool)
	{
		(bool ok, pool) = raw.Trim().ToLowerInvariant() switch
		{
			"random" => (true, LootPool.Random),
			"brawl" or "streetbrawl" or "street-brawl" or "sb" => (true, LootPool.StreetBrawl),
			_ => (false, default(LootPool)),
		};
		return ok;
	}

	private static bool TryParseLayout(string raw, out BoxLayout layout)
	{
		(bool ok, layout) = raw.Trim().ToLowerInvariant() switch
		{
			"tier" or "tieronly" or "tier-only" => (true, BoxLayout.Tier),
			"type" or "typeandtier" or "type-and-tier" or "type_tier" => (true, BoxLayout.TypeAndTier),
			_ => (false, default(BoxLayout)),
		};
		return ok;
	}

	// ─── Street Brawl item variants ────────────────────────────────────────

	public void ItemVariants(Caller caller, string[] args)
	{
		if (args.Length == 0 && state.Settings.UsesDraft && CanConfigureMatch(caller))
		{
			caller.Reply($"[Lobby] Current item variants: {state.DescribeVariants()}");
			caller.Reply($"[Lobby] {VariantsUsage}");
			return;
		}
		ConfigureVariants(caller, (out string message) =>
		{
			if (!state.Settings.UsesDraft)
				return Fail("Item variants require Street Brawl.", out message);
			if (args.Length == 1)
				return state.TryApplyVariantPreset(args[0], out message);
			LobbyTeam? team = args[0].Trim().ToLowerInvariant() switch
			{
				"amber" or "king" or "2" => LobbyTeam.Amber,
				"sapphire" or "archmother" or "3" => LobbyTeam.Sapphire,
				_ => null,
			};
			if (team is not { } side)
				return Fail("Unknown team. Use amber or sapphire.", out message);
			return Variants.TryParse(args[1], out var variant)
				? state.SetTeamVariant(side, variant, out message)
				: Fail("Unknown variant. Use corrupted, enhanced, or vanilla.", out message);
		});
	}

	public void CycleVariant(Caller caller, LobbyTeam team) =>
		ConfigureVariants(caller, (out string message) => state.CycleTeamVariant(team, out message));

	private void ConfigureVariants(Caller caller, Change change) =>
		Configure(caller, "change team item variants", change);

	// ─── Presets ───────────────────────────────────────────────────────────

	public const string PresetUsage = "/preset <save|load|delete> <name> or /preset list";

	public void Preset(Caller caller, string[] args)
	{
		string verb = args.Length == 0 ? "" : args[0].Trim().ToLowerInvariant();
		if (verb == "list" && args.Length == 1 && CanConfigureMatch(caller))
			ListPresets(caller);
		else
			Configure(caller, "use presets", (out string message) => TryPreset(verb, args, out message));
	}

	private bool TryPreset(string verb, string[] args, out string message)
	{
		if (args.Length != 2 || verb is not ("save" or "load" or "delete"))
			return Fail($"Usage: {PresetUsage}", out message);
		if (!PresetStore.TryParseName(args[1], out string name))
			return Fail($"Preset names have 1 to {PresetStore.MaxNameLength} characters: a-z, 0-9 and -.", out message);
		if (verb == "save")
			return presets.TrySave(name, state.SaveSettings(), out message);
		if (verb == "delete")
			return presets.TryDelete(name, out message);

		if (!presets.TryGet(name, out var preset, out message))
			return false;
		EngineSettings.SyncHarborAvailability(state);
		if (!state.TryLoadPreset(preset, out message))
			return Fail($"Preset '{name}' was not loaded: {message}", out message);
		MatchEngine.SetChristmasBroker(state.ChristmasBroker);
		message = WithReloadHint($"Loaded preset '{name}': {message}");
		return true;
	}

	private void ListPresets(Caller caller)
	{
		if (!presets.TryList(out var names, out string error))
		{
			caller.Reply($"[Lobby] {error}");
			return;
		}
		caller.Reply($"[Lobby] Presets ({names.Count}/{PresetStore.MaxPresets})");
		// Short lines, as for /heroes.
		foreach (var line in names.Chunk(8))
			caller.Reply(string.Join(", ", line));
	}
}
