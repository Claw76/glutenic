using System.Numerics;
using DeadworksManaged.Api;
using DeadworksManaged.Api.Utils;
using DeadworksManaged.Game;

/// <summary>Plays one Battle Royale with four bots in the real plugin.</summary>
public sealed partial class Plugin
{
	private readonly List<int> _bots = [];
	private IEnumerator<double>? _script;
	private double _next;
	private int _swinger = -1;
	private Vector3 _aim;
	private InputButton _button = InputButton.Weapon1;
	private uint _shooter, _target;
	private int _hits, _selfHits;

	private static void Log(string message) => Console.WriteLine($"[RoyaleProbe] {message}");

	private static void Require(bool condition, string message)
	{
		if (!condition)
			throw new InvalidOperationException(message);
	}

	/// <summary>Seats all bots. One bot alone cannot start.</summary>
	[Command("probe_seat", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeSeat(Caller caller)
	{
		_bots.AddRange(_lobby.State.Members.Select(m => m.Slot).Order());
		bool? refused = null;
		foreach (int slot in _bots)
		{
			_lobby.State.TryJoinTeam(slot, LobbyTeam.Amber, -1, out _);
			_lobby.State.TrySelectHero(slot, Heroes.Haze, out _);
			refused ??= !_lobby.State.CanStartMatch(out string reason) && reason.Contains("two players");
		}
		foreach (int slot in _bots.Skip(2))
			_lobby.State.TryJoinTeam(slot, LobbyTeam.Sapphire, -1, out _);
		caller.Reply($"[RoyaleProbe] seated={_bots.Count} mode={_lobby.State.Settings.Name} alone refused={refused} ready={_lobby.State.CanStartMatch(out _)}");
	}

	[Command("probe_run", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeRun(Caller caller)
	{
		_script = Script().GetEnumerator();
		IHandle? poll = null;
		poll = Timer.Every(100.Milliseconds(), () =>
		{
			if (GlobalVars.CurTime < _next)
				return;
			try
			{
				if (_script.MoveNext())
					_next = GlobalVars.CurTime + _script.Current;
				else
					poll!.Cancel();
			}
			catch (Exception ex)
			{
				poll!.Cancel();
				Log($"FAIL {ex.Message}");
			}
		});
	}

	private BattleRoyaleState State => _match!.BattleRoyale?.State ?? throw new InvalidOperationException("Battle Royale is not running");

	private CCitadelPlayerPawn Pawn(int bot) => Players.FromSlot(_bots[bot])?.GetHeroPawn() is { IsValid: true } pawn
		? pawn : throw new InvalidOperationException($"bot {bot} has no pawn");

	private static bool Riding(CCitadelPlayerPawn pawn) => !pawn.IsOnGround
		|| pawn.ModifierProp?.Modifiers.Any(m => m.IsValid && m.SubclassVData?.Name.Contains("riding_zipline") == true) == true;

	private bool Out(int bot) => State.IsEliminated(BattleRoyalePolicy.PlayerKey(Players.FromSlot(_bots[bot])!.PlayerSteamId, _bots[bot]));

	private IEnumerable<double> Script()
	{
		for (int i = 0; i < 100 && _match!.BattleRoyale?.State.Started != true; i++)
			yield return 0.1;
		Bots.SetAiEnabled(false);
		yield return 1;
		Require(State.Entrants.Count == 4 && State.AliveCount == 4, $"started with {State.AliveCount}/{State.Entrants.Count} alive");
		Log("CASE started=ok");

		var teams = Enumerable.Range(0, 4).Select(bot => (int)Pawn(bot).TeamNum).ToList();
		Require(teams.Distinct().Count() == 4 && teams.All(t => t >= SoloTeams.First)
			&& Enumerable.Range(0, 4).All(bot => Players.FromSlot(_bots[bot])!.TeamNum == teams[bot]), $"teams {string.Join(',', teams)}");
		Log($"CASE solo_teams={string.Join(',', teams)}");

		// Level ground with room to swing.
		var spot = new Vector3(-73, -408, -96);
		// Real heavy melee swings. A Tough Crate that this test adds only appears early in the match.
		// The match starts on ziplines. A teleport during the ride can leave the bot stuck in it.
		for (int i = 0; i < 120 && Riding(Pawn(0)); i++)
			yield return 0.5;
		Require(!Riding(Pawn(0)), "the zipline ride did not end");
		foreach (string name in ItemSlots.Owned(Pawn(0)))
			Pawn(0).RemoveItem(name);
		int before = 0;
		foreach (bool tough in new[] { false, true })
		{
			Pawn(0).TeleportWithView(spot, Vector3.Zero);
			var keys = new Keys.CCitadel_BreakableProp { origin = spot + new Vector3(70, 0, 0) };
			static void Now(Schema.CCitadel_BreakableProp prop) => prop.m_flOverrideInitialSpawnTime = 0.1f;
			var crate = (tough ? Spawn.citadel_breakable_prop_tough_crate(keys, Now) : Spawn.citadel_breakable_prop_wooden_crate(keys, Now))!.Entity!;
			yield return 1;
			Require(Vector3.Distance(spot, Pawn(0).Position) < 10, $"the bot is at {Pawn(0).Position}");
			Require(crate.LifeState == LifeState.Alive, "the crate did not appear");
			_aim = crate.Position + new Vector3(0, 0, 30);
			_swinger = _bots[0];
			for (int i = 0; i < 40 && crate.LifeState == LifeState.Alive; i++)
				yield return 0.1;
			_swinger = -1;
			Require(crate.IsValid && crate.LifeState != LifeState.Alive, $"melee did not break the crate, bot {Pawn(0).Position} started at {spot}");
			yield return 0.6;
			var items = ItemSlots.Owned(Pawn(0));
			Require(items.Count - before == (tough ? 1 : 0), $"tough={tough} gave {items.Count - before} items");
			before = items.Count;
			Log(tough ? $"CASE tough_crate_item={string.Join(',', items)}" : "CASE wooden_crate=no item");
			crate.Remove();
			yield return 0.5;
		}

		// Bots 0 and 1 share a lobby side, bots 0 and 2 do not.
		for (int i = 0; i < 120 && Enumerable.Range(0, 4).Any(bot => Riding(Pawn(bot))); i++)
			yield return 0.5;
		var spawned = Enumerable.Range(0, 4).Select(bot => Pawn(bot).Position).ToList();
		Require(Vector3.Distance(spawned[0], spawned[2]) > 5000, $"spawned at {spawned[0]} and {spawned[2]}");
		for (int bot = 0; bot < 4; bot++)
			Pawn(bot).TeleportWithView(spot + new Vector3(-400 - 100 * bot, 0, 0), Vector3.Zero);
		yield return 1;
		for (int bot = 0; bot < 4; bot++)
			((CCitadelBaseAbility)Pawn(bot).GetAbilityBySlot(EAbilitySlot.Signature1)!).UpgradeBits = 1;
		foreach (var (from, to) in new[] { (0, 1), (1, 0), (0, 2), (3, 0) })
			// The dagger puts the target to sleep. An awake bot can parry the melee attack.
			foreach (var (attack, button, distance, needed) in new[]
				{ ("gun", InputButton.Attack, 150, 5), ("dagger", InputButton.Ability1, 150, 1), ("melee", InputButton.Weapon1, 60, 1) })
			{
				for (int bot = 0; bot < 4; bot++)
					Pawn(bot).TeleportWithView(spot + new Vector3(bot == from ? 0 : bot == to ? distance : -400 - 100 * bot, 0, 0), Vector3.Zero);
				yield return 0.4;
				var weapon = Pawn(from).GetAbilityBySlot(EAbilitySlot.WeaponPrimary)!.AsSchema<Schema.CCitadel_Ability_PrimaryWeapon>();
				(weapon.m_iClip, weapon.m_bInReload) = (25, false);
				((CCitadelBaseAbility)Pawn(from).GetAbilityBySlot(EAbilitySlot.Signature1)!).ResetCooldown();
				Pawn(to).Health = Pawn(to).MaxHealth;
				_aim = Pawn(to).Position + new Vector3(0, 0, 45);
				(_hits, _selfHits, _shooter, _target, _button) = (0, 0, Pawn(from).EntityHandle, Pawn(to).EntityHandle, button);
				_swinger = _bots[from];
				yield return 0.8;
				_swinger = -1;
				yield return 0.4;
				string result = $"{from}->{to} {attack} hits={_hits} self={_selfHits} damage={Pawn(to).MaxHealth - Pawn(to).Health}";
				Log($"MEASURE {result}");
				Require(_hits >= needed && _selfHits == 0 && Pawn(to).Health < Pawn(to).MaxHealth, result);
			}
		for (int bot = 0; bot < 4; bot++)
			Pawn(bot).Health = Pawn(bot).MaxHealth;
		(_shooter, _target, _button) = (0, 0, InputButton.Weapon1);
		Require(State.AliveCount == 4, "someone died during the damage test");
		Log("CASE everyone_hurts_everyone=ok");

		// The base shops are below their zones, so they stay out of this.
		int visited = 0;
		foreach (var shop in Entities.ByDesignerName("trigger_item_shop").Where(e => MathF.Abs(e.Position.Y) < 5000).ToList())
		{
			Pawn(0).TeleportWithView(shop.Position, Vector3.Zero);
			yield return 0.6;
			Require(Pawn(0).Schema.m_bInItemShopZone, $"the shop at {shop.Position} is closed");
			Pawn(0).TeleportWithView(spot, Vector3.Zero);
			yield return 0.6;
			Require(!Pawn(0).Schema.m_bInItemShopZone, $"still in the shop at {shop.Position}");
			visited++;
		}
		Require(visited >= 6, $"{visited} shops");
		Log($"CASE shops_open={visited}");

		// Long enough for a trooper wave and for objectives that respawn.
		for (int i = 0; i < 20; i++)
			yield return 1;
		var npcs = Entities.All.Where(e => e.IsValid && e.DesignerName.StartsWith("npc_")).GroupBy(e => e.DesignerName).ToDictionary(g => g.Key, g => g.Count());
		Log($"MEASURE npcs {string.Join(", ", npcs.Select(n => $"{n.Value} {n.Key}"))}");
		Require(!npcs.Keys.Any(BattleRoyalePolicy.IsObjective) && GameRules.GameState == EGameState.GameInProgress, "objectives are left");
		Log("CASE no_objectives=ok");

		Pawn(1).Kill(respawnImmediately: false);
		yield return 1;
		Require(Out(1) && State.AliveCount == 3 && !State.Finished, $"{State.AliveCount} alive after one death");
		Log("CASE eliminated=ok");

		// What a hot reload does with this state.
		var saved = HotReload.Decode(HotReload.Encode(new SavedSession { Match = _match!.Save() })).Match;
		_match.Dispose();
		_match = new MatchRuntime(_lobby.State, _options, saved);
		Require(Out(1) && State.AliveCount == 3, "the elimination was lost");
		Pawn(1).ForceRespawn();
		for (int i = 0; i < 120; i++)
			yield return 0.1;
		Require(!Pawn(1).IsAlive && Out(1) && State.AliveCount == 3, "an eliminated player came back");
		Log("CASE restored_and_stays_out=ok");

		Pawn(0).Kill(respawnImmediately: false);
		Pawn(2).Kill(respawnImmediately: false);
		yield return 2;
		Require(State.Winner?.Team == teams[3] && GameRules.WinningTeam == 2 && GameRules.GameState == EGameState.PostGame
			&& Enumerable.Range(0, 4).All(bot => Players.FromSlot(_bots[bot])!.TeamNum == (bot == 3 ? 2 : 3)),
			$"winner={State.Winner?.Team} engine={GameRules.WinningTeam} state={GameRules.GameState}");
		Log("CASE last_survivor_wins=ok");
		Require(GameRules.GameMode == DeadworksManaged.Api.ECitadelGameMode.Normal
			&& ConVar.Find("citadel_gamemode_streetbrawl_enabled") is { IsValid: true } unsafeMode && !unsafeMode.GetBool(), "unsafe rules");
		Log("CASE safe=ok");
		Log("=== DONE ===");
	}

	public override void OnProcessUsercmds(ProcessUsercmdsEvent args)
	{
		if (_swinger < 0 || args.PlayerSlot != _swinger || Players.FromSlot(_swinger)?.GetHeroPawn() is not { IsValid: true } pawn)
			return;
		foreach (var usercmd in args.Usercmds)
			Bots.SetMoveInput(usercmd, pawn, pawn.Position, _aim, false);
	}

	// Holding melee charges a heavy attack.
	public override void OnAbilityAttempt(AbilityAttemptEvent args)
	{
		if (_swinger >= 0 && args.PlayerSlot == _swinger)
			args.ForcedButtons |= _button;
	}

	public override HookResult OnTakeDamage(TakeDamageEvent args)
	{
		if (_shooter != 0 && args.Info.Attacker?.EntityHandle == _shooter)
		{
			_hits += args.Entity.EntityHandle == _target ? 1 : 0;
			_selfHits += args.Entity.EntityHandle == _shooter ? 1 : 0;
		}
		return HookResult.Continue;
	}
}
