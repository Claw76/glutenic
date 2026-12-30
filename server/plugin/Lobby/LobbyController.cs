using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;
using Glutenic.Content;
using ITimer = DeadworksManaged.Api.ITimer;

/// <summary>
/// Coordinates the custom match lobby lifecycle, holding PreGameWait
/// (past the loading screen so the live HUD and Deadworks UI bootstrap are active),
/// driving the Panorama UI + chat fallbacks, and starting the match.
/// </summary>
public sealed class LobbyController
{
	private const int VanillaHintDelaySeconds = 4;
	public const string VariantConfigPermission = "brawl.variants.configure";
	public const string MatchControlPermission = "brawl.match.control";
	public const string LootboxConfigPermission = "lootboxes.configure";

	private readonly LobbyState _state;
	private readonly LobbyUi _ui = new();
	private readonly FirstWaveTiming _firstWave = new();
	private readonly MatchStarter _starter;
	private readonly bool _enabled;
	private IHandle? _poll;
	private IHandle? _postGameReturn;
	private ITimer? _timer;

	public LobbyController(ServerOptions options)
	{
		_state = new LobbyState(new MatchSettings(options.InitialTarget))
		{
			HarborEnabled = MapSetting.Parse(options.Maps).Contains(MatchTarget.Harbor.Map),
		};
		_enabled = options.LobbyEnabled;
		_starter = new MatchStarter(_state);
		Settings = new LobbySettingsCommands(_state, CheckLobbyOpen, RefreshAllUi,
			new PresetStore(Path.Combine(ServerFolders.Binaries, "configs", "glutenic-presets.json")));
	}

	internal LobbySettingsCommands Settings { get; }

	internal EmptyMatchWait EmptyMatch { get; } = new();

	public bool IsEnabled => _enabled;

	public LobbyPhase Phase => _state.Phase;

	public LobbyState State => _state;

	internal void Save(SavedSession session)
	{
		session.Lobby = _state.Save();
		session.OpenLobbies = [.. _ui.OpenSlots];
		session.EmptyMatchDeadline = EmptyMatch.Deadline;
	}

	internal void OnLoad(bool isReload, ITimer timer, SavedSession? saved)
	{
		_timer = timer;
		if (!_enabled)
			return;

		LobbyUiEvents.Register(this);
		_state.ClearAll();
		PrepareMap();

		// Without a snapshot, only enter Lobby phase if the match hasn't already started.
		if (saved != null)
			Resume(saved, timer);
		else if (GameRules.IsValid && GameRules.GameState >= EGameState.GameInProgress)
		{
			Transition(LobbyEvent.RestoreInMatch);
			if (GameRules.GameState == EGameState.PostGame)
			{
				Transition(LobbyEvent.MatchEnded);
				SchedulePostGameReturn(timer);
			}
		}
		else
			Transition(LobbyEvent.MapStartup);
		if (_state.Phase == LobbyPhase.Lobby)
		{
			EngineSettings.SetMatchIntroForced(false);
			if (GameRules.IsValid && LobbyLifecycle.ShouldHoldPreGameClock(_state.Phase, GameRules.GameState))
				GameRules.SetGameStartTime(GlobalVars.CurTime);
		}
		// Street Brawl slows time itself at the end of a round.
		if (_state.Phase != LobbyPhase.InMatch)
			EngineSettings.ResetHostTimescale();
		SyncTrooperSpawning();

		SyncConnectedPlayers();
		if (saved != null && _state.Phase == LobbyPhase.Lobby)
			foreach (int slot in saved.OpenLobbies.Where(Players.IsConnected))
				OpenLobbyForSlot(slot);
		_poll = timer.Every(LobbyLifecycle.PollIntervalMs.Milliseconds(), PollLobby);
		Console.WriteLine($"[BrawlLobby] {(isReload ? "Reloaded" : "Loaded")} (phase={_state.Phase})");
	}

	private void PrepareMap()
	{
		LobbyHeroes.Reset();
		_ui.CloseAll();
		GameRules.MatchStartOnAnyMap = true;
		EngineSettings.SyncHarborAvailability(_state);
		EngineSettings.SyncLoadedMatch(_state);
		EngineSettings.EnableDuplicateHeroes();
		ReleaseLoadingScreen();
	}

