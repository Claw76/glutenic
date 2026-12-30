using DeadworksManaged.Api;

public enum LobbyTeam
{
	Unassigned = 0,
	Spectator = 1,
	Amber = 2,
	Sapphire = 3,
}

/// <summary>
/// Explicit lifecycle events. Transitions are validated by <see cref="LobbyState.TryTransition"/>
/// so callers cannot silently jump between lobby and match phases.
/// </summary>
public enum LobbyEvent
{
	MapStartup,
	RestoreInMatch,
	BeginStarting,
	MatchStarted,
	MatchEnded,
}

public sealed class LobbyMember
{
	public int Slot { get; }
	public ulong SteamId { get; set; }
	public string Name { get; set; }
	public bool IsBot { get; set; }
	public LobbyTeam Team { get; internal set; } = LobbyTeam.Unassigned;
	public int TeamRow { get; internal set; } = -1;
	public Heroes? Hero { get; set; }
	public int? HeroBeforePicker { get; set; }
	public bool HasBootstrap { get; set; }
	public bool WelcomedVanilla { get; set; }
	public long ConnectedAtTicks { get; set; }
	internal bool JoinPending { get; set; }
	/// <summary>The side this player had before they left.</summary>
	internal LobbyTeam PreviousTeam { get; set; }
	/// <summary>Until when nobody else can have the place of this player, who left.</summary>
	internal long PlaceUntil { get; set; }
	internal bool PlaceAnnounced { get; set; }
	/// <summary>Came back during a match to a place that is still theirs, but does not play yet.</summary>
	internal bool WantsPlace { get; set; }
	internal int ReturnRow { get; set; } = -1;
	internal long ReturnAt { get; set; }
	internal Dictionary<string, double> MayhemOverrides { get; } = [];
	internal string MayhemTarget { get; set; } = "all";

	public bool IsAssigned => Team is LobbyTeam.Amber or LobbyTeam.Sapphire;
	public bool IsReady => IsAssigned && Hero.HasValue && !HeroBeforePicker.HasValue;

	public LobbyMember(int slot, ulong steamId, string name, bool isBot, long connectedAtTicks)
	{
		Slot = slot;
		SteamId = steamId;
		Name = string.IsNullOrWhiteSpace(name) ? $"Player {slot + 1}" : name;
		IsBot = isBot;
		ConnectedAtTicks = connectedAtTicks;
	}
}

/// <summary>
/// Pure pre-match custom lobby state machine.
/// Duplicate heroes are always allowed; players ready up by picking a hero.
/// </summary>
public sealed partial class LobbyState
{
	public MatchSettings Settings { get; private set; }
	public int MaxTeamSize => Settings.Target.TeamSize;
	public const int DisplaySpectatorSlots = 2;

	/// <summary>
	/// Whether the host enabled Harbor. If not, players do not get the map from the launcher,
	/// so it stays unavailable even when the server has it.
	/// </summary>
	public bool HarborEnabled { get; init; }
	public bool IsHarborAvailable => HarborEnabled && _harborProblem == null;
	public string? HarborUnavailableReason => HarborEnabled ? _harborProblem
		: "Harbor is off on this server. To enable it, the host must restart the server with GLUTENIC_MAPS=dl_harbor.";
	private string? _harborProblem = "Harbor installation is not verified.";

	private readonly Dictionary<int, LobbyMember> _members = new();
	// Players who are not here, by Steam ID because slots are reused.
	private readonly Dictionary<ulong, LobbyMember> _returning = [];
	public bool CcProtection { get; private set; }
	public bool RareCorruption { get; private set; }
	public bool ChristmasBroker { get; private set; } = true;

	public bool TryToggleRule(string key)
	{
		if (Phase != LobbyPhase.Lobby || Pending != null)
			return false;
		if (key == "cc")
			CcProtection = !CcProtection;
		else if (key == "christmas")
			ChristmasBroker = !ChristmasBroker;
		else if (key == "warmup")
		{
			Warmup = !Warmup;
			AllowWarmup();
		}
		else if (key == "rare" && Settings.UsesDraft &&
			(AmberVariant == TeamItemVariant.Vanilla || SapphireVariant == TeamItemVariant.Vanilla))
			RareCorruption = !RareCorruption;
		else
			return false;
		return true;
	}

