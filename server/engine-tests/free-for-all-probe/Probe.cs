using System.Numerics;
using DeadworksManaged.Api;
using DeadworksManaged.Api.Utils;
using DeadworksManaged.Game;

/// <summary>Plays one Free For All with bots in the real plugin.</summary>
public sealed partial class Plugin
{
	private readonly List<int> _bots = [];
	private double _next;
	private int _attacker = -1;
	private Vector3 _aim;
	private InputButton _button;
	private uint _shooter, _target;
	private int _hits, _selfHits;

	private static void Log(string message) => Console.WriteLine($"[FfaProbe] {message}");

	private static void Require(bool condition, string message)
	{
		if (!condition)
			throw new InvalidOperationException(message);
	}

	/// <summary>Seats all bots but the last, who joins late. Bots 0 and 1 share a side.</summary>
	[Command("probe_seat", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeSeat(Caller caller)
	{
		_bots.AddRange(_lobby.State.Members.Select(m => m.Slot).Order());
		for (int bot = 0; bot < _bots.Count; bot++)
		{
			var side = bot == _bots.Count - 1 ? LobbyTeam.Spectator : bot % 4 < 2 ? LobbyTeam.Amber : LobbyTeam.Sapphire;
			_lobby.State.TryJoinTeam(_bots[bot], side, -1, out _);
			_lobby.State.TrySelectHero(_bots[bot], Heroes.Haze, out _);
		}
		caller.Reply($"[FfaProbe] seated={_bots.Count - 1} mode={_lobby.State.Settings.Name} ready={_lobby.State.CanStartMatch(out _)}");
	}

	[Command("probe_run", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeRun(Caller caller)
	{
		var script = Script().GetEnumerator();
		IHandle? poll = null;
		poll = Timer.Every(100.Milliseconds(), () =>
		{
			if (GlobalVars.CurTime < _next)
				return;
			try
			{
				if (script.MoveNext())
					_next = GlobalVars.CurTime + script.Current;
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

	private FreeForAllState State => _match!.FreeForAll?.State ?? throw new InvalidOperationException("Free For All is not running");

	private CCitadelPlayerController Bot(int bot) => Players.FromSlot(_bots[bot])!;

	private CCitadelPlayerPawn Pawn(int bot) => Bot(bot).GetHeroPawn() is { IsValid: true } pawn
		? pawn : throw new InvalidOperationException($"bot {bot} has no pawn");

	private FreeForAllPlayer? Entry(int bot) => State.Find(SoloTeams.PlayerKey(Bot(bot).PlayerSteamId, _bots[bot]));

	private static bool Riding(CCitadelPlayerPawn pawn) => !pawn.IsOnGround
		|| pawn.ModifierProp?.Modifiers.Any(m => m.IsValid && m.SubclassVData?.Name.Contains("riding_zipline") == true) == true;

	private bool OnOwnTeam(int bot) => Entry(bot) is { Team: >= SoloTeams.First } entry && Pawn(bot).TeamNum == entry.Team
		&& Bot(bot).TeamNum == entry.Team && Pawn(bot).AbilityComponent.Abilities.All(a => !a.IsValid || a.TeamNum == entry.Team);

	private bool HasMayhem(CCitadelPlayerPawn pawn)
	{
		var member = _lobby.State.GetMember(pawn.Controller?.Slot ?? -1);
		if (member == null || pawn.ModifierProp?.Modifiers is not { } mods)
			return false;
		var plan = MayhemPolicy.BuildNativePlan(_lobby.State.ResolveMayhem(member.Team, member));
		return plan.Modifiers.Count > 0 && plan.Modifiers.All(spec =>
			mods.Count(m => m.IsValid && m.SubclassVData?.Name == spec.VData) == 1);
	}

	private IEnumerable<double> Attack(int from, int to, InputButton button, int distance, int health)
	{
		var spot = new Vector3(-73, -408, -96); // Level ground.
		for (int bot = 0; bot < _bots.Count; bot++)
			if (Pawn(bot).IsAlive)
				Pawn(bot).TeleportWithView(spot + new Vector3(bot == from ? 0 : bot == to ? distance : -400 - 100 * bot, 0, 0), Vector3.Zero);
		yield return 0.4;
		var weapon = Pawn(from).GetAbilityBySlot(EAbilitySlot.WeaponPrimary)!.AsSchema<Schema.CCitadel_Ability_PrimaryWeapon>();
		(weapon.m_iClip, weapon.m_bInReload) = (25, false);
		var dagger = (CCitadelBaseAbility)Pawn(from).GetAbilityBySlot(EAbilitySlot.Signature1)!;
		dagger.UpgradeBits = 1;
		dagger.ResetCooldown();
		Pawn(to).Health = health == 0 ? Pawn(to).MaxHealth : health;
		_aim = Pawn(to).Position + new Vector3(0, 0, 45);
		(_hits, _selfHits, _shooter, _target, _button) = (0, 0, Pawn(from).EntityHandle, Pawn(to).EntityHandle, button);
		_attacker = _bots[from];
		yield return 0.8;
		_attacker = -1;
		yield return 0.4;
		_shooter = 0;
	}

	private IEnumerable<double> Script()
	{
		int late = _bots.Count - 1;
		for (int i = 0; i < 100 && _match!.FreeForAll?.State.Players.Count != late; i++)
			yield return 0.1;
		Bots.SetAiEnabled(false);
		yield return 1;
		var teams = Enumerable.Range(0, late).Select(bot => Entry(bot)?.Team ?? 0).ToList();
		Require(teams.Distinct().Count() == late && Enumerable.Range(0, late).All(OnOwnTeam) && Entry(late) == null, $"teams {string.Join(',', teams)}");
		Log($"CASE solo_teams={string.Join(',', teams)}");

		// A teleport during the zipline ride at the start can leave a bot stuck in it.
		for (int i = 0; i < 120 && Enumerable.Range(0, late).Any(bot => Riding(Pawn(bot))); i++)
			yield return 0.5;

		var joining = _lobby.State.GetMember(_bots[late])!;
		_lobby.State.TryJoinTeam(joining.Slot, LobbyTeam.Sapphire, -1, out _);
		new MatchStarter(_lobby.State).ConfirmLateJoin(joining, Timer);
		Bot(late).ChangeTeam((int)LobbyTeam.Sapphire, keepHero: true);
		Bot(late).SelectHero(Heroes.Haze);
		yield return 2;
		Require(Entry(late) == null, "the late joiner was changed before the check of their hero");
		yield return 2;
		Require(joining.Team == LobbyTeam.Sapphire && OnOwnTeam(late) && !teams.Contains(Entry(late)!.Team), $"late joiner on {Pawn(late).TeamNum}");
		Log($"CASE late_join={Entry(late)!.Team}");
		for (int i = 0; i < 120 && Riding(Pawn(late)); i++)
			yield return 0.5;

		yield return 0.5;
		Require(Enumerable.Range(0, _bots.Count).All(bot => HasMayhem(Pawn(bot))), "Mayhem modifiers missing on solo teams");
		Log("CASE mayhem=ok");

		foreach (var (from, to) in new[] { (0, 1), (0, 2), (2, 0), (late, 0), (1, late) })
			// The dagger puts the target to sleep. An awake bot can parry the melee attack.
			foreach (var (attack, button, distance, needed) in new[]
				{ ("gun", InputButton.Attack, 150, 5), ("dagger", InputButton.Ability1, 150, 1), ("melee", InputButton.Weapon1, 60, 1) })
			{
				foreach (double wait in Attack(from, to, button, distance, 0))
					yield return wait;
				string result = $"{from}->{to} {attack} hits={_hits} self={_selfHits} damage={Pawn(to).MaxHealth - Pawn(to).Health}";
				Log($"MEASURE {result}");
				Require(_hits >= needed && _selfHits == 0 && Pawn(to).Health < Pawn(to).MaxHealth, result);
			}
		Log("CASE everyone_hurts_everyone=ok");

		var shop = _match!.Shop!;
		Pawn(0).ModifyCurrency(ECurrencyType.EGold, 5000, ECurrencySource.ECheats, false, true, false);
		var bought = shop.BuyBox(Bot(0), 1, null);
		Require(bought.Ok, bought.Message);
		Log("CASE lootbox=ok");

		// A real kill with a gun, and the respawn by the engine.
		foreach (double wait in Attack(0, 1, InputButton.Attack, 150, 20))
			yield return wait;
		Require(!Pawn(1).IsAlive && Entry(0)!.Score == 1 && State.Players.Sum(p => p.Score) == 1, $"alive={Pawn(1).IsAlive} score={Entry(0)!.Score}");
		Log("CASE gun_kill_scores=ok");
		float died = GlobalVars.CurTime;
		for (int i = 0; i < 900 && !Pawn(1).IsAlive; i++)
			yield return 0.1;
		yield return 0.5;
		float distanceToShop = SoloTeams.StreetShops().Min(s => Vector3.Distance(s, Pawn(1).Position));
		float nearestEnemy = Enumerable.Range(0, _bots.Count).Where(b => b != 1).Min(b => Vector3.Distance(Pawn(b).Position, Pawn(1).Position));
		Log($"MEASURE respawn after {GlobalVars.CurTime - died:0.0}s shop={distanceToShop:0} enemy={nearestEnemy:0} zone={Pawn(1).Schema.m_bInItemShopZone} ground={Pawn(1).IsOnGround} riding={Riding(Pawn(1))}");
		Require(Pawn(1).IsAlive && OnOwnTeam(1) && Entry(1)!.Team == teams[1], "did not come back on the same team");
		Require(distanceToShop < 300 && nearestEnemy > 1500 && Pawn(1).Schema.m_bInItemShopZone, $"respawned at {Pawn(1).Position}");
		yield return 3;
		Require(Pawn(1).IsAlive && SoloTeams.StreetShops().Min(s => Vector3.Distance(s, Pawn(1).Position)) < 300, $"moved to {Pawn(1).Position}");
		Require(HasMayhem(Pawn(1)), "Mayhem modifiers missing after respawn");
		Log("CASE respawns_at_shop=ok");
		foreach (var (from, to) in new[] { (1, 0), (0, 1) })
		{
			foreach (double wait in Attack(from, to, InputButton.Attack, 150, 0))
				yield return wait;
			Require(_hits >= 5 && _selfHits == 0, $"after the respawn {from}->{to} hits={_hits} self={_selfHits}");
		}
		Log("CASE fights_after_respawn=ok");

		Pawn(2).Kill(respawnImmediately: false);
		yield return 1;
		Require(State.Players.Sum(p => p.Score) == 1, "a death without an attacker scored");
		Require(!Entities.All.Any(e => e.IsValid && SoloTeams.IsObjective(e.DesignerName)) && GameRules.GameState == EGameState.GameInProgress, "objectives are left");
		Log("CASE no_objectives=ok");

		// What a hot reload does with this state.
		var before = State.Players.ToList();
		var saved = HotReload.Decode(HotReload.Encode(new SavedSession { Match = _match.Save() })).Match;
		_match.Dispose();
		_match = new MatchRuntime(_lobby.State, _options, saved);
		yield return 1;
		Require(State.Players.SequenceEqual(before) && Enumerable.Range(0, _bots.Count).Where(b => b != 2).All(OnOwnTeam), "the reload lost teams or scores");
		Log("CASE restored=ok");

		foreach (int victim in new[] { 1, 3 })
		{
			Require(GameRules.GameState == EGameState.GameInProgress, "ended too early");
			foreach (double wait in Attack(0, victim, InputButton.Attack, 150, 20))
				yield return wait;
		}
		yield return 1;
		Require(State.Winner == Entry(0) && Entry(0)!.Score == 3 && GameRules.WinningTeam == 2 && GameRules.GameState == EGameState.PostGame
			&& Enumerable.Range(0, _bots.Count).All(bot => Bot(bot).TeamNum == (bot == 0 ? 2 : 3)),
			$"score={Entry(0)!.Score} engine={GameRules.WinningTeam} state={GameRules.GameState}");
		Log("CASE kill_limit_wins=ok");
		Require(GameRules.GameMode == DeadworksManaged.Api.ECitadelGameMode.Normal
			&& ConVar.Find("citadel_gamemode_streetbrawl_enabled") is { IsValid: true } unsafeMode && !unsafeMode.GetBool(), "unsafe rules");
		Log("CASE safe=ok");
		Log("=== DONE ===");
	}

	public override void OnProcessUsercmds(ProcessUsercmdsEvent args)
	{
		if (_attacker < 0 || args.PlayerSlot != _attacker || Players.FromSlot(_attacker)?.GetHeroPawn() is not { IsValid: true } pawn)
			return;
		foreach (var usercmd in args.Usercmds)
			Bots.SetMoveInput(usercmd, pawn, pawn.Position, _aim, false);
	}

	public override void OnAbilityAttempt(AbilityAttemptEvent args)
	{
		if (_attacker >= 0 && args.PlayerSlot == _attacker)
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