	private void Resume(SavedSession saved, ITimer timer)
	{
		_state.Restore(saved.Lobby);
		EmptyMatch.Restore(saved.EmptyMatchDeadline);
		foreach (var member in _state.Members.ToList())
		{
			if (!Players.IsConnected(member.Slot))
				_state.RemoveMember(member.Slot);
			else if (member.JoinPending)
				_starter.ConfirmLateJoin(member, timer);
		}
		if (_state.Phase == LobbyPhase.Starting)
			EngineSettings.SetMatchIntroForced(LobbyLifecycle.ShouldUseMatchIntroStart(_state.Settings.Target));
		if (_state.Phase == LobbyPhase.PostGame)
			SchedulePostGameReturn(timer);
	}

	public void OnUnload()
	{
		_poll?.Cancel();
		_postGameReturn?.Cancel();
		EmptyMatch.Cancel();
		_ui.CloseAll();
		GameRules.MatchStartOnAnyMap = false;
		EngineSettings.SetMatchIntroForced(false);
		_firstWave.SetImmediate(false);
		EngineSettings.SetTrooperSpawning(true);
		GameRules.SetWaitingForPlayersRoster(0, 0);
		_state.ClearAll();
	}

	public void OnStartupServer()
	{
		if (!_enabled)
			return;

		EmptyMatch.Cancel();
		_state.ClearAll(keepRoster: true);
		PrepareMap();
		Transition(LobbyEvent.MapStartup);
		EngineSettings.SetMatchIntroForced(false);
		EngineSettings.ResetHostTimescale();
		SyncTrooperSpawning();
		Console.WriteLine("[BrawlLobby] New map startup — holding in pre-match Custom Match lobby");
	}

	public void OnPrecacheResources()
	{
		if (!_enabled)
			return;

		foreach (var member in _state.GetAssignedMembers())
			if (member.Hero is { } hero)
				Precache.AddHero(hero);
	}

	public bool OnGameStateChanging(EGameState currentState, EGameState newState)
	{
		if (!_enabled)
			return true;

		if (newState == EGameState.WaitingForPlayersToJoin)
			SyncTrooperSpawning();

		return LobbyLifecycle.ShouldAllowGameStateChange(_state.Phase, currentState, newState);
	}

	public bool OnGameStateChanged(EGameState newState, ITimer timer)
	{
		if (!_enabled)
			return false;

		Console.WriteLine($"[BrawlLobby] GameState -> {newState} (phase={_state.Phase})");

		switch (newState)
		{
			case EGameState.PreGameWait when _state.Phase is LobbyPhase.Lobby or LobbyPhase.Starting:
				bool holding = _state.Phase == LobbyPhase.Lobby;
				EngineSettings.ResetHostTimescale();
				SyncTrooperSpawning();
				GameRules.SetGameStartTime(GlobalVars.CurTime);
				GameRules.SetGameStateEndTime(GlobalVars.CurTime + (holding ? 600f : LobbyLifecycle.MatchStartCountdownSeconds));
				if (holding)
				{
					EngineSettings.SyncLoadedMatch(_state);
					SyncConnectedPlayers();
					RefreshAllUi();
				}
				return false;

			case EGameState.GameInProgress:
				if (!Transition(LobbyEvent.MatchStarted))
					return false;
				EngineSettings.SetMatchIntroForced(false);
				EngineSettings.ResetHostTimescale();
				_ui.CloseAll();
				GameRules.SetGameStartTime(GlobalVars.CurTime);
				SyncTrooperSpawning();
				_starter.EnsurePickedHeroesApplied();
				Chat.PrintToChatAll("[Lobby] Type /end anytime to end the match and return everyone to the Custom Match lobby.");
				return true;

			case EGameState.PostGame:
				if (!Transition(LobbyEvent.MatchEnded))
					return false;
				SchedulePostGameReturn(timer);
				_ui.CloseAll();
				Chat.PrintToChatAll($"[Lobby] Match over! Returning to Custom Match lobby in {LobbyLifecycle.AutoReturnDelaySeconds}s... (or type /rematch now)");
				return false;
		}
		return false;
	}

	/// <summary>Runs before the player enters the game. Bots skip it.</summary>
	public void OnClientConnect()
	{
		if (EmptyMatch.PlayerConnecting(Environment.TickCount64))
			ReloadLobby("Nobody returned in time");
	}

