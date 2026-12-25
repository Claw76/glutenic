using DeadworksManaged.Api;
using DeadworksManaged.Api.Utils;
using DeadworksManaged.Game;

/// <summary>Runs Battle Royale from the start of one match until the map changes.</summary>
internal sealed class BattleRoyaleRuntime
{
	private const string Tag = "[BattleRoyale]";
	private const float StartGraceSeconds = 5;
	private const float CrateCheckSeconds = 0.25f;
	private const float ObjectiveCheckSeconds = 1;
	private const float NoRespawnSeconds = 86400;

	private readonly LobbyState _lobby;
	private readonly BattleRoyaleState _state = new();
	private readonly HashSet<uint> _intactCrates = [];
	private float _nextCrateCheck;
	private float _nextObjectiveCheck;
	private float _startDeadline = GlobalVars.CurTime + StartGraceSeconds;
	private bool _respawned;
	private bool _outcomeApplied;
	private bool _reportedError;

	public BattleRoyaleState State => _state;

	public BattleRoyaleRuntime(LobbyState lobby, SavedBattleRoyale? saved = null)
	{
		_lobby = lobby;
		if (saved == null)
			return;
		_state.Start(saved.Entrants);
		_outcomeApplied = saved.OutcomeApplied;
		_intactCrates.UnionWith(saved.IntactCrates);
	}

	public SavedBattleRoyale Save() => new()
	{
		Entrants = [.. _state.Entrants],
		OutcomeApplied = _outcomeApplied,
		IntactCrates = [.. _intactCrates],
	};

