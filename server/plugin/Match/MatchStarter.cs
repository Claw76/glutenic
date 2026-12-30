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

	public void EnsurePickedHeroesApplied()
	{
		foreach (var member in state.GetAssignedMembers())
			if (member.Hero is { } hero && Players.IsConnected(member.Slot) && Players.FromSlot(member.Slot) is { } controller)
				ApplyHero(controller, member, hero, onlyRepair: true);
	}

	/// <summary>
	/// Puts a player on their team and hero. An existing pawn gets its ability loadout (signatures 1-4,
	/// dash/stamina, zipline) rebuilt synchronously from VData, so a pre-match team change or lobby
	/// spawn can never leave the hero inert with blank ability slots.
	/// </summary>
	private static void ApplyHero(CCitadelPlayerController controller, LobbyMember member, Heroes hero, bool onlyRepair = false)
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
		if (player.TeamNum is 2 or 3)
		{
			Chat.PrintToChat(player, "[Lobby] Only spectators can join mid-match.");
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
		if (!state.TryLateJoin(player.Slot, team, hero.Value, out string message))
		{
			Chat.PrintToChat(player, $"[Lobby] {message}");
			return;
		}
		ConfirmLateJoin(member, timer);
		player.ChangeTeam((int)team, keepHero: true);
		player.SelectHero(hero.Value);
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