	public void OnClientFullConnect(ClientFullConnectEvent args)
	{
		if (!_enabled || args.Controller is not { } controller)
			return;

		var member = Track(controller);
		if (!member.IsBot)
			EmptyMatch.Cancel();
		member.HasBootstrap = !controller.IsBot && UI.HasClientBootstrap(controller.Slot);

		Console.WriteLine($"[BrawlLobby] Player joined slot={controller.Slot} name={member.Name} bot={member.IsBot} bootstrap={member.HasBootstrap}");

		if (_state.Phase == LobbyPhase.Lobby)
		{
			SyncMemberTeam(controller);
			RefreshAllUi();
			if (member.HasBootstrap && !_ui.IsLobbyOpen(controller.Slot))
				OpenLobbyForSlot(controller.Slot);
		}
		else if (_state.Phase == LobbyPhase.InMatch && !member.IsBot)
		{
			TrackPlayingTeam(controller, member);
			if (!member.IsAssigned)
				_starter.InviteSpectator(controller);
		}
	}

	public void OnClientDisconnect(ClientDisconnectedEvent args)
	{
		if (!_enabled)
			return;

		bool mapChange = args.IsMapChange || Server.IsChangingLevel;
		bool lastPlayer = !mapChange && _state.ShouldReloadAfterDisconnect(args.Slot);
		_ui.ForgetSlot(args.Slot);
		if (_state.RemoveMember(args.Slot, mapChange) && _state.Phase == LobbyPhase.Lobby)
			RefreshAllUi();
		if (!lastPlayer)
			return;
		if (EmptyMatch.LastPlayerLeft(_state.Phase, Environment.TickCount64))
			ReloadLobby("Last player disconnected");
		else
			Console.WriteLine($"[BrawlLobby] Last player disconnected; keeping the match for {EmptyMatchWait.GraceMs / 1000}s");
	}

	public HookResult OnClientConCommand(ClientConCommandEvent args)
	{
		if (!_enabled || _state.Phase != LobbyPhase.Lobby)
			return HookResult.Continue;

		// Deadworks includes the command itself in argv[0]. Let the engine
		// finish the selection so its own HUD dismisses the hero screen.
		if (args.Command == "selecthero" && args.Controller is { IsBot: false } player
			&& args.Args.Length >= 2 && LobbyHeroes.FindNative(args.Args[1]) is { } pick)
		{
			Track(player);
			ApplyHeroPick(player, pick.Hero, triggerSelectHero: false);
		}
		if (args.Command is "changeteam" or "jointeam")
			return HookResult.Stop;

		return HookResult.Continue;
	}

	private void SchedulePostGameReturn(ITimer timer)
	{
		_postGameReturn?.Cancel();
		_postGameReturn = timer.Once(LobbyLifecycle.AutoReturnDelaySeconds.Seconds(), () =>
		{
			if (_state.Phase == LobbyPhase.PostGame)
				ReloadLobby("Match ended (auto-return)");
		}).CancelOnMapChange();
	}