	public LobbyState(MatchSettings? settings = null) =>
		Settings = settings ?? new MatchSettings(MatchTarget.Brawl);

	public string? LoadedMap { get; private set; }
	public MatchRules? LoadedRules { get; private set; }
	/// <summary>
	/// The loaded map and the one that the next match uses. A player who joins needs both now;
	/// the launcher downloads the server's other maps in the background.
	/// </summary>
	public IReadOnlyList<string> MapsInUse => LoadedMap is { } map && map != Settings.Target.Map
		? [map, Settings.Target.Map] : [Settings.Target.Map];
	/// <summary>Whether the match needs a new map load. After a warmup it always does.</summary>
	public bool NeedsReload => WarmupRunning || LoadedMap != null && Settings.Target.RequiresReload(LoadedMap, LoadedRules);

	public void SetLoadedMatch(string? map, MatchRules? rules)
	{
		LoadedMap = string.IsNullOrWhiteSpace(map) ? null : map.Trim();
		LoadedRules = rules;
	}

	/// <summary>Record whether the server has the map. This does not enable it.</summary>
	public void SetHarborAvailability(bool available, string? reason = null) =>
		_harborProblem = available ? null
			: string.IsNullOrWhiteSpace(reason) ? "Harbor installation is not verified." : reason.Trim();

	public bool TryConfigure(MatchSettings settings, out string reason)
	{
		if (!CanEdit(out reason))
			return false;
		if (StartBlocker(settings) is { } blocker)
		{
			reason = blocker;
			return false;
		}
		if (settings.Mayhem is { } mayhem)
		{
			if (!MayhemPolicy.TryNormalize(mayhem, out var normalized, out reason))
				return false;
			settings = settings with { Mayhem = normalized };
		}
		int capacity = settings.Target.TeamSize;
		if (!TeamsFit(capacity, out reason))
			return false;

		if (capacity < MaxTeamSize)
		{
			// A sparse 6v6 team can fit 4v4 even if someone chose the last row.
			foreach (var member in GetAssignedMembers().Where(m => m.TeamRow >= capacity))
				member.TeamRow = Array.IndexOf(GetTeamSlots(member.Team), null);
		}
		Settings = settings;
		return true;
	}

	private bool CanEdit(out string message)
	{
		bool open = Phase == LobbyPhase.Lobby && Pending == null;
		message = open ? "" : "Match settings are locked.";
		return open;
	}

	private string? StartBlocker(MatchSettings settings) => settings.Target == MatchTarget.Harbor && !IsHarborAvailable
		? HarborUnavailableReason
		: settings.Lootboxes != null && LootboxCatalog.Items.Count == 0
		? "Lootboxes are not available: the server could not read its item data."
		: settings.BattleRoyale != null && LootboxCatalog.Items.Count == 0
		? "Battle Royale is not available: the server could not read its item data."
		: settings.StartBlockerFor(IsHarborAvailable)
			?? (settings.FreeForAll is { } freeForAll ? FreeForAllPolicy.Problem(freeForAll) : null);

	private bool TeamsFit(int capacity, out string reason)
	{
		foreach (var team in new[] { LobbyTeam.Amber, LobbyTeam.Sapphire })
		{
			int excess = _members.Values.Count(m => m.Team == team) - capacity;
			if (excess > 0)
			{
				reason = $"Move {excess} player(s) off {team} first (limit {capacity}).";
				return false;
			}
		}
		reason = "";
		return true;
	}

	public LobbyPhase Phase { get; private set; } = LobbyPhase.Lobby;

	public TeamItemVariant AmberVariant { get; private set; } = TeamItemVariant.Corrupted;

	public TeamItemVariant SapphireVariant { get; private set; } = TeamItemVariant.Enhanced;

	public IReadOnlyCollection<LobbyMember> Members => _members.Values;

