using DeadworksManaged.Api;

/// <summary>The hero and team that a slot fights with in the warmup.</summary>
internal sealed record SavedFighter(uint Pawn, int Team);

/// <summary>
/// Lets everyone with a team and a hero fight while the others still choose. The engine really plays a
/// match with Normal rules, but its clock stands still and nothing on the map fights for a side.
/// The map reloads before the match, so nothing from here can reach it.
/// </summary>
internal sealed class Warmup(LobbyState state)
{
	private const string PurchaseAnywhere = "citadel_allow_purchasing_anywhere";
	private const float RespawnSeconds = 3;
	private const float RepairSeconds = 3;
	private const int Souls = 50_000;
	private const int RefillBelow = 10_000;

	private readonly Dictionary<int, SavedFighter> _fighters = [];
	private readonly Dictionary<int, float> _repairAt = [];
	private readonly HashSet<int> _watching = [];
	private bool _shopOpen;

	/// <summary>Starts with the first player who is ready. Until then the engine waits like without a warmup.</summary>
	public void TryBegin()
	{
		if (!state.WarmupMap || state.WarmupRunning || state.Pending != null || state.Phase != LobbyPhase.Lobby
			|| !GameRules.IsValid || GameRules.GameState != EGameState.PreGameWait
			|| !state.Members.Any(m => m.IsReady && Players.IsConnected(m.Slot)))
			return;
		state.WarmupRunning = true;
		GameRules.ChangeGameState(EGameState.GameInProgress);
	}

	public Dictionary<int, SavedFighter> Save() => new(_fighters);

	/// <summary>The engine started the round, or a hot reload continues one with the same fighters.</summary>
	public void Started(Dictionary<int, SavedFighter>? fighters = null)
	{
		Forget();
		foreach (var (slot, fighter) in fighters ?? [])
			_fighters[slot] = fighter;
		_shopOpen = true;
		EngineSettings.SetBool(PurchaseAnywhere, true);
		SoloTeams.RemoveObjectives();
		Console.WriteLine("[Warmup] Started");
	}

	/// <summary>Also safe when no warmup ran. The setting would otherwise survive the map change.</summary>
	public void Stop()
	{
		Forget();
		if (!_shopOpen)
			return;
		_shopOpen = false;
		EngineSettings.SetBool(PurchaseAnywhere, false);
	}

	private void Forget()
	{
		_fighters.Clear();
		_repairAt.Clear();
		_watching.Clear();
	}

	public void ForgetSlot(int slot)
	{
		_fighters.Remove(slot);
		_repairAt.Remove(slot);
		_watching.Remove(slot);
	}

	public void Poll()
	{
		if (!state.WarmupRunning || !GameRules.IsValid || GameRules.GameState != EGameState.GameInProgress)
			return;
		SoloTeams.RemoveObjectives();
		foreach (var member in state.Members.ToList())
		{
			if (!Players.IsConnected(member.Slot) || Players.FromSlot(member.Slot) is not { } controller)
				continue;
			if (member.Team == LobbyTeam.Spectator)
				Watch(controller);
			else if (member is { IsReady: true, Hero: { } hero })
				Fight(controller, member, hero);
			// Someone who gave up their team or hero. The game's hero picker needs the old hero for now.
			else if (_fighters.ContainsKey(member.Slot) && !member.HeroBeforePicker.HasValue)
				Watch(controller);
		}
	}

	private void Watch(CCitadelPlayerController controller)
	{
		if (!_watching.Add(controller.Slot))
			return;
		_fighters.Remove(controller.Slot);
		controller.ChangeTeam((int)LobbyTeam.Spectator, keepHero: false);
		controller.MakeObserver();
	}

	private void Fight(CCitadelPlayerController controller, LobbyMember member, Heroes hero)
	{
		_watching.Remove(member.Slot);
		int team = (int)member.Team;
		if (controller.GetHeroPawn() is not { IsValid: true } pawn || pawn.HeroID != hero
			|| pawn.TeamNum != team || controller.TeamNum != team)
		{
			// Choosing a hero takes a moment, so only repair what stays wrong.
			if (!_repairAt.TryGetValue(member.Slot, out float at))
				_repairAt[member.Slot] = GlobalVars.CurTime + 1;
			else if (GlobalVars.CurTime >= at)
			{
				_repairAt[member.Slot] = GlobalVars.CurTime + RepairSeconds;
				MatchStarter.ApplyHero(controller, member, hero, onlyRepair: true);
			}
			return;
		}
		_repairAt.Remove(member.Slot);
		if (!pawn.IsAlive)
		{
			if (pawn.Schema.m_flRespawnTime > GlobalVars.CurTime + RespawnSeconds)
				pawn.Schema.m_flRespawnTime = GlobalVars.CurTime + RespawnSeconds;
			return;
		}
		// A hero that the lobby created or moved to another team only fights and shops normally after a respawn.
		var fighter = new SavedFighter(pawn.EntityHandle, team);
		if (_fighters.GetValueOrDefault(member.Slot) != fighter)
		{
			_fighters[member.Slot] = fighter;
			pawn.ForceRespawn();
			return;
		}
		if (pawn.GetCurrency(ECurrencyType.EGold) < RefillBelow)
			Wallet.Set(pawn, Souls);
	}
}