	private void PollLobby()
	{
		if (EmptyMatch.IsOver(Environment.TickCount64))
			ReloadLobby("Nobody returned in time");
		if (_state.Phase != LobbyPhase.Lobby || Server.IsChangingLevel)
			return;

		long now = DateTime.UtcNow.Ticks;

		// Keep the engine from leaving PreGameWait while friends organize teams and pick heroes.
		EngineSettings.ResetHostTimescale();
		if (GameRules.IsValid && LobbyLifecycle.ShouldHoldPreGameClock(_state.Phase, GameRules.GameState))
		{
			SyncTrooperSpawning();
			GameRules.SetGameStartTime(GlobalVars.CurTime);
			if (GameRules.GameStateEndTime < GlobalVars.CurTime + 30f)
				GameRules.SetGameStateEndTime(GlobalVars.CurTime + 600f);
		}

		// Discover any connected clients (including bots added via console) not yet tracked.
		SyncConnectedPlayers();

		bool needsRefresh = false;
		foreach (var member in _state.Members.ToList())
		{
			if (!Players.IsConnected(member.Slot))
			{
				_ui.ForgetSlot(member.Slot);
				_state.RemoveMember(member.Slot);
				needsRefresh = true;
				continue;
			}

			if (member.IsBot)
				continue;

			// Some native selection paths update the pawn without a client
			// command. Never count a previously spawned hero as a new pick.
			if (member.HeroBeforePicker is int before && Players.FromSlot(member.Slot) is { } player
				&& player.GetHeroPawn() is { IsValid: true } pawn
				&& (int)pawn.HeroID != before && LobbyHeroes.IsPlayable(pawn.HeroID))
			{
				ApplyHeroPick(player, pawn.HeroID, triggerSelectHero: false);
			}

			bool hasBootstrap = UI.HasClientBootstrap(member.Slot);
			if (hasBootstrap && !member.HasBootstrap)
			{
				member.HasBootstrap = true;
				OpenLobbyForSlot(member.Slot);
				Console.WriteLine($"[BrawlLobby] Client bootstrap ready for slot={member.Slot} ({member.Name}) — opened Custom Match UI");
			}
			else if (!hasBootstrap && !member.WelcomedVanilla
				&& (now - member.ConnectedAtTicks) >= VanillaHintDelaySeconds * TimeSpan.TicksPerSecond)
			{
				member.WelcomedVanilla = true;
				SendVanillaWelcome(member.Slot);
			}
		}

		if (needsRefresh)
			RefreshAllUi();
	}

	// ─── Actions (shared by Panorama UI & Chat/Console commands) ───────────

	private bool CheckEnabled(Caller caller)
	{
		if (!_enabled)
			caller.Reply("[Lobby] Pre-match lobby is disabled.");
		return _enabled;
	}

	private bool CheckLobbyOpen(Caller caller)
	{
		if (!CheckEnabled(caller))
			return false;
		if (_state.Phase != LobbyPhase.Lobby)
			caller.Reply("[Lobby] The match has already started. Use /rematch to return to the pre-match lobby.");
		return _state.Phase == LobbyPhase.Lobby;
	}

	/// <summary>Tells everyone about a change and applies it to the engine and UI. A failure answers only the caller.</summary>
	private bool Finish(Caller caller, bool ok, string message)
	{
		if (!ok)
		{
			caller.Reply($"[Lobby] {message}");
			return false;
		}
		SyncAllMemberTeams();
		Chat.PrintToChatAll($"[Lobby] {message}");
		Console.WriteLine($"[BrawlLobby] {message}");
		RefreshAllUi();
		return true;
	}

	public void HandleToggleLobby(Caller caller)
	{
		if (caller.Player is not { } player)
		{
			if (CheckEnabled(caller))
				caller.Reply(_state.BuildTextSummary());
			return;
		}
		if (!CheckLobbyOpen(caller))
			return;

		var member = Track(player);
		if (!UI.HasClientBootstrap(player.Slot))
			SendSummary(caller.Reply);
		else if (_ui.IsLobbyOpen(player.Slot))
			HideUi(player);
		else
		{
			member.HeroBeforePicker = null;
			RefreshAllUi();
			OpenLobbyForSlot(player.Slot);
		}
	}

	internal void HideUi(CCitadelPlayerController player)
	{
		_ui.CloseForSlot(player.Slot);
		Chat.PrintToChat(player, "[Lobby] Hidden Custom Match UI. Type /lobby to reopen.");
	}

	private void TrackPlayingTeam(CCitadelPlayerController player, LobbyMember member)
	{
		if (!member.IsAssigned && SoloTeams.IsPlaying(player.TeamNum) &&
			_state.TryRestoreSide(member, player.TeamNum) &&
			player.GetHeroPawn() is { IsValid: true } pawn)
			member.Hero = pawn.HeroID;
	}

	public void HandleJoinTeam(CCitadelPlayerController player, LobbyTeam team, int preferredRow = -1, string heroQuery = "")
	{
		if (_enabled && _state.Phase == LobbyPhase.InMatch && team is LobbyTeam.Amber or LobbyTeam.Sapphire)
		{
			if (_timer == null)
				return;
			Track(player);
			_starter.LateJoin(player, team, heroQuery, _timer);
			return;
		}
		var caller = Caller.Of(player);
		if (!CheckLobbyOpen(caller))
			return;
		Track(player);
		Finish(caller, _state.TryJoinTeam(player.Slot, team, preferredRow, out string message), message);
	}