	public void Tick()
	{
		if (!GameRules.IsValid || GameRules.GameState != EGameState.GameInProgress)
			return;
		try
		{
			RemoveObjectives();
			if (!_state.Started && !TryStart())
				return;
			if (!_outcomeApplied)
				ApplyTeams();
			CheckCrates();
			CheckSurvivors();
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

	private void ApplyTeams()
	{
		foreach (var controller in Players.GetAll())
			if (_state.Find(BattleRoyalePolicy.PlayerKey(controller.PlayerSteamId, controller.Slot)) is { } entrant)
				SoloTeams.Apply(controller, entrant.Team);
	}

	/// <summary>
	/// Everything that fights for a side: it would attack everyone, and a destroyed Patron would end the match.
	/// Some appear later, so this repeats.
	/// </summary>
	private void RemoveObjectives()
	{
		if (GlobalVars.CurTime < _nextObjectiveCheck)
			return;
		_nextObjectiveCheck = GlobalVars.CurTime + ObjectiveCheckSeconds;
		var removed = Entities.All.Where(e => e.IsValid && BattleRoyalePolicy.IsObjective(e.DesignerName)).ToList();
		foreach (var entity in removed)
			entity.Remove();
		if (removed.Count > 0)
			Console.WriteLine($"{Tag} Removed " + string.Join(", ", removed.GroupBy(e => e.DesignerName).Select(g => $"{g.Count()} {g.Key}")));
	}

	private void CheckSurvivors()
	{
		var present = new HashSet<ulong>();
		foreach (var controller in Players.GetAll())
		{
			ulong key = BattleRoyalePolicy.PlayerKey(controller.PlayerSteamId, controller.Slot);
			var pawn = controller.GetHeroPawn() is { IsValid: true } valid ? valid : null;
			if (_state.IsEliminated(key))
				KeepDead(pawn);
			// A hero swap leaves a connected player without a pawn for a moment.
			else if (pawn == null || pawn.IsAlive)
				present.Add(key);
		}
		foreach (var entrant in _state.Observe(present))
		{
			Chat.PrintToChatAll($"{Tag} {entrant.Name} was eliminated. {_state.AliveCount} left.");
			Console.WriteLine($"{Tag} Eliminated {entrant.Name}, {_state.AliveCount} left");
		}
		if (_state.Finished && !_outcomeApplied)
			ApplyOutcome();
	}

	/// <summary>Waits a moment for every hero to spawn, so that nobody is eliminated by a slow start.</summary>
	private bool TryStart()
	{
		var members = _lobby.GetAssignedMembers();
		bool allAlive = members.All(m => Players.IsConnected(m.Slot)
			&& Players.FromSlot(m.Slot)?.GetHeroPawn() is { IsValid: true, IsAlive: true });
		if (!allAlive && GlobalVars.CurTime < _startDeadline)
			return false;
		if (!_respawned)
		{
			RespawnAll(members);
			return false;
		}
		if (!_state.Start(members.Select((m, i) => new BattleRoyaleEntrant(
			BattleRoyalePolicy.PlayerKey(m.SteamId, m.Slot), SoloTeams.For(i), m.Name))))
			return false;
		SoloTeams.OpenShops();
		Console.WriteLine($"{Tag} Started with {_state.Entrants.Count} players, all alive={allAlive}");
		Chat.PrintToChatAll($"{Tag} {BattleRoyalePolicy.Rules}");
		return true;
	}

	/// <summary>
	/// A hero that the lobby created cannot be hit by melee attacks and does not notice shops until it
	/// respawns once. Nobody respawns later in this mode. This needs the lobby side, so it comes before the teams.
	/// </summary>
	private void RespawnAll(IEnumerable<LobbyMember> members)
	{
		_respawned = true;
		_startDeadline = GlobalVars.CurTime + StartGraceSeconds;
		foreach (var member in members)
			if (Players.IsConnected(member.Slot) && Players.FromSlot(member.Slot)?.GetHeroPawn() is { IsValid: true } pawn)
				pawn.ForceRespawn();
	}

	private static void KeepDead(CCitadelPlayerPawn? pawn)
	{
		if (pawn == null)
			return;
		pawn.Schema.m_flRespawnTime = GlobalVars.CurTime + NoRespawnSeconds;
		if (pawn.IsAlive)
			pawn.Kill(respawnImmediately: false);
	}

	/// <summary>
	/// The end screen only knows the two sides. The winner takes one and everyone else the other.
	/// </summary>
	private void ApplyOutcome()
	{
		_outcomeApplied = true;
		if (_state.Winner is { } winner)
		{
			Chat.PrintToChatAll($"{Tag} {winner.Name} is the last survivor and wins!");
			Console.WriteLine($"{Tag} Winner {winner.Name}");
			foreach (var controller in Players.GetAll())
				if (_state.Find(BattleRoyalePolicy.PlayerKey(controller.PlayerSteamId, controller.Slot)) is { } entrant)
					SoloTeams.Apply(controller, (int)(entrant.Key == winner.Key ? LobbyTeam.Amber : LobbyTeam.Sapphire));
			GameRules.WinningTeam = (int)LobbyTeam.Amber;
			return;
		}
		Chat.PrintToChatAll($"{Tag} Nobody survived. The match is a draw.");
		Console.WriteLine($"{Tag} Draw");
		GameRules.ChangeGameState(EGameState.PostGame);
	}

	/// <summary>
	/// A broken crate stays in the map as a dead entity and comes back minutes later. The engine sends
	/// no damage or removal event for it, but it records who broke it.
	/// </summary>
	private void CheckCrates()
	{
		if (GlobalVars.CurTime < _nextCrateCheck)
			return;
		_nextCrateCheck = GlobalVars.CurTime + CrateCheckSeconds;
		foreach (var crate in GameEntities.OfType<Schema.CCitadel_BreakableProp>())
		{
			if (crate.Entity is not { IsValid: true } entity)
				continue;
			if (entity.LifeState == LifeState.Alive)
			{
				if (BattleRoyalePolicy.IsToughCrate(entity.SubclassVData?.Name))
					_intactCrates.Add(entity.EntityHandle);
			}
			else if (_intactCrates.Remove(entity.EntityHandle)
				&& crate.m_hBreaker?.Entity is { IsValid: true, Controller: { } controller } breaker && Players.IsConnected(controller.Slot))
				GrantItem(controller, breaker);
		}
	}

	private static void GrantItem(CCitadelPlayerController controller, CCitadelPlayerPawn pawn)
	{
		if (!BattleRoyalePolicy.TryPickItem(pawn.HeroID, ItemSlots.Owned(pawn), ItemSlots.Total(pawn), Random.Shared,
			out var item, out string reason))
		{
			Chat.PrintToChat(controller, $"{Tag} No item from this crate: {reason}");
			return;
		}
		bool added = pawn.AddItem(item.Name, enhanced: false, corrupted: false) is { IsValid: true, IsItem: true };
		Console.WriteLine($"{Tag} Crate item {item.Name} slot={controller.Slot} added={added}");
		if (added)
			Chat.PrintToChatAll($"{Tag} {controller.PlayerName} broke a Tough Crate and found {item.DisplayName}!");
		else
			Chat.PrintToChat(controller, $"{Tag} The server could not give you {item.DisplayName}.");
	}
}
