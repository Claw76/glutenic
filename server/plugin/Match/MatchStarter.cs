using DeadworksManaged.Api;
using ITimer = DeadworksManaged.Api.ITimer;

/// <summary>Moves players and heroes from the lobby into the engine, at the start and for late joins.</summary>
internal sealed class MatchStarter(LobbyState state)
{
	public void InviteSpectator(CCitadelPlayerController player) =>
		Chat.PrintToChat(player, state.Settings.BattleRoyale != null ? $"[Lobby] {LobbyState.NoLateJoin}"
			: "[Lobby] Join with /amber <hero> or /sapphire <hero>. Use random for a random hero.");

	public void Start(string startedBy)
	{
		MatchEngine.SetChristmasBroker(state.ChristmasBroker);

		var assigned = state.GetAssignedMembers();
		var settings = state.Settings;
		Console.WriteLine($"[BrawlLobby] Starting {settings.Name} match (by {startedBy}) with {assigned.Count} assigned player(s): "
			+ string.Join(", ", assigned.Select(m => $"{m.Name}={m.Team}/{m.Hero}")));

		Chat.PrintToChatAll($"[Lobby] {startedBy} is starting {settings.Title}.");

		foreach (var member in state.Members.ToList())
		{
			if (!Players.IsConnected(member.Slot) || Players.FromSlot(member.Slot) is not { } controller)
				continue;
			try
			{
				if (member is { IsAssigned: true, Hero: { } hero })
				{
					controller.AssignedLane = LaneColor.Invalid;
					ApplyHero(controller, member, hero);
					controller.HudAnnounce(settings.Name.ToUpperInvariant(),
						$"{(settings.EveryoneAlone ? "Everyone alone" : state.TeamDisplayName(member.Team))} — {hero.ToDisplayName()}");
				}
				else
				{
					controller.ChangeTeam((int)LobbyTeam.Spectator, keepHero: false);
					controller.MakeObserver();
					if (!member.IsBot)
						InviteSpectator(controller);
					Console.WriteLine($"[BrawlLobby] Moved slot={member.Slot} ({member.Name}) to spectator");
				}
			}
			catch (Exception ex)
			{
				Console.WriteLine($"[BrawlLobby] Error applying slot={member.Slot} ({member.Name}): {ex.GetType().Name}: {ex.Message}");
			}
		}

		// Release the pre-match hold after team and hero assignments are applied.
		EngineSettings.EnableDuplicateHeroes();
		EngineSettings.ResetHostTimescale();
		GameRules.SetWaitingForPlayersRoster(0, 0);
		// Deadworks confirms plugin-initiated transitions through OnGameStateChanged.
		if (GameRules.IsValid && GameRules.GameState < EGameState.GameInProgress)
		{
			bool intro = LobbyLifecycle.ShouldUseMatchIntroStart(settings.Target);
			if (intro)
				GameRules.MatchStartOnAnyMap = true;
			EngineSettings.SetMatchIntroForced(intro);
			GameRules.ChangeGameState(intro ? EGameState.MatchIntro : EGameState.GameInProgress);
		}
	}

	public void EnsurePickedHeroesApplied(ITimer timer)
	{
		foreach (var member in state.GetAssignedMembers())
			if (member.Hero is { } hero && Players.IsConnected(member.Slot) && Players.FromSlot(member.Slot) is { } controller)
			{
				ApplyHero(controller, member, hero, onlyRepair: true);
				// Street Brawl hands out souls and items by round.
				if (!state.Settings.UsesDraft)
					ResetWallet(member, hero, timer, tries: 10);
			}
	}

	/// <summary>A hero that was just repaired can take a moment to appear.</summary>
	private void ResetWallet(LobbyMember member, Heroes hero, ITimer timer, int tries)
	{
		if (state.Phase != LobbyPhase.InMatch || !ReferenceEquals(member, state.GetMember(member.Slot)) || !Players.IsConnected(member.Slot))
			return;
		if (Players.FromSlot(member.Slot)?.GetHeroPawn() is { IsValid: true } pawn && pawn.HeroID == hero && (tries == 0 || HasCoreAbilities(pawn)))
			Wallet.ResetForStart(pawn, member.Name);
		else if (tries > 0)
			timer.Once(500.Milliseconds(), () => ResetWallet(member, hero, timer, tries - 1)).CancelOnMapChange();
		else
			Console.WriteLine($"[BrawlLobby] Start souls {member.Name}: no {hero} to reset");
	}