	public void HandleSelectHero(CCitadelPlayerController player, string query)
	{
		var caller = Caller.Of(player);
		if (!CheckLobbyOpen(caller))
			return;
		var member = Track(player);
		query = query.Trim();
		if (query.Length > 0)
		{
			HeroEntry? picked = query.Equals("random", StringComparison.OrdinalIgnoreCase)
				? LobbyHeroes.RandomHero(Random.Shared) : LobbyHeroes.Find(query);
			if (picked is { } entry)
				ApplyHeroPick(player, entry.Hero, triggerSelectHero: true);
			else
				caller.Reply($"[Lobby] Unknown hero '{query}'. Type /heroes to see available heroes.");
			return;
		}
		if (!UI.HasClientBootstrap(player.Slot))
		{
			caller.Reply("[Lobby] Usage: /hero <name|random> (e.g. /hero haze, /hero abrams). Type /heroes for the full list.");
			return;
		}

		SyncMemberTeam(player);
		member.HeroBeforePicker = player.GetHeroPawn() is { IsValid: true } current ? (int)current.HeroID : -1;
		_ui.CloseForSlot(player.Slot);
		UI.Panel(LobbyUi.LobbyPanelId).SendRaw(player.Recipients, LobbyUi.EvOpenPicker);
		RefreshAllUi();
		caller.Reply("[Lobby] Pick a hero in Deadlock or use /hero <name|random>. Type /lobby to go back.");
	}

	public void HandleClearHero(CCitadelPlayerController player)
	{
		var caller = Caller.Of(player);
		if (!CheckLobbyOpen(caller))
			return;
		Track(player);
		Finish(caller, _state.TryClearHero(player.Slot, out string message), message);
	}

	public void HandleListHeroes(Caller caller)
	{
		var names = LobbyHeroes.All.Select(h => h.DisplayName).ToList();
		// Split into short lines so chat stays readable for vanilla Steam clients.
		caller.Reply($"[Lobby] Playable heroes ({names.Count}) — duplicate heroes allowed:");
		foreach (var line in names.Chunk(8))
			caller.Reply(string.Join(", ", line));
	}

	public void HandleSwapTeams(Caller caller)
	{
		if (CheckLobbyOpen(caller) && CheckHost(caller))
			Finish(caller, _state.SwapTeams(out string message), message);
	}

	public void HandleRandomizeTeams(Caller caller)
	{
		if (!CheckLobbyOpen(caller) || !CheckHost(caller))
			return;
		SyncConnectedPlayers();
		if (Finish(caller, _state.RandomizeTeams(Random.Shared, out string message), message))
			SendSummary(Chat.PrintToChatAll);
	}

	public void HandleShuffleWithinTeams(Caller caller)
	{
		if (CheckLobbyOpen(caller) && CheckHost(caller))
			Finish(caller, _state.ShuffleWithinTeams(Random.Shared, out string message), message);
	}

	public void HandleStartMatch(Caller caller)
	{
		if (!CheckEnabled(caller) || !CheckHost(caller))
			return;
		EngineSettings.SyncHarborAvailability(_state);
		string? blocker = !_state.CanStartMatch(out string reason) ? $"Cannot start yet: {reason}"
			: Server.IsChangingLevel || !GameRules.IsValid || GameRules.GameState != EGameState.PreGameWait
				? "Wait for the map to finish loading."
			: _state.Settings.Target.RequiresReload(Server.MapName, MatchEngine.CurrentRules)
				? "Loaded map or rules do not match the lobby. Use Reload Map or /rematch to reload."
			: null;
		if (blocker != null)
		{
			caller.Reply($"[Lobby] {blocker}");
			return;
		}
		if (!Transition(LobbyEvent.BeginStarting))
			return;
		_ui.CloseAll();
		_starter.Start(caller.Name);
	}

	public void HandleRematch(Caller caller)
	{
		if (!CheckEnabled(caller) || !CheckHost(caller) || Server.IsChangingLevel)
			return;
		Chat.PrintToChatAll(_state.NeedsReload
			? $"[Lobby] {caller.Name} requested Reload Map. Loading {_state.Settings.Title} on {_state.Settings.Target.MapName}..."
			: $"[Lobby] {caller.Name} requested a rematch. Returning to Custom Match...");
		ReloadLobby("Rematch requested");
	}