	public TeamItemVariant GetTeamVariant(int team) => !Settings.UsesDraft ? TeamItemVariant.Vanilla : team switch
	{
		(int)LobbyTeam.Amber => AmberVariant,
		(int)LobbyTeam.Sapphire => SapphireVariant,
		_ => TeamItemVariant.Vanilla,
	};

	public TeamItemVariant GetTeamVariant(LobbyTeam team) => GetTeamVariant((int)team);

	public string DescribeVariants() =>
		$"Amber={AmberVariant}, Sapphire={SapphireVariant}";

	public bool SetTeamVariant(LobbyTeam team, TeamItemVariant variant, out string message)
	{
		if (!CanEditVariants(out message))
			return false;
		if (team == LobbyTeam.Amber)
			AmberVariant = variant;
		else if (team == LobbyTeam.Sapphire)
			SapphireVariant = variant;
		else
		{
			message = "Specify amber or sapphire.";
			return false;
		}
		message = $"Item variants set: {DescribeVariants()}";
		return true;
	}

	public bool CycleTeamVariant(LobbyTeam team, out string message) =>
		SetTeamVariant(team, Variants.Next(GetTeamVariant(team)), out message);

	private bool CanEditVariants(out string message)
	{
		message = "Item variants can only be changed in a Street Brawl lobby.";
		return Phase == LobbyPhase.Lobby && Pending == null && Settings.UsesDraft;
	}

	public bool MayhemEnabled => Settings.Mayhem is not null;

	public MayhemSettings Mayhem => Settings.Mayhem ?? MayhemPolicy.Defaults;

	public bool TrySetMayhemEnabled(bool enabled, out string message)
	{
		if (!CanEdit(out message))
			return false;
		if (enabled && MayhemEnabled)
		{
			message = "Total Mayhem is already enabled.";
			return false;
		}
		if (!enabled)
			ClearOverrides();
		Settings = Settings with { Mayhem = enabled ? MayhemPolicy.Defaults : null };
		message = enabled ? "Total Mayhem enabled with default settings." : "Total Mayhem disabled; base rules restored.";
		return true;
	}

	private delegate bool MayhemEdit(MayhemSettings current, out MayhemSettings updated, out string message);

	private bool EditMayhem(MayhemEdit edit, out string message)
	{
		if (!CanEdit(out message))
			return false;
		message = "Enable Total Mayhem first.";
		if (Settings.Mayhem is not { } current || !edit(current, out var updated, out message))
			return false;
		Settings = Settings with { Mayhem = updated };
		return true;
	}

	public bool TrySetMayhemValue(string key, double value, out string message) => EditMayhem(
		(current, out updated, out text) => MayhemPolicy.TrySet(current, key, value, out updated, out text), out message);

	public bool TryAdjustMayhemValue(string key, int direction, out string message) => EditMayhem(
		(current, out updated, out text) => MayhemPolicy.TryAdjust(current, key, direction, out updated, out text), out message);

	public bool TryResetMayhem(out string message) => EditMayhem((_, out updated, out text) =>
	{
		(updated, text) = (MayhemPolicy.Defaults, "Total Mayhem reset to defaults.");
		return true;
	}, out message);

	public bool TryApplyVariantPreset(string? preset, out string message)
	{
		if (!CanEditVariants(out message))
			return false;
		string name = (preset ?? "").Trim().ToLowerInvariant().Replace("both-", "").Replace("all-", "");
		if (name is "default" or "mixed" or "split")
			(AmberVariant, SapphireVariant) = (TeamItemVariant.Corrupted, TeamItemVariant.Enhanced);
		else if (Variants.TryParse(name, out var variant))
			AmberVariant = SapphireVariant = variant;
		else
		{
			message = "Unknown preset. Use: default, corrupted, enhanced, vanilla (or /variants <amber|sapphire> <corrupted|enhanced|vanilla>).";
			return false;
		}
		message = $"Item variants set: {DescribeVariants()}";
		return true;
	}