	/// <summary>
	/// Puts a player on their team and hero. An existing pawn gets its ability loadout (signatures 1-4,
	/// dash/stamina, zipline) rebuilt synchronously from VData, so a pre-match team change or lobby
	/// spawn can never leave the hero inert with blank ability slots.
	/// </summary>
	internal static void ApplyHero(CCitadelPlayerController controller, LobbyMember member, Heroes hero, bool onlyRepair = false)
	{
		int team = (int)member.Team;
		if (controller.TeamNum != team || (onlyRepair && controller.GetHeroPawn() is { IsValid: true } current && current.TeamNum != team))
			controller.ChangeTeam(team, keepHero: true);
		if (controller.GetHeroPawn() is not { IsValid: true } pawn || pawn.HeroID != hero)
			controller.SelectHero(hero);
		else if (!onlyRepair || !HasCoreAbilities(pawn))
			pawn.ResetHero(resetAbilities: true);

		bool ready = controller.GetHeroPawn() is { IsValid: true } applied && HasCoreAbilities(applied);
		Console.WriteLine($"[BrawlLobby] {(onlyRepair ? "Checked" : "Applied")} slot={member.Slot} ({member.Name}) team={team} hero={hero} core={ready}");
	}

	private static bool HasCoreAbilities(CCitadelPlayerPawn pawn) =>
		new[] { EAbilitySlot.Signature1, EAbilitySlot.Signature2, EAbilitySlot.Signature3, EAbilitySlot.Signature4, EAbilitySlot.Ability_ZipLine }
			.All(slot => pawn.AbilityComponent.GetAbilityBySlot(slot) is { IsValid: true });

	public void LateJoin(CCitadelPlayerController player, LobbyTeam team, string heroQuery, ITimer timer)
	{
		if (Server.IsChangingLevel || !GameRules.IsValid || GameRules.GameState != EGameState.GameInProgress
			|| player.IsBot || state.GetMember(player.Slot) is not { } member)
			return;
		if (member.WantsPlace)
		{
			Chat.PrintToChat(player, $"[Lobby] {LobbyState.ReturnsSoon}");
			return;
		}
		// Someone whose hero was taken over still has a team, but nothing to play.
		if (player.TeamNum is 2 or 3 && player.GetHeroPawn() is { IsValid: true })
		{
			Chat.PrintToChat(player, "[Lobby] Only spectators can join mid-match.");
			return;
		}
		var free = state.FreePlace(team);
		var left = free == null ? null : FindLeft(free.SteamId, player.Slot);
		if (string.IsNullOrWhiteSpace(heroQuery) && free != null && left != null)
		{
			TryTakeOver(player, member, free, left);
			return;
		}
		Heroes? hero = string.IsNullOrWhiteSpace(heroQuery) ? member.Hero :
			heroQuery.Equals("random", StringComparison.OrdinalIgnoreCase) ? LobbyHeroes.RandomHero(Random.Shared).Hero :
			LobbyHeroes.Find(heroQuery)?.Hero;
		if (!hero.HasValue)
		{
			InviteSpectator(player);
			return;
		}
		bool joined = state.TryLateJoin(player.Slot, team, hero.Value, out string message);
		if (!joined && free != null && left == null && !member.IsAssigned)
		{
			// The leaver has nothing on the map, for example because they never loaded in, so a new hero fits.
			state.DropPlace(free);
			joined = state.TryLateJoin(player.Slot, team, hero.Value, out message);
		}
		if (!joined)
		{
			Chat.PrintToChat(player, $"[Lobby] {message}");
			return;
		}
		ConfirmLateJoin(member, timer);
		player.ChangeTeam((int)team, keepHero: true);
		player.SelectHero(hero.Value);
	}

	/// <summary>Raised with the Steam IDs of the old and the new player of a hero.</summary>
	public event Action<ulong, ulong>? OwnerChanged;

	/// <summary>Someone who left keeps their controller and hero on the server, but slots are reused.</summary>
	private static CCitadelPlayerController? FindLeft(ulong steamId, int except) => steamId == 0 ? null
		: Players.GetAllControllers().FirstOrDefault(c => c.IsValid && c.Slot != except && c.PlayerSteamId == steamId
			&& !Players.IsConnected(c.Slot) && c.GetHeroPawn() is { IsValid: true });

	/// <summary>Drops someone whose place in a Free For All ran out. Their hero would otherwise share a team with the next player.</summary>
	public void Retire(LobbyMember away)
	{
		if (FindLeft(away.SteamId, except: -1) is { } left)
		{
			Console.WriteLine($"[BrawlLobby] Removed the hero of {away.Name} in slot={left.Slot}");
			left.RemoveWithPawns();
		}
		state.DropPlace(away);
	}

