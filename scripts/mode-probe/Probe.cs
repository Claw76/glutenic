using DeadworksManaged.Api;

public sealed class Probe : DeadworksPluginBase
{
	public override string Name => "Offline mode switch probe";
	private readonly MatchTarget[] _sequence = [MatchTarget.Brawl, MatchTarget.Midtown, MatchTarget.Brawl];
	private int _step;
	private int _pollCount;
	private bool _selected;
	private LobbyPhase _phase;
	private IHandle? _poll;
	private readonly HashSet<uint> _beforeStart = [];
	private readonly FirstWaveTiming _firstWave = new();
	private float? _baseline;

	public override void OnLoad(bool isReload) =>
		_poll = Timer.Every(LobbyLifecycle.PollIntervalMs.Milliseconds(), PollLobby);

	public override void OnUnload() => _poll?.Cancel();

	public override bool OnGameStateChanging(EGameState currentState, EGameState newState)
	{
		if (_step < _sequence.Length && newState == EGameState.WaitingForPlayersToJoin)
		{
			MatchEngine.Initialize(_sequence[_step]);
			_selected = true;
			_phase = LobbyPhase.Lobby;
			ConVar.Find("citadel_trooper_spawn_enabled")!.SetBool(false);
			_baseline ??= InitialDelay;
			_firstWave.SetImmediate(_sequence[_step].Rules == MatchRules.Normal);
			_pollCount = 0;
			GameRules.SetWaitingForPlayersRoster(0, 0);
		}
		return LobbyLifecycle.ShouldAllowGameStateChange(_phase, currentState, newState);
	}

	private void PollLobby()
	{
		if (!_selected || _phase != LobbyPhase.Lobby || Server.IsChangingLevel || !GameRules.IsValid)
			return;
		if (GameRules.GameState != EGameState.PreGameWait)
			return;
		GameRules.SetGameStartTime(GlobalVars.CurTime);
		if (++_pollCount < 2)
			return;
		if (!CheckState(EGameState.PreGameWait))
			return;
		MatchEngine.SetChristmasBroker(_step == 2);
		_phase = LobbyPhase.Starting;
		if (LobbyLifecycle.ShouldUseMatchIntroStart(_sequence[_step]))
		{
			GameRules.MatchStartOnAnyMap = true;
			ConVar.Find("citadel_match_intro_force_enabled")!.SetInt(1);
			GameRules.ChangeGameState(EGameState.MatchIntro);
			return;
		}
		GameRules.ChangeGameState(EGameState.GameInProgress);
	}

	public override void OnGameStateChanged(EGameState newState)
	{
		if (!_selected)
			return;
		if (newState == EGameState.PreGameWait && _phase == LobbyPhase.Starting)
		{
			GameRules.SetGameStartTime(GlobalVars.CurTime);
			GameRules.SetGameStateEndTime(GlobalVars.CurTime + LobbyLifecycle.MatchStartCountdownSeconds);
			Console.WriteLine($"[ModeProbe] {_step} countdown");
			return;
		}
		if (newState != EGameState.GameInProgress)
			return;
		if (_phase != LobbyPhase.Starting)
		{
			Console.WriteLine("[ModeProbe] FAIL unexpected start confirmation");
			return;
		}
		if (MatchEngine.ChristmasBrokerEnabled != (_step == 2))
		{
			Console.WriteLine("[ModeProbe] FAIL Christmas Broker state");
			return;
		}
		Console.WriteLine($"[ModeProbe] {_step} broker {MatchEngine.ChristmasBrokerEnabled}");
		_phase = LobbyPhase.InMatch;
		ConVar.Find("citadel_match_intro_force_enabled")!.SetInt(0);
		_beforeStart.Clear();
		_beforeStart.UnionWith(Entities.ByDesignerName("npc_trooper").Where(t => t.IsValid).Select(t => t.EntityHandle));
		GameRules.SetGameStartTime(GlobalVars.CurTime);
		ConVar.Find("citadel_trooper_spawn_enabled")!.SetBool(true);
		Console.WriteLine($"[ModeProbe] {_step} start confirmed");
		if (_sequence[_step].Rules == MatchRules.Normal)
			Timer.Once(1.Seconds(), CheckFirstWave).CancelOnMapChange();
		Timer.Once(LobbyLifecycle.AutoReturnDelaySeconds.Seconds(), FinishStep).CancelOnMapChange();
	}

	private static float InitialDelay => ConVar.Find("citadel_trooper_spawn_initial")!.GetFloat();

	private void CheckFirstWave()
	{
		var teams = Entities.ByDesignerName("npc_trooper")
			.Where(t => t.IsValid && !_beforeStart.Contains(t.EntityHandle))
			.Select(t => (int)t.TeamNum).ToHashSet();
		Console.WriteLine(teams.Contains(2) && teams.Contains(3) && InitialDelay == 0f
			? $"[ModeProbe] {_step} first wave both teams"
			: $"[ModeProbe] FAIL first wave: teams={string.Join(',', teams)} initial={InitialDelay} stock={_baseline}");
	}

	private bool CheckState(EGameState expected)
	{
		var target = _sequence[_step];
		if (target.Rules == MatchRules.StreetBrawl && InitialDelay != _baseline)
		{
			Console.WriteLine("[ModeProbe] FAIL leaked first wave setting");
			return false;
		}
		var unsafeMode = ConVar.Find("citadel_gamemode_streetbrawl_enabled");
		if (GameRules.GameState != expected || target.RequiresReload(Server.MapName, MatchEngine.CurrentRules)
			|| unsafeMode is not { IsValid: true } || unsafeMode.GetBool())
		{
			_selected = false;
			Console.WriteLine($"[ModeProbe] FAIL map={Server.MapName} rules={GameRules.GameMode} state={GameRules.GameState}");
			return false;
		}
		Console.WriteLine($"[ModeProbe] {_step} {Server.MapName} {GameRules.GameMode} {GameRules.GameState} safe");
		return true;
	}

	private void FinishStep()
	{
		if (!GameRules.IsValid || Server.IsChangingLevel || !CheckState(EGameState.GameInProgress))
			return;
		_selected = false;
		if (++_step == _sequence.Length)
			Console.WriteLine("[ModeProbe] === DONE ===");
		else
		{
			// A pending return from the previous map must never fire on the next one.
			Timer.Once(3.Seconds(), () => Console.WriteLine("[ModeProbe] FAIL stale timer")).CancelOnMapChange();
			Server.ChangeLevel(_sequence[_step].Map);
		}
	}
}