	public bool TryEnableLootboxes(LootPool pool, BoxLayout layout, out string message)
	{
		var target = Settings.UsesDraft ? MatchTarget.Midtown : Settings.Target;
		if (!TryConfigure(Settings with { Target = target, Lootboxes = new LootboxSettings(pool, layout), BattleRoyale = null }, out message))
			return false;
		message = $"Lootboxes: {LootboxCatalog.PoolLabel(pool)} pool / {LootboxCatalog.LayoutLabel(layout)} boxes ({Settings.Title}).";
		return true;
	}

	/// <summary>Always plays on Normal Midtown, without Lootboxes. Selecting any other mode or map turns it off.</summary>
	public bool TryEnableBattleRoyale(out string message)
	{
		if (!TryConfigure(Settings with
		{
			Target = MatchTarget.Midtown, Lootboxes = null, HarborBalance = null, BattleRoyale = new(), FreeForAll = null,
		}, out message))
			return false;
		message = $"Match set to {Settings.Title} on {Settings.Target.MapName}. {BattleRoyalePolicy.Rules}";
		return true;
	}

	/// <summary>Always plays on Normal Midtown and keeps Lootboxes. Selecting any other mode or map turns it off.</summary>
	public bool TryEnableFreeForAll(int killLimit, out string message)
	{
		var freeForAll = new FreeForAllSettings(killLimit);
		if (!TryConfigure(Settings with
		{
			Target = MatchTarget.Midtown, HarborBalance = null, BattleRoyale = null, FreeForAll = freeForAll,
		}, out message))
			return false;
		message = $"Match set to {Settings.Title} on {Settings.Target.MapName}. {FreeForAllPolicy.Rules(freeForAll)}";
		return true;
	}

	public bool TryDisableLootboxes(out string message)
	{
		if (!CanEdit(out message))
			return false;
		if (Settings.Lootboxes == null)
		{
			message = "Lootboxes are already off.";
			return false;
		}
		if (!TryConfigure(Settings with { Lootboxes = null }, out message))
			return false;
		message = $"Lootboxes off ({Settings.Title}).";
		return true;
	}

	public bool TrySetLootboxPool(LootPool pool, out string message) =>
		TryEnableLootboxes(pool, Settings.Lootboxes?.Layout ?? BoxLayout.Tier, out message);

	public bool TrySetLootboxLayout(BoxLayout layout, out string message) =>
		TryEnableLootboxes(Settings.Lootboxes?.Pool ?? LootPool.Random, layout, out message);

	public bool CycleLootboxPool(out string message) => TrySetLootboxPool(
		Settings.Lootboxes is { Pool: LootPool.Random } ? LootPool.StreetBrawl : LootPool.Random, out message);

	public bool CycleLootboxLayout(out string message) => TrySetLootboxLayout(
		Settings.Lootboxes is { Layout: BoxLayout.Tier } ? BoxLayout.TypeAndTier : BoxLayout.Tier, out message);

	public bool TryTransition(LobbyEvent evt, out string error)
	{
		LobbyPhase? next = evt switch
		{
			LobbyEvent.MapStartup => LobbyPhase.Lobby,
			LobbyEvent.RestoreInMatch => LobbyPhase.InMatch,
			LobbyEvent.BeginStarting when Phase == LobbyPhase.Lobby => LobbyPhase.Starting,
			LobbyEvent.MatchStarted when Phase is LobbyPhase.Lobby or LobbyPhase.Starting => LobbyPhase.InMatch,
			LobbyEvent.MatchEnded when Phase is LobbyPhase.Starting or LobbyPhase.InMatch => LobbyPhase.PostGame,
			_ => null,
		};
		error = next == null ? $"Invalid lobby transition {Phase} --{evt}-->" : "";
		if (next is not { } phase)
			return false;
		if (Phase == LobbyPhase.Lobby && phase != LobbyPhase.Lobby)
		{
			ReseatReserved();
			Pending = null;
			WarmupMap = WarmupRunning = false;
		}
		Phase = phase;
		if (Phase == LobbyPhase.InMatch && !_members.Values.Any(IsChosenHost))
			_chosenHost = 0;
		return true;
	}

