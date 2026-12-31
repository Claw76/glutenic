using System.Numerics;
using DeadworksManaged.Api;

/// <summary>Runs Free For All from the start of one match until the map changes.</summary>
internal sealed class FreeForAllRuntime
{
	private const string Tag = "[FreeForAll]";
	private const float ObjectiveCheckSeconds = 1;

	private readonly LobbyState _lobby;
	private readonly FreeForAllSettings _settings;
	private readonly FreeForAllState _state;
	/// <summary>Slots whose hero had the first respawn that <see cref="JoinPlayers"/> needs.</summary>
	private readonly HashSet<int> _prepared = [];
	private readonly HashSet<int> _dead = [];
	private float _nextObjectiveCheck;
	private bool _started;
	private bool _outcomeApplied;
	private bool _reportedError;

	public FreeForAllState State => _state;

	public FreeForAllRuntime(LobbyState lobby, FreeForAllSettings settings, SavedFreeForAll? saved = null)
	{
		(_lobby, _settings, _state) = (lobby, settings, new FreeForAllState(settings.KillLimit));
		if (saved == null)
			return;
		_state.Restore(saved.Players);
		_outcomeApplied = saved.OutcomeApplied;
		_started = saved.Players.Count > 0;
	}

	public SavedFreeForAll Save() => new() { Players = [.. _state.Players], OutcomeApplied = _outcomeApplied };

	public void Tick()
	{
		if (_outcomeApplied || !GameRules.IsValid || GameRules.GameState != EGameState.GameInProgress)
			return;
		try
		{
			if (GlobalVars.CurTime >= _nextObjectiveCheck)
			{
				_nextObjectiveCheck = GlobalVars.CurTime + ObjectiveCheckSeconds;
				SoloTeams.RemoveObjectives();
			}
			if (!_started)
			{
				_started = true;
				SoloTeams.OpenShops();
				Console.WriteLine($"{Tag} Started: {FreeForAllPolicy.Goal(_settings)}");
				Chat.PrintToChatAll($"{Tag} {FreeForAllPolicy.Rules(_settings)}");
			}
			JoinPlayers();
			MoveRespawned();
			// Not in the death event, because this changes the teams of everyone.
			if (_state.Winner is { } winner)
				ApplyOutcome(winner);
		}
		catch (Exception ex)
		{
			// This can fail every tick, so report it once.
			if (!_reportedError)
				Console.WriteLine($"{Tag} Error: {ex.GetType().Name}: {ex.Message}");
			_reportedError = true;
		}
	}

	public void OnModifierEvent(ModifierEvent evt) => SoloTeams.IgnoreShooter(evt);

	public void ForgetSlot(int slot)
	{
		_prepared.Remove(slot);
		_dead.Remove(slot);
	}

	/// <summary>
	/// Gives everyone who plays a team of their own, including late joiners. A hero that the lobby created
	/// must respawn once first (see <see cref="BattleRoyaleRuntime"/>), and that needs the lobby side.
	/// </summary>
	private void JoinPlayers()
	{
		// A late joiner's hero is checked against the lobby side first.
		var players = _lobby.GetAssignedMembers().Where(m => !m.JoinPending && Players.IsConnected(m.Slot)).ToList();
		// Also those who can still return, because their hero keeps its team.
		var present = _lobby.GetTeamSlots(LobbyTeam.Amber).Concat(_lobby.GetTeamSlots(LobbyTeam.Sapphire)).OfType<LobbyMember>()
			.Select(m => SoloTeams.PlayerKey(m.SteamId, m.Slot)).ToHashSet();
		foreach (var member in players)
		{
			if (Players.FromSlot(member.Slot) is not { IsValid: true } controller || controller.GetHeroPawn() is not { IsValid: true } pawn)
				continue;
			if (pawn.TeamNum < SoloTeams.First && _prepared.Add(member.Slot))
			{
				pawn.ForceRespawn();
				continue;
			}
			SoloTeams.Apply(controller, _state.Join(SoloTeams.PlayerKey(member.SteamId, member.Slot), member.Name, present).Team);
		}
	}

	private void MoveRespawned()
	{
		foreach (var controller in Players.GetAll())
		{
			if (controller.GetHeroPawn() is not { IsValid: true } pawn || pawn.TeamNum < SoloTeams.First)
				continue;
			if (!pawn.IsAlive)
				_dead.Add(controller.Slot);
			else if (_dead.Remove(controller.Slot))
				MoveToShop(controller, pawn);
		}
	}

	private static void MoveToShop(CCitadelPlayerController controller, CCitadelPlayerPawn pawn)
	{
		var shops = SoloTeams.StreetShops();
		if (shops.Count == 0)
			return;
		var enemies = Players.GetAll().Where(c => c.Slot != controller.Slot).Select(c => c.GetHeroPawn())
			.Where(p => p is { IsValid: true, IsAlive: true }).Select(p => p!.Position).ToList();
		pawn.TeleportWithView(shops[FreeForAllPolicy.SafestSpot(shops, enemies)], Vector3.Zero);
	}

	public void OnPlayerDeath(GameEvent evt)
	{
		if (evt.GetBool("abort", false)
			|| evt.GetPlayerController("attacker") is not { IsValid: true } attacker
			|| evt.GetPlayerController("userid") is not { IsValid: true } victim
			|| _state.RecordKill(Key(attacker), Key(victim)) is not { } scorer)
			return;
		Console.WriteLine($"{Tag} slot={attacker.Slot} killed slot={victim.Slot} score={scorer.Score}/{_state.KillLimit}");
		Chat.PrintToChatAll($"{Tag} {attacker.PlayerName} killed {victim.PlayerName}: {scorer.Score}/{_state.KillLimit}");
	}

	private void ApplyOutcome(FreeForAllPlayer winner)
	{
		_outcomeApplied = true;
		Chat.PrintToChatAll($"{Tag} {winner.Name} wins with {winner.Score} kill{(winner.Score == 1 ? "" : "s")}!");
		Console.WriteLine($"{Tag} Winner {winner.Name}");
		SoloTeams.EndMatch(Players.GetAll().Where(c => _state.Find(Key(c)) != null), c => Key(c) == winner.Key);
	}

	public void ReplyScores(Caller caller)
	{
		caller.Reply($"{Tag} {FreeForAllPolicy.Goal(_settings)} wins.");
		foreach (var player in _state.Leaderboard)
			caller.Reply($"{Tag} {player.Name}: {player.Score}");
	}

	private static ulong Key(CBasePlayerController player) => SoloTeams.PlayerKey(player.PlayerSteamId, player.Slot);
}
