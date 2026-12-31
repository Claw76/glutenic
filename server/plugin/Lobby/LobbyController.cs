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
	/// <summary>The engine gives a returning player their old hero by itself if it can.</summary>
	private const int ReturnDelayMs = 2000;
	public const string VariantConfigPermission = "brawl.variants.configure";
	public const string MatchControlPermission = "brawl.match.control";
	public const string LootboxConfigPermission = "lootboxes.configure";

	private readonly LobbyState _state;
	private readonly LobbyUi _ui = new();
	private readonly FirstWaveTiming _firstWave = new();
	private readonly MatchStarter _starter;
	private readonly Warmup _warmup;
	private readonly LobbyStatusUi _status = new();
	private readonly ForfeitVote _forfeit = new();
	private readonly bool _enabled;
	private IHandle? _poll;
	private IHandle? _postGameReturn;
	private IHandle? _countdown;
	private ITimer? _timer;
	/// <summary>A map load was asked for and no new map has started yet.</summary>
	private bool _loading;

	public LobbyController(ServerOptions options)
	{
		_state = new LobbyState(new MatchSettings(options.InitialTarget))
		{
			HarborEnabled = MapSetting.Parse(options.Maps).Contains(MatchTarget.Harbor.Map),
		};
		_enabled = options.LobbyEnabled;
		_starter = new MatchStarter(_state);
		_warmup = new Warmup(_state);
		Settings = new LobbySettingsCommands(_state, CheckLobbyOpen, RefreshAllUi,
			new PresetStore(Path.Combine(ServerFolders.Binaries, "configs", "glutenic-presets.json")));
	}

	internal LobbySettingsCommands Settings { get; }
	internal MatchStarter Starter => _starter;

	internal EmptyMatchWait EmptyMatch { get; } = new();

	public bool IsEnabled => _enabled;

	/// <summary>Raised with the Steam IDs of the old and the new player of a hero.</summary>
	internal event Action<ulong, ulong> OwnerChanged
	{
		add => _starter.OwnerChanged += value;
		remove => _starter.OwnerChanged -= value;
	}

	public LobbyPhase Phase => _state.Phase;

	public LobbyState State => _state;

	internal void Save(SavedSession session)
	{
		session.Lobby = _state.Save();
		session.OpenLobbies = [.. _ui.OpenSlots];
		session.EmptyMatchDeadline = EmptyMatch.Deadline;
		session.ForfeitVotes = _forfeit.Save();
		session.Fighters = _warmup.Save();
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
		{
			Transition(LobbyEvent.MapStartup);
			_state.BeginMap();
		}
		if (_state.Phase == LobbyPhase.Lobby)
		{
			EngineSettings.SetMatchIntroForced(false);
			if (GameRules.IsValid && LobbyLifecycle.ShouldHoldPreGameClock(_state.Phase, GameRules.GameState, _state.WarmupRunning))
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
		_forfeit.Restore(saved.ForfeitVotes);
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
		if (_state.WarmupRunning)
			_warmup.Started(saved.Fighters);
	}

	public void OnUnload()
	{
		_poll?.Cancel();
		_countdown?.Cancel();
		_warmup.Stop();
		_status.HideAll();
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

		_loading = false;
		EmptyMatch.Cancel();
		_countdown?.Cancel();
		_warmup.Stop();
		_status.HideAll();
		_forfeit.Clear();
		_state.ClearAll(keepRoster: true);
		PrepareMap();
		Transition(LobbyEvent.MapStartup);
		_state.BeginMap();
		EngineSettings.SetMatchIntroForced(false);
		EngineSettings.ResetHostTimescale();
		SyncTrooperSpawning();
		Console.WriteLine("[BrawlLobby] New map startup — holding in pre-match Custom Match lobby");
	}

	public void OnPrecacheResources()
	{
		if (!_enabled)
			return;

		foreach (var hero in _state.HeroesInUse())
			Precache.AddHero(hero);
	}

	public bool OnGameStateChanging(EGameState currentState, EGameState newState)
	{
		if (!_enabled)
			return true;

		if (newState == EGameState.WaitingForPlayersToJoin)
			SyncTrooperSpawning();

		return LobbyLifecycle.ShouldAllowGameStateChange(_state.Phase, currentState, newState, _state.WarmupRunning);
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
				else
					ShowCountdown();
				return false;

			case EGameState.GameInProgress when _state is { Phase: LobbyPhase.Lobby, WarmupRunning: true }:
				EngineSettings.ResetHostTimescale();
				GameRules.SetGameStartTime(GlobalVars.CurTime);
				SyncTrooperSpawning();
				_warmup.Started();
				Chat.PrintToChatAll("[Lobby] Warmup: fight until the host starts the match. Nothing here counts. /lobby opens the lobby.");
				CloseForFighters();
				return false;

			case EGameState.GameInProgress:
				if (!Transition(LobbyEvent.MatchStarted))
					return false;
				EngineSettings.SetMatchIntroForced(false);
				EngineSettings.ResetHostTimescale();
				_ui.CloseAll();
				_status.HideAll();
				_forfeit.Clear();
				GameRules.SetGameStartTime(GlobalVars.CurTime);
				SyncTrooperSpawning();
				_starter.EnsurePickedHeroesApplied(timer);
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
	public void OnClientConnect(ulong steamId)
	{
		_state.KeepWhileLoading(steamId);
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
			if (member.HasBootstrap && _state.Pending == null && !_ui.IsLobbyOpen(controller.Slot))
				OpenLobbyForSlot(controller.Slot);
		}
		else if (_state.Phase == LobbyPhase.InMatch && !member.IsBot)
		{
			TrackPlayingTeam(controller, member);
			if (!member.IsAssigned && !member.WantsPlace)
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
		_status.ForgetSlot(args.Slot);
		_warmup.ForgetSlot(args.Slot);
		var member = _state.GetMember(args.Slot);
		if (_state.RemoveMember(args.Slot, mapChange) && _state.Phase == LobbyPhase.Lobby)
			RefreshAllUi();
		if (!mapChange && _state.Phase == LobbyPhase.InMatch && _state.Settings.BattleRoyale == null
			&& member is { IsBot: false, IsAssigned: true, SteamId: not 0 })
			Chat.PrintToChatAll($"[Lobby] {member.Name} left. Their place is kept for {LobbyState.PlaceMs / 60_000} minutes.");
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
		if (_state.Pending != null)
			return args.Command is "selecthero" or "changeteam" or "jointeam" ? HookResult.Stop : HookResult.Continue;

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
		if (Server.IsChangingLevel)
			return;
		if (_loading)
			RecoverFromFailedLoad();
		if (_state.Phase == LobbyPhase.InMatch)
			PollPlaces();
		if (_state.Phase == LobbyPhase.Starting)
			SyncCountdown();
		if (_state.Phase != LobbyPhase.Lobby)
			return;

		long now = DateTime.UtcNow.Ticks;

		// Keep the engine from leaving PreGameWait while friends organize teams and pick heroes.
		EngineSettings.ResetHostTimescale();
		if (GameRules.IsValid && LobbyLifecycle.ShouldHoldPreGameClock(_state.Phase, GameRules.GameState, _state.WarmupRunning))
		{
			SyncTrooperSpawning();
			GameRules.SetGameStartTime(GlobalVars.CurTime);
			if (!_state.WarmupRunning && GameRules.GameStateEndTime < GlobalVars.CurTime + 30f)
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
				if (_state.Pending == null)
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
		_warmup.TryBegin();
		_warmup.Poll();
		PollPendingStart();
		SyncStatus();
	}

	/// <summary>Brings back players whose place waits for them, and offers the places of those who stay away.</summary>
	private void PollPlaces()
	{
		foreach (var away in _state.TakeExpiredPlaces())
		{
			if (_state.Settings.EveryoneAlone)
			{
				Chat.PrintToChatAll($"[Lobby] {away.Name} did not return. A spectator can join in their place.");
				_starter.Retire(away);
			}
			else
				Chat.PrintToChatAll($"[Lobby] {away.Name} did not return. A spectator can take over their {away.Hero?.ToDisplayName() ?? "hero"} with /{away.Team.ToString().ToLowerInvariant()}.");
		}
		foreach (var member in _state.Members.Where(m => m.WantsPlace).ToList())
		{
			if (!Players.IsConnected(member.Slot) || Players.FromSlot(member.Slot) is not { } player)
				continue;
			TrackPlayingTeam(player, member);
			if (member.IsAssigned)
				member.WantsPlace = false;
			else if (member.ReturnAt == 0)
				member.ReturnAt = Environment.TickCount64 + ReturnDelayMs;
			else if (Environment.TickCount64 >= member.ReturnAt && _timer != null)
				_starter.ReturnToPlace(player, member, _timer);
		}
	}

	private void PollPendingStart()
	{
		if (_state.Pending is not { } pending || !GameRules.IsValid || GameRules.GameState != EGameState.PreGameWait)
			return;
		var decision = _state.DecidePendingStart(out string reason);
		if (decision == StartDecision.Start && _state.NeedsReload)
			(decision, reason) = (StartDecision.Cancel, "the server could not load the selected map and rules");
		if (decision == StartDecision.Start)
			BeginMatch(pending.StartedBy);
		else if (decision == StartDecision.Cancel)
		{
			_state.CancelPendingStart();
			Chat.PrintToChatAll($"[Lobby] The match did not start: {reason}");
			Console.WriteLine($"[BrawlLobby] Pending start cancelled: {reason}");
			ReopenLobbies();
		}
	}

	private void ReopenLobbies()
	{
		foreach (var member in _state.Members.Where(m => m is { IsBot: false, HasBootstrap: true }).ToList())
			OpenLobbyForSlot(member.Slot);
	}

	/// <summary>The old map keeps running when the engine cannot load the new one.</summary>
	private void RecoverFromFailedLoad()
	{
		_loading = false;
		_state.MapChangeFailed();
		Console.WriteLine($"[BrawlLobby] The map did not load (phase={_state.Phase})");
		Chat.PrintToChatAll($"[Lobby] The server could not load {_state.Settings.Target.MapName}. The host can try again with {(_state.Phase == LobbyPhase.Lobby ? "/start" : "/rematch")}.");
		if (_state.Phase != LobbyPhase.Lobby)
			return;
		if (_state.WarmupRunning)
			_warmup.Started();
		ReopenLobbies();
	}

	private void SyncStatus()
	{
		if (_state.Phase != LobbyPhase.Lobby)
			return;
		string? guest = LobbyStatusUi.Describe(_state, viewerIsHost: false), host = LobbyStatusUi.Describe(_state, viewerIsHost: true);
		foreach (var member in _state.Members)
			if (member is { IsBot: false, HasBootstrap: true })
				_status.Show(member.Slot, _ui.IsLobbyOpen(member.Slot) || member.HeroBeforePicker.HasValue ? null : IsHost(member.Slot) ? host : guest);
	}

	private void ShowCountdown()
	{
		_status.StartCountdown(LobbyLifecycle.MatchStartCountdownSeconds);
		SyncCountdown();
	}

	private void SyncCountdown()
	{
		if (_timer != null)
			_status.SyncCountdown(_state.Members.Where(m => !m.IsBot).Select(m => m.Slot), _timer);
	}

	private void CloseForFighters()
	{
		foreach (var member in _state.Members.Where(m => m is { IsBot: false, IsReady: true }).ToList())
			_ui.CloseForSlot(member.Slot);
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
		else if (_state.Pending != null)
			caller.Reply("[Lobby] The match is about to start. The host can use /rematch to go back to the lobby.");
		return _state is { Phase: LobbyPhase.Lobby, Pending: null };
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
		// Without a hero, somebody else took theirs over.
		if (!member.IsAssigned && SoloTeams.IsPlaying(player.TeamNum) &&
			player.GetHeroPawn() is { IsValid: true } pawn &&
			_state.TryRestoreSide(member, player.TeamNum))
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
		EngineSettings.SyncLoadedMatch(_state);
		string? blocker = !_state.CanStartMatch(out string reason) ? $"Cannot start yet: {reason}"
			: Server.IsChangingLevel || !GameRules.IsValid || GameRules.GameState != EGameState.PreGameWait && !_state.WarmupRunning
				? "Wait for the map to finish loading."
			: _state is { Pending: not null, NeedsReload: true } ? "The server is still loading the selected map and rules."
			: null;
		if (blocker != null)
		{
			caller.Reply($"[Lobby] {blocker}");
			return;
		}
		// A second /start while players still load does not wait for them.
		if (_state.NeedsReload && _state.Pending == null)
		{
			_state.BeginPendingStart(caller.Name);
			Chat.PrintToChatAll($"[Lobby] {caller.Name} is starting {_state.Settings.Title}. {_state.Settings.Target.MapName} reloads first, and the match starts when everyone is back.");
			LoadMap("Match start");
			return;
		}
		BeginMatch(caller.Name);
	}

	private void BeginMatch(string startedBy)
	{
		if (!Transition(LobbyEvent.BeginStarting))
			return;
		_ui.CloseAll();
		// Normal rules count down in the base by themselves. Street Brawl would start at once.
		if (LobbyLifecycle.ShouldUseMatchIntroStart(_state.Settings.Target) || _timer == null)
		{
			_starter.Start(startedBy);
			return;
		}
		ShowCountdown();
		_countdown?.Cancel();
		_countdown = _timer.Once(((int)LobbyLifecycle.MatchStartCountdownSeconds).Seconds(), () =>
		{
			if (_state.Phase == LobbyPhase.Starting)
				_starter.Start(startedBy);
		}).CancelOnMapChange();
	}

	/// <summary>More than half of the connected players on a team can give up the match.</summary>
	public void HandleForfeit(CCitadelPlayerController player)
	{
		var caller = Caller.Of(player);
		if (!CheckEnabled(caller))
			return;
		if (_state.Phase != LobbyPhase.InMatch || !GameRules.IsValid || GameRules.GameState != EGameState.GameInProgress)
		{
			caller.Reply("[Lobby] There is no match to give up.");
			return;
		}
		if (_state.Settings.EveryoneAlone)
		{
			caller.Reply("[Lobby] You cannot give up here, because everyone fights alone. The host can use /end.");
			return;
		}
		if (_state.GetMember(player.Slot) is not { IsAssigned: true, SteamId: not 0 } member)
		{
			caller.Reply("[Lobby] Only players of the match can give up.");
			return;
		}
		var team = _state.Members.Where(m => !m.IsBot && m.Team == member.Team).Select(m => m.SteamId).ToList();
		int votes = _forfeit.Vote(member.SteamId, team, Environment.TickCount64), needed = ForfeitVote.Needed(team.Count);
		string name = _state.TeamDisplayName(member.Team);
		if (votes < needed)
		{
			Chat.PrintToChatAll($"[Lobby] {member.Name} wants to give up for {name} ({votes}/{needed}). Teammates can agree with /ff within a minute.");
			return;
		}
		_forfeit.Clear();
		Chat.PrintToChatAll($"[Lobby] {name} gives up.");
		Console.WriteLine($"[BrawlLobby] {member.Team} forfeits");
		GameRules.WinningTeam = member.Team == LobbyTeam.Amber ? (int)LobbyTeam.Sapphire : (int)LobbyTeam.Amber;
	}

	public void HandleRematch(Caller caller)
	{
		if (!CheckEnabled(caller) || !CheckHost(caller) || Server.IsChangingLevel)
			return;
		Chat.PrintToChatAll(_state.NeedsReload
			? $"[Lobby] {caller.Name} reloads the map. Loading {_state.Settings.Title} on {_state.Settings.Target.MapName}..."
			: $"[Lobby] {caller.Name} requested a rematch. Returning to Custom Match...");
		ReloadLobby("Rematch requested");
	}

	private void ReloadLobby(string reason)
	{
		_state.CancelPendingStart();
		LoadMap(reason);
	}

	private void LoadMap(string reason)
	{
		if (Server.IsChangingLevel)
			return;
		string map = _state.Settings.Target.Map;
		Console.WriteLine($"[BrawlLobby] {reason}; reloading {map}");
		_state.SaveRoster();
		_postGameReturn?.Cancel();
		_countdown?.Cancel();
		EmptyMatch.Cancel();
		_warmup.Stop();
		EngineSettings.SetMatchIntroForced(false);
		EngineSettings.ResetHostTimescale();
		_ui.CloseAll();
		_status.HideAll();
		_loading = true;
		Server.ChangeLevel(map);
	}

	public void HandleHelp(Caller caller)
	{
		caller.Reply("[Lobby] Commands: /amber, /sapphire, /spec, /unassign, /hero <name|random>, /heroes, /mayhem, /lobby");
		caller.Reply("[Lobby] Lobby host: /start, /rematch, /randomize, /swap, /shuffle, /host <player name or #slot>");
		caller.Reply("[Lobby] Spectating a match? Use /amber <hero> or /sapphire <hero> to join. Without a hero, you take over from someone who left.");
		caller.Reply("[Lobby] During a match: /ff to give up, if more than half of your team agrees.");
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
		if ((triggerSelectHero || _state.WarmupRunning) && _state.GetMember(player.Slot) is { IsAssigned: true }
			&& (player.GetHeroPawn() is not { IsValid: true } current || current.HeroID != hero))
			player.SelectHero(hero);
		if (_state.WarmupRunning && _state.GetMember(player.Slot) is { IsReady: true })
			_ui.CloseForSlot(player.Slot);
		else if (!_ui.IsLobbyOpen(player.Slot))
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