	// ChangeLevel disconnects clients before OnStartupServer. Never reserve a
	// slot for a returning client: slot numbers can change across map loads.
	public void SaveRoster()
	{
		foreach (var member in Members)
			if (!member.IsBot && member.SteamId != 0)
			{
				_returning[member.SteamId] = member;
				member.PlaceUntil = Now() + PlaceMs;
			}
		_botPlaces.Clear();
		_botPlaces.AddRange(GetAssignedMembers().Concat(GetSpectators()).Where(m => m.IsBot));
		if (!_members.Values.Any(IsChosenHost))
			_chosenHost = 0;
		// Someone who left too long ago keeps overrides and seniority, but no place.
		foreach (var away in _returning.Values)
			if (GetMember(away.Slot) != away && !IsReserved(away))
				Vacate(away);
	}

	public void ClearAll(bool keepRoster = false)
	{
		_members.Clear();
		if (keepRoster)
			return;
		_returning.Clear();
		_botPlaces.Clear();
		_chosenHost = 0;
	}

	/// <summary>
	/// Whether a player may start, end and rearrange matches. Without a connected admin,
	/// this is the player chosen with /host, or else the one who joined first, so a server works
	/// before its owner sets up admins.
	/// </summary>
	public bool IsHost(int slot, Func<int, bool> isAdmin) =>
		HasAdmin(isAdmin) ? GetMember(slot) is { IsBot: false } && isAdmin(slot)
		: _members.Values.Where(m => !m.IsBot).OrderByDescending(IsChosenHost).ThenBy(m => m.ConnectedAtTicks).ThenBy(m => m.Slot).FirstOrDefault()?.Slot == slot;

	public LobbyMember? GetMember(int slot) => _members.GetValueOrDefault(slot);

	private bool TryMember(int slot, out LobbyMember member, out string message)
	{
		message = "Player is not in the lobby.";
		return _members.TryGetValue(slot, out member!);
	}

	public LobbyMember AddOrUpdateMember(int slot, ulong steamId, string name, bool isBot, long nowTicks)
	{
		if (_members.TryGetValue(slot, out var existing) && existing.SteamId == steamId && existing.IsBot == isBot)
		{
			if (!string.IsNullOrWhiteSpace(name))
				existing.Name = name;
			return existing;
		}

		RemoveMember(slot);
		var member = new LobbyMember(slot, steamId, name, isBot, nowTicks);
		_members[slot] = member;
		if (!isBot && _returning.Remove(steamId, out var saved))
		{
			// During a match the engine decides the team.
			if (Phase == LobbyPhase.Lobby)
				TryJoinTeam(slot, saved.Team, saved.TeamRow < MaxTeamSize ? saved.TeamRow : -1, out _);
			else
				(member.WantsPlace, member.ReturnRow) = (saved.IsAssigned, saved.TeamRow);
			member.PreviousTeam = saved.Team;
			member.Hero = saved.Hero;
			member.ConnectedAtTicks = saved.ConnectedAtTicks;
			foreach (var entry in saved.MayhemOverrides)
				member.MayhemOverrides.Add(entry.Key, entry.Value);
		}
		else if (isBot)
			SeatReturningBot(member);
		return member;
	}

	/// <param name="mapChange">The player is expected back, so a chosen host stays chosen.</param>
	public bool RemoveMember(int slot, bool mapChange = false)
	{
		if (!_members.Remove(slot, out var member))
			return false;
		if (!member.IsBot && member.SteamId != 0)
		{
			if (member is { WantsPlace: true, IsAssigned: false })
				TryKeepPlace(member);
			_returning[member.SteamId] = member;
			(member.PlaceUntil, member.PlaceAnnounced) = (Now() + PlaceMs, false);
		}
		if (!mapChange && IsChosenHost(member))
			_chosenHost = 0;
		foreach (var viewer in Members)
			if (viewer.MayhemTarget == $"#{slot}")
				viewer.MayhemTarget = "all";
		return true;
	}