	private void ReloadLobby(string reason)
	{
		if (Server.IsChangingLevel)
			return;
		string map = _state.Settings.Target.Map;
		Console.WriteLine($"[BrawlLobby] {reason}; reloading {map}");
		_state.SaveRoster();
		_postGameReturn?.Cancel();
		EmptyMatch.Cancel();
		EngineSettings.SetMatchIntroForced(false);
		EngineSettings.ResetHostTimescale();
		_ui.CloseAll();
		Server.ChangeLevel(map);
	}

	public void HandleHelp(Caller caller)
	{
		caller.Reply("[Lobby] Commands: /amber, /sapphire, /spec, /unassign, /hero <name|random>, /heroes, /mayhem, /lobby");
		caller.Reply("[Lobby] Lobby host: /start, /rematch, /randomize, /swap, /shuffle, /host <player name or #slot>");
		caller.Reply("[Lobby] Spectating a match? Use /amber <hero> or /sapphire <hero> to join.");
		caller.Reply("[Lobby] License and source code: /source");
		if (caller.HasPermission(VariantConfigPermission))
		{
			caller.Reply("[Lobby] Admin: /mode <brawl|normal|royale|ffa>, /matchmap <midtown|harbor>, /ffa <kill limit>");
			if (_state.Settings.Target == MatchTarget.Harbor)
				caller.Reply("[Lobby] Admin: /harborbalance [on|off]");
			if (_state.Settings.UsesDraft)
				caller.Reply("[Lobby] Admin: /variants <default|corrupted|enhanced|vanilla> or /variants <amber|sapphire> <corrupted|enhanced|vanilla>");
			caller.Reply("[Lobby] Admin: /ccguard, /rarecorruption. " + LobbySettingsCommands.MayhemUsage);
			caller.Reply("[Lobby] Admin: " + LobbySettingsCommands.PresetUsage);
		}
		if (LobbySettingsCommands.CanConfigureLootboxes(caller))
			caller.Reply("[Lobby] Admin: /lootboxes [on|off|random|brawl|tier|typeandtier|pool <random|brawl>|layout <tier|typeandtier>]");
	}

	// ─── Engine sync ───────────────────────────────────────────────────────

	private void SyncTrooperSpawning()
	{
		_firstWave.SetImmediate(MatchEngine.CurrentRules == MatchRules.Normal);
		EngineSettings.SetTrooperSpawning(LobbyLifecycle.ShouldEnableTrooperSpawning(_state.Phase)
			&& !_state.Settings.EveryoneAlone);
	}

	private void SyncMemberTeam(CCitadelPlayerController controller)
	{
		if (_state.GetMember(controller.Slot) is not { IsAssigned: true } member || controller.TeamNum == (int)member.Team)
			return;
		controller.ChangeTeam((int)member.Team, keepHero: true);
		Console.WriteLine($"[BrawlLobby] Synced slot={controller.Slot} ({member.Name}) engine team -> {(int)member.Team}");
	}

	private void SyncAllMemberTeams()
	{
		foreach (var member in _state.GetAssignedMembers())
			if (Players.IsConnected(member.Slot) && Players.FromSlot(member.Slot) is { } controller)
				SyncMemberTeam(controller);
	}

	private void ApplyHeroPick(CCitadelPlayerController player, Heroes hero, bool triggerSelectHero)
	{
		if (!Finish(Caller.Of(player), _state.TrySelectHero(player.Slot, hero, out string message), message))
			return;
		if (triggerSelectHero && _state.GetMember(player.Slot) is { IsAssigned: true }
			&& (player.GetHeroPawn() is not { IsValid: true } current || current.HeroID != hero))
			player.SelectHero(hero);
		if (!_ui.IsLobbyOpen(player.Slot))
			OpenLobbyForSlot(player.Slot);
	}

	private static bool IsVariantAdmin(int slot) => HasAny(slot, VariantConfigPermission, LootboxConfigPermission);

	private static bool HasAny(int slot, params ReadOnlySpan<string> permissions)
	{
		try
		{
			if (Players.FromSlot(slot) is { IsBot: false } player)
				foreach (string permission in permissions)
					if (player.HasPermission(permission))
						return true;
			return false;
		}
		catch
		{
			return false;
		}
	}

