using DeadworksManaged.Api;

[DeclarePermission(LobbyController.LootboxConfigPermission, Description = "Configure Lootboxes mode, item pool and box layout in the pre-match lobby.")]
[DeclarePermission(LobbyController.MatchControlPermission, Description = "Start and end matches and rearrange teams. Without a connected admin, the lobby host can do this too.")]
public sealed partial class Plugin : DeadworksPluginBase
{
	public override string Name => "Glutenic Custom Matches";

	private readonly ServerOptions _options = ServerOptions.Read(Environment.GetEnvironmentVariable);
	private readonly LobbyController _lobby;
	private MatchRuntime? _match;
	private JoinService? _join;

	public Plugin()
	{
		_lobby = new LobbyController(_options);
		_lobby.OwnerChanged += (from, to) => _match?.MoveOwner(from, to);
	}

	public override void OnLoad(bool isReload)
	{
		LootboxItems.Load();
		try
		{
			Start(isReload, isReload ? HotReload.Load() : null);
		}
		catch
		{
			// Deadworks drops a plugin that fails to load. Keep the snapshot, so
			// putting the previous DLL back continues the match.
			Stop();
			throw;
		}
		HotReload.Clear();
		_join = JoinService.TryStart(_options.Tunnel, () => _lobby.State.MapsInUse);
		if (isReload)
			_join?.RefreshInfo();
		Console.WriteLine($"[Glutenic] {(isReload ? "Reloaded" : "Loaded")} {Name}");
	}

	private void Start(bool isReload, SavedSession? saved)
	{
		_lobby.OnLoad(isReload, Timer, saved);
		_match = new MatchRuntime(_lobby.State, _options, saved?.Match);
		if (saved == null)
			return;
		_match.Resume(saved.Match, Timer);
		// Only possible when an earlier load failed and the match ran without a plugin.
		if (GameRules.IsValid && GameRules.GameState != saved.GameState)
			OnGameStateChanged(GameRules.GameState);
		Console.WriteLine($"[Reload] Restored {_lobby.State.Settings.Name} phase={_lobby.Phase} players={_lobby.State.Members.Count}");
	}

	public override void OnUnload()
	{
		try
		{
			var session = new SavedSession { Match = _match?.Save() ?? new() };
			_lobby.Save(session);
			HotReload.Save(session);
		}
		catch (Exception ex)
		{
			HotReload.Clear();
			Console.WriteLine($"[Reload] Save failed: {ex.GetType().Name}: {ex.Message}");
		}
		Stop();
		Console.WriteLine($"[Glutenic] Unloaded {Name}");
	}

	private void Stop()
	{
		_join?.Dispose();
		_join = null;
		_lobby.OnUnload();
		_match?.Dispose();
		_match = null;
	}

	public override void OnStartupServer()
	{
		_lobby.OnStartupServer();
		// The last frames before an empty server hibernates may not refresh this again.
		_join?.RefreshInfo();
		_match?.Dispose();
		_match = new MatchRuntime(_lobby.State, _options);
	}

	public override bool OnGameStateChanging(EGameState currentState, EGameState newState)
	{
		if (newState == EGameState.WaitingForPlayersToJoin)
			_match?.InitializeRules();
		return _lobby.OnGameStateChanging(currentState, newState);
	}

	public override void OnModifierEvent(ModifierEvent evt) => _match?.OnModifierEvent(evt);

	public override void OnPawnHeroInitialized(CCitadelPlayerPawn pawn) => _match?.OnPawnHeroInitialized(pawn);

	public override void OnGameFrame(bool simulating, bool firstTick, bool lastTick)
	{
		if (!simulating)
			return;

		_join?.RefreshIfDue();
		if (!Server.IsChangingLevel)
			_match?.Tick();
	}
}