	/// <summary>
	/// Puts someone who already plays back on a lobby side. A combat team above 3 does not say which one,
	/// so this prefers the side they had.
	/// </summary>
	internal bool TryRestoreSide(LobbyMember member, int combatTeam)
	{
		if (Settings.FreeForAll != null && member.PreviousTeam is LobbyTeam.Amber or LobbyTeam.Sapphire)
		{
			var previous = member.PreviousTeam;
			return TryJoinTeam(member.Slot, previous, RowFor(member, previous), out _)
				|| TryJoinTeam(member.Slot, previous == LobbyTeam.Amber ? LobbyTeam.Sapphire : LobbyTeam.Amber, -1, out _);
		}
		if (combatTeam < SoloTeams.First)
			return TryJoinTeam(member.Slot, (LobbyTeam)combatTeam, RowFor(member, (LobbyTeam)combatTeam), out _);
		var side = member.PreviousTeam == LobbyTeam.Sapphire ? LobbyTeam.Sapphire : LobbyTeam.Amber;
		return TryJoinTeam(member.Slot, side, RowFor(member, side), out _)
			|| TryJoinTeam(member.Slot, side == LobbyTeam.Amber ? LobbyTeam.Sapphire : LobbyTeam.Amber, -1, out _);
	}

	public const string ReturnsSoon = "Your place is still yours. You get your hero back in a moment.";
	public const string NoLateJoin = "Nobody can join a running Battle Royale.";

	public bool TryLateJoin(int slot, LobbyTeam team, Heroes hero, out string message)
	{
		message = "Only spectators can join a playing team mid-match.";
		if (Phase != LobbyPhase.InMatch || team is not (LobbyTeam.Amber or LobbyTeam.Sapphire)
			|| GetMember(slot) is not { IsAssigned: false, IsBot: false } member || !LobbyHeroes.IsPlayable(hero))
			return false;
		if (member.WantsPlace)
		{
			message = ReturnsSoon;
			return false;
		}
		if (Settings.BattleRoyale != null)
		{
			message = NoLateJoin;
			return false;
		}
		if (!TryJoinTeam(slot, team, RowFor(member, team), out message))
		{
			if (DescribeReserved(team) is { } reserved)
				message += " " + reserved;
			else if (FreePlace(team) is { } free)
				message = $"{TeamDisplayName(team)} is full. Use /{team.ToString().ToLowerInvariant()} without a hero to take over {free.Name}'s {free.Hero?.ToDisplayName()}.";
			return false;
		}
		member.Hero = hero;
		member.HeroBeforePicker = null;
		return true;
	}

	public bool ShouldReloadAfterDisconnect(int slot) =>
		Phase is LobbyPhase.Starting or LobbyPhase.InMatch or LobbyPhase.PostGame
		&& GetMember(slot) is { IsBot: false }
		&& !_members.Values.Any(m => m.Slot != slot && !m.IsBot);

	public LobbyMember?[] GetTeamSlots(LobbyTeam team) => GetTeamSlots(team, null);

	/// <param name="viewer">Someone who may use the row that waits for them.</param>
	private LobbyMember?[] GetTeamSlots(LobbyTeam team, LobbyMember? viewer)
	{
		var rows = new LobbyMember?[MaxTeamSize];
		foreach (var member in _members.Values)
			if (member.IsAssigned && member.Team == team)
				rows[member.TeamRow] = member;
		foreach (var away in _returning.Values)
			if (away.Team == team && HoldsRow(away) && away.TeamRow < rows.Length)
				rows[away.TeamRow] ??= away;
		foreach (var back in _members.Values)
			if (back is { WantsPlace: true, IsAssigned: false } && back != viewer && back.PreviousTeam == team
				&& back.ReturnRow >= 0 && back.ReturnRow < rows.Length)
				rows[back.ReturnRow] ??= back;
		return rows;
	}

	public IReadOnlyList<LobbyMember> GetSpectators() =>
		_members.Values.Where(m => m.Team == LobbyTeam.Spectator).OrderBy(m => m.Slot).ToList();

	public IReadOnlyList<LobbyMember> GetUnassigned() =>
		_members.Values.Where(m => m.Team == LobbyTeam.Unassigned).OrderBy(m => m.Slot).ToList();