	// ─── Lobby host ────────────────────────────────────────────────────────

	private static bool IsMatchAdmin(int slot) => HasAny(slot, MatchControlPermission, VariantConfigPermission);

	/// <summary>Whether a player may start, end and rearrange matches.</summary>
	private bool IsHost(int slot) => _state.IsHost(slot, IsMatchAdmin);

	private bool CheckHost(Caller caller)
	{
		if (caller.IsConsole || (caller.Player is { } player && IsHost(player.Slot)))
			return true;
		string? host = _state.Members.FirstOrDefault(m => IsHost(m.Slot))?.Name;
		caller.Reply($"[Lobby] Only the lobby host can do that{(host == null ? "" : $": ask {host}")}.");
		return false;
	}

	/// <summary>Without a name, says who the host is. Works during a match too, because the host can end it.</summary>
	public void HandleHost(Caller caller, string query)
	{
		if (!CheckEnabled(caller))
			return;
		if (string.IsNullOrWhiteSpace(query))
		{
			caller.Reply($"[Lobby] {_state.DescribeHost(IsMatchAdmin)} Hand over with /host <player name or #slot>.");
			return;
		}
		if (!CheckHost(caller))
			return;
		if (!_state.TryHandOverHost(query, IsMatchAdmin, out string message))
		{
			caller.Reply($"[Lobby] {message}");
			return;
		}
		Chat.PrintToChatAll($"[Lobby] {caller.Name}: {message}");
		Console.WriteLine($"[BrawlLobby] {caller.Name}: {message}");
		if (_state.Phase == LobbyPhase.Lobby)
			RefreshAllUi();
	}

	private bool Transition(LobbyEvent evt)
	{
		if (_state.TryTransition(evt, out string error))
			return true;
		Console.WriteLine($"[BrawlLobby] {error}");
		return false;
	}

	private void OpenLobbyForSlot(int slot) => _ui.OpenLobby(slot, _state, IsVariantAdmin(slot), IsHost(slot));

	private void RefreshAllUi()
	{
		ReleaseLoadingScreen();
		_ui.RefreshAll(_state, IsVariantAdmin, IsHost);
	}

	// Keep WaitingForPlayersToJoin unblocked so connecting clients immediately
	// leave the fullscreen loading screen and enter PreGameWait where the live HUD runs.
	private static void ReleaseLoadingScreen() => GameRules.SetWaitingForPlayersRoster(0, 0);

	private void SyncConnectedPlayers()
	{
		foreach (var controller in Players.GetAll())
		{
			var member = Track(controller);
			if (_state.Phase is LobbyPhase.InMatch or LobbyPhase.PostGame)
				TrackPlayingTeam(controller, member);
		}
	}

	private LobbyMember Track(CCitadelPlayerController controller) => _state.AddOrUpdateMember(controller.Slot,
		controller.PlayerSteamId, controller.PlayerName, controller.IsBot, DateTime.UtcNow.Ticks);

	private void SendVanillaWelcome(int slot)
	{
		string variants = _state.Settings.UsesDraft ? _state.DescribeVariants() + ", " : "";
		Chat.PrintToChat(slot, $"[Lobby] {_state.Settings.Title} Custom Match ({variants}Duplicate Heroes ON)");
		Chat.PrintToChat(slot, "[Lobby] Chat commands: /amber, /sapphire, /spec, /hero <name|random>, /lobby, /lobbyhelp. The lobby host uses /start.");
		if (_state.Settings.Lootboxes is { } loot)
			Chat.PrintToChat(slot, $"[Lobby] Lootboxes: {LootboxCatalog.PoolLabel(loot.Pool)} pool / {LootboxCatalog.LayoutLabel(loot.Layout)} boxes");
		if (_state.Settings.BattleRoyale != null)
			Chat.PrintToChat(slot, $"[Lobby] Battle Royale: {BattleRoyalePolicy.Rules}");
		if (_state.Settings.FreeForAll is { } freeForAll)
			Chat.PrintToChat(slot, $"[Lobby] Free For All: {FreeForAllPolicy.Rules(freeForAll)}");
	}

	private void SendSummary(Action<string> send)
	{
		foreach (string line in _state.BuildTextSummary().Split('\n'))
			send(line);
	}
}