	internal bool TryTakeOver(CCitadelPlayerController player, LobbyMember member, LobbyMember away, CCitadelPlayerController left)
	{
		// The leaver loses their place only after the engine moved the hero.
		if (!state.CanTakePlace(player.Slot, away, out string message) || !player.TakeOverHero(left)
			|| !state.TryTakePlace(player.Slot, away, out message))
		{
			Chat.PrintToChat(player, $"[Lobby] The hero could not be taken over. {message}");
			return false;
		}
		OwnerChanged?.Invoke(away.SteamId, member.SteamId);
		if (player.GetHeroPawn() is { IsValid: true } pawn)
			member.Hero = pawn.HeroID;
		Chat.PrintToChatAll($"[Lobby] {message} Hero: {member.Hero?.ToDisplayName()}.");
		Console.WriteLine($"[BrawlLobby] Takeover slot={player.Slot} from slot={left.Slot} team={player.TeamNum} hero={member.Hero}");
		return true;
	}

	/// <summary>
	/// Someone came back to their place, but the engine did not give them their hero: they got another slot,
	/// or the match started without them.
	/// </summary>
	public void ReturnToPlace(CCitadelPlayerController player, LobbyMember member, ITimer timer)
	{
		member.WantsPlace = false;
		if (FindLeft(member.SteamId, player.Slot) is { } left && player.TakeOverHero(left)
			&& state.TryRestoreSide(member, player.TeamNum))
		{
			if (player.GetHeroPawn() is { IsValid: true } pawn)
				member.Hero = pawn.HeroID;
			Console.WriteLine($"[BrawlLobby] Returned slot={player.Slot} to the hero from slot={left.Slot}");
			return;
		}
		if (member.PreviousTeam is LobbyTeam.Amber or LobbyTeam.Sapphire)
			LateJoin(player, member.PreviousTeam, member.Hero is { } hero ? hero.ToDisplayName() : "", timer);
	}

	/// <summary>Someone who joins later gets what the others earned on average. Street Brawl gives items by round.</summary>
	private void CatchUp(LobbyMember member, CCitadelPlayerController player, CCitadelPlayerPawn pawn)
	{
		if (state.Settings.UsesDraft)
			return;
		var others = Players.GetAll().Where(c => c.Slot != player.Slot && state.GetMember(c.Slot) is { IsAssigned: true, JoinPending: false }).ToList();
		var team = others.Where(c => state.GetMember(c.Slot)!.Team == member.Team).ToList();
		var compared = state.Settings.EveryoneAlone || team.Count == 0 ? others : team;
		int souls = Wallet.CatchUp([.. compared.Select(c => c.PlayerDataGlobal.GoldNetWorth)], player.PlayerDataGlobal.GoldNetWorth);
		if (souls == 0)
			return;
		pawn.ModifyCurrency(ECurrencyType.EGold, souls, ECurrencySource.ETeamBonus);
		Chat.PrintToChat(player, $"[Lobby] You get {souls} souls to catch up with the others.");
		Console.WriteLine($"[BrawlLobby] Catch-up slot={player.Slot} souls={souls}");
	}

	/// <summary>
	/// SelectHero may finish asynchronously. Keep the row reserved during
	/// initialization, then confirm against a fresh controller and pawn.
	/// </summary>
	public void ConfirmLateJoin(LobbyMember member, ITimer timer)
	{
		member.JoinPending = true;
		timer.Once(3.Seconds(), () =>
		{
			member.JoinPending = false;
			if (state.Phase != LobbyPhase.InMatch || !ReferenceEquals(member, state.GetMember(member.Slot))
				|| !Players.IsConnected(member.Slot) || Players.FromSlot(member.Slot) is not { } current)
				return;
			int team = (int)member.Team;
			if (current.TeamNum == team && current.GetHeroPawn() is { IsValid: true } pawn &&
				pawn.TeamNum == team && pawn.HeroID == member.Hero && HasCoreAbilities(pawn))
			{
				CatchUp(member, current, pawn);
				Chat.PrintToChatAll($"[Lobby] {member.Name} joined {state.TeamDisplayName(member.Team)}. Hero: {pawn.HeroID.ToDisplayName()}.");
				return;
			}
			state.TryJoinTeam(member.Slot, LobbyTeam.Spectator, -1, out _);
			current.ChangeTeam((int)LobbyTeam.Spectator, keepHero: false);
			current.MakeObserver();
			Chat.PrintToChat(current, "[Lobby] Hero failed to initialize. You can try joining again.");
		}).CancelOnMapChange();
	}
}