	public IReadOnlyList<LobbyMember> GetAssignedMembers() =>
		_members.Values.Where(m => m.IsAssigned).OrderBy(m => m.Team).ThenBy(m => m.TeamRow).ThenBy(m => m.Slot).ToList();

	public int AssignedCount => _members.Values.Count(m => m.IsAssigned);

	public int ReadyCount => _members.Values.Count(m => m.IsReady);

	public bool TryJoinTeam(int slot, LobbyTeam team, int preferredRow, out string message)
	{
		if (!Enum.IsDefined(team) || preferredRow < -1 || preferredRow >= MaxTeamSize)
		{
			message = "Invalid team or slot.";
			return false;
		}
		if (!TryMember(slot, out var member, out message))
			return false;

		if (team is LobbyTeam.Unassigned or LobbyTeam.Spectator)
		{
			member.Team = team;
			member.TeamRow = -1;
			message = team == LobbyTeam.Spectator
				? $"{member.Name} moved to Spectators."
				: $"{member.Name} is now Unassigned.";
			return true;
		}

		var slots = GetTeamSlots(team, member);
		bool preferredFree = preferredRow >= 0 && slots[preferredRow] == null;
		if (member.Team == team)
		{
			if (preferredFree)
				member.TeamRow = preferredRow;
			message = preferredFree ? $"{member.Name} moved to slot {preferredRow + 1} on {TeamDisplayName(team)}."
				: $"{member.Name} is already on {TeamDisplayName(team)}.";
			return preferredFree;
		}

		int row = preferredFree ? preferredRow : Array.IndexOf(slots, null);
		if (row < 0)
		{
			message = $"{TeamDisplayName(team)} is full ({MaxTeamSize}/{MaxTeamSize}).";
			return false;
		}
		member.Team = team;
		member.TeamRow = row;
		message = $"{member.Name} joined {TeamDisplayName(team)}.";
		return true;
	}

	public bool TrySelectHero(int slot, Heroes hero, out string message)
	{
		if (!TryMember(slot, out var member, out message))
			return false;

		member.Hero = hero;
		member.HeroBeforePicker = null;
		message = member.IsAssigned
			? $"{member.Name} locked in {hero.ToDisplayName()} ({member.Team}) — Ready!"
			: $"{member.Name} selected {hero.ToDisplayName()}. Pick a team (/amber or /sapphire) to ready up.";
		return true;
	}

	public bool TryClearHero(int slot, out string message)
	{
		if (!TryMember(slot, out var member, out message))
			return false;

		if (!member.Hero.HasValue)
		{
			message = $"{member.Name} has no hero selected.";
			return false;
		}

		member.Hero = null;
		member.HeroBeforePicker = null;
		message = $"{member.Name} cleared their hero pick (not ready).";
		return true;
	}

	public bool SwapTeams(out string message)
	{
		var assigned = GetAssignedMembers();
		foreach (var member in assigned)
			member.Team = member.Team == LobbyTeam.Amber ? LobbyTeam.Sapphire : LobbyTeam.Amber;
		message = assigned.Count > 0
			? "Swapped The Hidden King (Amber) and The Archmother (Sapphire)."
			: "No players on Amber or Sapphire to swap.";
		return assigned.Count > 0;
	}

	public bool RandomizeTeams(Random rng, out string message)
	{
		// Spectators stay spectators, matching vanilla Custom Match behavior.
		var pool = _members.Values.Where(m => m.Team != LobbyTeam.Spectator).OrderBy(m => m.Slot).ToArray();
		rng.Shuffle(pool);
		int assigned = Math.Min(pool.Length, MaxTeamSize * 2);
		int amber = (assigned + rng.Next(2)) / 2;
		for (int i = 0; i < pool.Length; i++)
			(pool[i].Team, pool[i].TeamRow) = i < amber ? (LobbyTeam.Amber, i)
				: i < assigned ? (LobbyTeam.Sapphire, i - amber) : (LobbyTeam.Unassigned, -1);

		message = pool.Length == 0 ? "No players available to randomize."
			: $"Randomized teams: {amber} on Amber, {assigned - amber} on Sapphire.";
		return pool.Length > 0;
	}

	public bool ShuffleWithinTeams(Random rng, out string message)
	{
		bool changed = false;
		foreach (var team in new[] { LobbyTeam.Amber, LobbyTeam.Sapphire })
		{
			var members = _members.Values.Where(m => m.Team == team).OrderBy(m => m.Slot).ToArray();
			if (members.Length < 2)
				continue;
			rng.Shuffle(members);
			for (int i = 0; i < members.Length; i++)
				members[i].TeamRow = i;
			changed = true;
		}
		message = changed ? "Shuffled player slots within each team." : "Need at least 2 players on a team to shuffle.";
		return changed;
	}

	public bool CanStartMatch(out string reason)
	{
		if (Phase != LobbyPhase.Lobby)
		{
			reason = "Match is already starting or in progress.";
			return false;
		}

		if (StartBlocker(Settings) is { } blocker)
		{
			reason = blocker;
			return false;
		}
		if (!TeamsFit(MaxTeamSize, out reason))
			return false;

		int assigned = AssignedCount, ready = ReadyCount;
		reason = assigned == 0 ? "At least one player must join Amber or Sapphire."
			: BattleRoyaleNeedsPlayers ? "Battle Royale needs at least two players."
			: ready < assigned ? $"Not all players are yet ready ({ready}/{assigned} heroes picked)."
			: $"All {ready} player{(ready == 1 ? "" : "s")} ready!";
		return assigned > 0 && ready == assigned && !BattleRoyaleNeedsPlayers;
	}

	private bool BattleRoyaleNeedsPlayers => Settings.BattleRoyale != null && AssignedCount < 2;

	public string BuildTextSummary()
	{
		var lines = new List<string> { $"=== {Settings.Title} Custom Match ({Settings.Target.MapName}) ===" };
		if (Settings.Target == MatchTarget.Harbor)
			lines.Add($"Harbor Balance: {(Settings.HarborBalance != null ? "ON" : "OFF")}");
		foreach (var team in new[] { LobbyTeam.Amber, LobbyTeam.Sapphire })
		{
			var members = GetAssignedMembers().Where(m => m.Team == team).Select(FormatMemberShort).ToList();
			lines.Add($"{TeamDisplayName(team)} ({members.Count}/{MaxTeamSize}): "
				+ (members.Count == 0 ? "Empty" : string.Join(", ", members)));
		}
		if (GetSpectators() is { Count: > 0 } spectators)
			lines.Add("Spectators: " + string.Join(", ", spectators.Select(m => m.Name)));
		if (GetUnassigned() is { Count: > 0 } unassigned)
			lines.Add("Unassigned: " + string.Join(", ", unassigned.Select(FormatMemberShort)));
		if (Settings.BattleRoyale != null)
			lines.Add($"Battle Royale: ON. {BattleRoyalePolicy.Rules}");
		if (Settings.FreeForAll is { } freeForAll)
			lines.Add($"Free For All: ON. {FreeForAllPolicy.Rules(freeForAll)}");
		lines.Add($"Total Mayhem: {(MayhemEnabled ? "ON" : "OFF")}");
		if (Settings.Mayhem is { } mayhem)
			lines.AddRange(MayhemPolicy.DescribeLines(mayhem).Select(line => "  " + line));
		CanStartMatch(out string status);
		lines.Add($"Status: {status}");
		return string.Join('\n', lines);
	}

	private static string FormatMemberShort(LobbyMember m) => $"{m.Name} [{m.Hero?.ToDisplayName() ?? "Picking..."}]";

	public string TeamDisplayName(LobbyTeam team) => !Settings.UsesDraft ? team.ToString() : team switch
	{
		LobbyTeam.Amber => $"The Hidden King (Amber / {AmberVariant})",
		LobbyTeam.Sapphire => $"The Archmother (Sapphire / {SapphireVariant})",
		LobbyTeam.Spectator => "Spectators",
		_ => "Unassigned",
	};
}
