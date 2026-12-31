using System.Numerics;
using DeadworksManaged.Api;
using DeadworksManaged.Api.Utils;

/// <summary>
/// Plays lobby, warmup and match with four bots in the real plugin: troopers, souls, reload, takeover,
/// late join and giving up. Bots cannot disconnect and leave a hero, so the leaver stays connected here.
/// </summary>
public sealed partial class Plugin
{
	private const int Fighters = 3;
	private int[] _slots = [];
	private long _next;

	private static void Log(string message) => Console.WriteLine($"[WarmupProbe] {message}");

	private static void Require(bool condition, string message)
	{
		if (!condition)
			throw new InvalidOperationException(message);
	}

	[Command("probe_run", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeRun(Caller caller)
	{
		var script = Script().GetEnumerator();
		IHandle? poll = null;
		// CurTime starts again with each map, so this uses the clock of the process.
		poll = Timer.Every(50.Milliseconds(), () =>
		{
			if (Environment.TickCount64 < _next)
				return;
			try
			{
				if (script.MoveNext())
					_next = Environment.TickCount64 + (long)(script.Current * 1000);
				else
					poll!.Cancel();
			}
			catch (Exception ex)
			{
				poll!.Cancel();
				Log($"FAIL {ex.GetType().Name}: {ex.Message}");
			}
		});
	}

	private LobbyState State => _lobby.State;
	private static CCitadelPlayerController Bot(int slot) => Players.FromSlot(slot) ?? throw new InvalidOperationException($"slot {slot} is empty");
	private static CCitadelPlayerPawn Pawn(int slot) => Bot(slot).GetHeroPawn() is { IsValid: true } pawn ? pawn
		: throw new InvalidOperationException($"slot {slot} has no hero");
	private static int Gold(int slot) => Pawn(slot).GetCurrency(ECurrencyType.EGold);
	private static void GiveItem(int slot) => Require(
		Pawn(slot).AddItem(LootboxCatalog.Items.First().Name, enhanced: false, corrupted: false) is { IsValid: true }, $"no item for slot {slot}");
	/// <summary>Independent of the list in SoloTeams, so an entry that is missing there shows up here.</summary>
	private static string Npcs() => string.Join(',', Entities.All.Where(e => e.IsValid && e.DesignerName?.StartsWith("npc_") == true)
		.GroupBy(e => e.DesignerName).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}"));
	private static List<CBaseEntity> Units(string name) => [.. Entities.ByDesignerName(name).Where(e => e.IsValid && e.IsAlive)];
	private static bool ShopAnywhere => ConVar.Find("citadel_allow_purchasing_anywhere")!.GetBool();
	private static bool Ready => !Server.IsChangingLevel && GameRules.IsValid && GameRules.GameState == EGameState.PreGameWait;

	private void Seat()
	{
		_slots = [.. State.Members.Where(m => m.IsBot).Select(m => m.Slot).Order()];
		Require(_slots.Length == 4, $"{_slots.Length} bots");
		for (int i = 0; i < Fighters; i++)
		{
			State.TryJoinTeam(_slots[i], i == 0 ? LobbyTeam.Amber : LobbyTeam.Sapphire, -1, out _);
			State.TrySelectHero(_slots[i], i == 0 ? Heroes.Haze : Heroes.Atlas, out _);
		}
		State.TryJoinTeam(_slots[Fighters], LobbyTeam.Spectator, -1, out _);
	}

	private static string Describe(int slot) => $"slot={slot} team={Bot(slot).TeamNum} hero={Bot(slot).GetHeroPawn()?.HeroID}";

	private IEnumerable<double> Until(Func<bool> done, double seconds, string what)
	{
		for (long end = Environment.TickCount64 + (long)(seconds * 1000); !done();)
		{
			Require(Environment.TickCount64 < end, $"{what} did not happen (phase={_lobby.Phase} state={(GameRules.IsValid ? GameRules.GameState : null)})");
			yield return 0.05;
		}
	}

	private IEnumerable<double> Script()
	{
		Bots.SetAiEnabled(false);
		var stock = StreetBrawlLeftovers.Read();
		Require(stock.Count == StreetBrawlLeftovers.Names.Length && Wallet.StartingSouls > 0, $"settings: {string.Join(',', stock)}");
		foreach (double wait in Until(() => Ready && State.Members.Count(m => m.IsBot) == 4, 60, "The lobby"))
			yield return wait;
		int seen = 0;
		for (int i = 0; i < 60; i++)
		{
			seen = Math.Max(seen, Units("npc_trooper").Count);
			yield return 1;
		}
		Require(seen == 0 && Ready && _lobby.Phase == LobbyPhase.Lobby, $"{seen} troopers in the lobby, state={GameRules.GameState}");
		Log("CASE long_lobby=no troopers");

		foreach (double wait in WarmupRound(checkTroopers: true))
			yield return wait;

		// ─── Start with Normal rules ───
		string before = string.Join(" | ", _slots.Take(Fighters).Select(Describe));
		GiveItem(_slots[0]);
		Server.ExecuteCommand("dw_start");
		foreach (double wait in Until(() => Server.IsChangingLevel || State.Pending != null, 5, "The reload"))
			yield return wait;
		foreach (double wait in Until(() => !Server.IsChangingLevel && _lobby.Phase == LobbyPhase.InMatch, 90, "The match"))
			yield return wait;
		Require(GameRules.GameClock < 2 && !ShopAnywhere && State is { WarmupMap: false, WarmupRunning: false, Pending: null },
			$"clock={GameRules.GameClock} shop={ShopAnywhere}");
		_slots = [.. State.GetAssignedMembers().OrderBy(m => m.Team).ThenBy(m => m.TeamRow).Select(m => m.Slot), .. State.GetSpectators().Select(m => m.Slot)];
		Log($"MEASURE before: {before}");
		Log($"MEASURE after: {string.Join(" | ", _slots.Select(Describe))}");
		Require(_slots.Length == 4 && Pawn(_slots[0]).HeroID == Heroes.Haze && Pawn(_slots[1]).HeroID == Heroes.Atlas && Pawn(_slots[2]).HeroID == Heroes.Atlas, "teams and heroes changed");
		var heroes = _slots.Take(Fighters).ToList();
		Log($"MEASURE start souls={string.Join(',', heroes.Select(Gold))} networth={string.Join(',', heroes.Select(s => Bot(s).PlayerDataGlobal.GoldNetWorth))} "
			+ $"levels={string.Join(',', heroes.Select(s => Bot(s).PlayerDataGlobal.Level))} setting={Wallet.StartingSouls}");
		Require(heroes.All(s => Gold(s) == Wallet.StartingSouls && ItemSlots.Owned(Pawn(s)).Count == 0), "unequal start");
		yield return 1;
		Require(heroes.All(s => Gold(s) == Wallet.StartingSouls), $"souls changed: {string.Join(',', heroes.Select(Gold))}");
		Log("CASE equal_start=ok");
		Log($"MEASURE objectives={string.Join(',', new[] { "npc_boss_tier1", "npc_trooper_boss", "npc_boss_tier2", "npc_boss_tier3", "npc_barrack_boss" }.Select(n => $"{n}:{Units(n).Count}"))}");
		Require(Units("npc_boss_tier2").Count > 0 && Units("npc_boss_tier3").Count > 0, "the reload did not bring the objectives back");
		Log("CASE objectives_back=ok");

		// ─── Troopers: the first wave at once, then more every 30 s ───
		var known = new HashSet<uint>();
		var waves = new List<int>();
		int firstWave = 0;
		while (GameRules.GameClock < 100)
		{
			int fresh = Units("npc_trooper").Count(t => known.Add(t.EntityHandle));
			// Troopers of one wave appear over a few seconds.
			if (fresh > 0 && (waves.Count == 0 || GameRules.GameClock - waves[^1] > 10))
				waves.Add((int)GameRules.GameClock);
			if (GameRules.GameClock < 8)
				firstWave = known.Count;
			yield return 0.5;
		}
		Log($"MEASURE waves at {string.Join(',', waves)} npcs={Npcs()}");
		Require(waves.Count >= 4 && waves[0] <= 5, "the waves stopped");
		Log("CASE waves_continue=ok");

		foreach (double wait in TakeOver())
			yield return wait;

		// ─── Give up ───
		AsHumans();
		Say(_slots[1]);
		Require(_lobby.Phase == LobbyPhase.InMatch, "one vote of two ended the match");
		Say(_slots[3]);
		foreach (double wait in Until(() => _lobby.Phase == LobbyPhase.PostGame, 20, "The end after /ff"))
			yield return wait;
		Require(GameRules.WinningTeam == 2, $"winner={GameRules.WinningTeam}");
		Log("CASE forfeit=ok");

		// ─── Street Brawl: a warmup with Normal rules, then its own ───
		foreach (double wait in Until(() => Ready && _lobby.Phase == LobbyPhase.Lobby && State.Members.Count(m => m.IsBot) == 4, 90, "The next lobby"))
			yield return wait;
		foreach (var member in State.Members.ToList())
			State.TryJoinTeam(member.Slot, LobbyTeam.Unassigned, -1, out _);
		Server.ExecuteCommand("dw_mode brawl");
		yield return 1;
		Require(State.Settings.UsesDraft && MatchEngine.CurrentRules == MatchRules.Normal, "Street Brawl was not selected");
		foreach (double wait in WarmupRound(checkTroopers: false))
			yield return wait;
		Server.ExecuteCommand("dw_start");
		foreach (double wait in Until(() => !Server.IsChangingLevel && _lobby.Phase == LobbyPhase.Starting, 90, "The countdown"))
			yield return wait;
		long countdown = Environment.TickCount64;
		foreach (double wait in Until(() => _lobby.Phase == LobbyPhase.InMatch, 20, "Street Brawl"))
			yield return wait;
		double seconds = (Environment.TickCount64 - countdown) / 1000.0;
		Require(MatchEngine.CurrentRules == MatchRules.StreetBrawl && !ShopAnywhere && seconds is > 3 and < 9, $"rules={MatchEngine.CurrentRules} countdown={seconds}");
		yield return 3;
		Log($"MEASURE brawl souls={string.Join(',', State.GetAssignedMembers().Select(m => Gold(m.Slot)))}");
		Log("CASE street_brawl=ok");
		_slots = [.. State.GetAssignedMembers().OrderBy(m => m.Team).Select(m => m.Slot)];
		AsHumans();
		Say(_slots[0]);
		foreach (double wait in Until(() => _lobby.Phase == LobbyPhase.PostGame, 20, "The end of Street Brawl after /ff"))
			yield return wait;
		Log("CASE brawl_forfeit=ok");

		// ─── Without a warmup the map does not reload, so the start itself must take things away ───
		foreach (double wait in Until(() => Ready && _lobby.Phase == LobbyPhase.Lobby && State.Members.Count(m => m.IsBot) == 4, 90, "The last lobby"))
			yield return wait;
		Server.ExecuteCommand("dw_warmup");
		Server.ExecuteCommand("dw_mode normal");
		yield return 1;
		Require(State is { Warmup: false, WarmupRunning: false, NeedsReload: false, Settings.UsesDraft: false }, "the lobby needs a reload");
		Seat();
		foreach (int slot in _slots.Take(Fighters))
		{
			var member = State.GetMember(slot)!;
			MatchStarter.ApplyHero(Bot(slot), member, member.Hero!.Value);
		}
		yield return 3;
		GiveItem(_slots[0]);
		Wallet.Set(Pawn(_slots[0]), 9000);
		nint rules = GameRules.Pointer;
		Server.ExecuteCommand("dw_start");
		foreach (double wait in Until(() => _lobby.Phase == LobbyPhase.InMatch, 30, "The start without a warmup"))
			yield return wait;
		yield return 1;
		var direct = _slots.Take(Fighters).ToList();
		Log($"MEASURE direct start souls={string.Join(',', direct.Select(Gold))} items={string.Join(',', direct.Select(s => ItemSlots.Owned(Pawn(s)).Count))}");
		Require(GameRules.Pointer == rules && direct.All(s => Gold(s) == Wallet.StartingSouls && ItemSlots.Owned(Pawn(s)).Count == 0), "unequal direct start");
		Log("CASE start_without_warmup=ok");
		foreach (double wait in Until(() => GameRules.GameClock > 8, 20, "The first wave after Street Brawl"))
			yield return wait;
		int waveAfter = Units("npc_trooper").Count; // Too early for any to have died.
		Log($"MEASURE first wave: {firstWave} troopers, after Street Brawl {waveAfter}; settings {string.Join(',', StreetBrawlLeftovers.Read())}");
		Require(StreetBrawlLeftovers.Read().OrderBy(s => s.Key).SequenceEqual(stock.OrderBy(s => s.Key)) && waveAfter > 0.8 * firstWave,
			"Street Brawl left its settings behind");
		Log("CASE normal_after_brawl=ok");
		Log("=== DONE ===");
	}

	private void Say(int slot) => _lobby.HandleForfeit(Bot(slot));

	/// <summary>Only people can vote or take over. The plugin forgets this at the next map.</summary>
	private void AsHumans()
	{
		foreach (var bot in State.Members.Where(m => m.IsBot).ToList())
		{
			var (team, row, hero) = (bot.Team, bot.TeamRow, bot.Hero);
			var member = State.AddOrUpdateMember(bot.Slot, 1000 + (ulong)bot.Slot, bot.Name, false, bot.Slot);
			State.TryJoinTeam(bot.Slot, team, row, out _);
			member.Hero = hero;
		}
	}

	private IEnumerable<double> WarmupRound(bool checkTroopers)
	{
		Seat();
		foreach (double wait in Until(() => State.WarmupRunning && GameRules.GameState == EGameState.GameInProgress, 10, "The warmup"))
			yield return wait;
		yield return 5;
		var heroes = _slots.Take(Fighters).ToList();
		Log($"MEASURE warmup {string.Join(" | ", heroes.Select(s => $"{Describe(s)} alive={Pawn(s).IsAlive} gold={Gold(s)} level={Bot(s).PlayerDataGlobal.Level} at={Pawn(s).Position}"))}");
		Require(heroes.All(s => Pawn(s).IsAlive && Gold(s) >= 50_000) && ShopAnywhere, $"not equipped, shop={ShopAnywhere}");
		Require(!Entities.All.Any(e => e.IsValid && SoloTeams.IsObjective(e.DesignerName)), "objectives in the warmup");
		Log($"MEASURE warmup npcs={Npcs()}");
		Require(Bot(_slots[Fighters]).GetHeroPawn() is not { IsValid: true }, "the spectator still has a hero");

		// A real hit from the other team, outside the bases.
		var (attacker, victim) = (Pawn(_slots[0]), Pawn(_slots[1]));
		attacker.TeleportWithView(new Vector3(-73, -408, -96), Vector3.Zero);
		victim.TeleportWithView(new Vector3(77, -408, -96), Vector3.Zero);
		yield return 1;
		float health = victim.Health;
		victim.Hurt(100, attacker, attacker);
		yield return 0.2;
		Log($"MEASURE hit {health} -> {victim.Health}");
		Require(victim.Health < health, "heroes cannot hurt each other");
		Require(victim.Kill(respawnImmediately: false), "the hero did not die");
		long died = Environment.TickCount64;
		foreach (double wait in Until(() => Pawn(_slots[1]).IsAlive, 8, "The respawn"))
			yield return wait;
		Log($"MEASURE respawn after {(Environment.TickCount64 - died) / 1000.0:0.0}s");
		Require(Environment.TickCount64 - died < 5000, "the respawn was slow");
		if (checkTroopers)
			for (int i = 0; i < 40; i++)
			{
				Require(Units("npc_trooper").Count == 0 && GameRules.GameClock < 2 && GameRules.GameState == EGameState.GameInProgress,
					$"troopers={Units("npc_trooper").Count} clock={GameRules.GameClock} state={GameRules.GameState}");
				yield return 1;
			}
		// Somebody changes their mind.
		State.TryJoinTeam(_slots[2], LobbyTeam.Amber, -1, out _);
		State.TrySelectHero(_slots[2], Heroes.Haze, out _);
		foreach (double wait in Until(() => Bot(_slots[2]).GetHeroPawn() is { IsValid: true, HeroID: Heroes.Haze, TeamNum: 2, IsAlive: true }, 12, "The new hero"))
			yield return wait;
		State.TryJoinTeam(_slots[2], LobbyTeam.Sapphire, -1, out _);
		State.TrySelectHero(_slots[2], Heroes.Atlas, out _);
		foreach (double wait in Until(() => Bot(_slots[2]).GetHeroPawn() is { IsValid: true, HeroID: Heroes.Atlas, TeamNum: 3, IsAlive: true }, 12, "The old hero"))
			yield return wait;
		Log($"CASE warmup{(checkTroopers ? "" : "_brawl")}=ok");
	}

	private IEnumerable<double> TakeOver()
	{
		// Slot 2 of the script leaves, slot 3 watches and takes the hero over.
		AsHumans();
		int gone = _slots[2], watcher = _slots[3];
		Wallet.Set(Pawn(gone), 7000);
		GiveItem(gone);
		uint hero = Pawn(gone).EntityHandle;
		int items = ItemSlots.Owned(Pawn(gone)).Count;
		var place = State.GetMember(gone)!;
		State.RemoveMember(gone);
		place.PlaceUntil = 0;
		Require(items > 0 && State.FreePlace(LobbyTeam.Sapphire) == place, "no free place");
		// FindLeft needs someone who really left, so only a playtest covers it.
		(ulong From, ulong To) moved = default;
		_lobby.OwnerChanged += (from, to) => moved = (from, to);
		Require(_lobby.Starter.TryTakeOver(Bot(watcher), State.GetMember(watcher)!, place, Bot(gone)), "takeover refused");
		Require(moved == (place.SteamId, State.GetMember(watcher)!.SteamId), "the shop was not told about the new owner");
		yield return 2;
		var pawn = Pawn(watcher);
		Log($"MEASURE takeover {Describe(watcher)} pawn={pawn.EntityHandle == hero} gold={Gold(watcher)} items={ItemSlots.Owned(pawn).Count}; old {Describe(gone)}");
		Require(pawn.EntityHandle == hero && Gold(watcher) >= 7000 && ItemSlots.Owned(pawn).Count == items && Bot(watcher).TeamNum == 3
			&& Bot(gone).GetHeroPawn() is not { IsValid: true }, "the hero did not move completely");
		Log("CASE takeover=ok");

		// The previous owner comes back as a spectator and joins the other team with a new hero.
		Wallet.Set(Pawn(_slots[0]), 9000);
		yield return 1;
		var back = State.AddOrUpdateMember(gone, place.SteamId, place.Name, false, 0);
		Require(!back.IsAssigned && !back.WantsPlace, "the old place came back");
		Require(State.TryLateJoin(gone, LobbyTeam.Amber, Heroes.Atlas, out string message), message);
		_lobby.Starter.ConfirmLateJoin(back, Timer);
		Bot(gone).ChangeTeam((int)LobbyTeam.Amber, keepHero: true);
		Bot(gone).SelectHero(Heroes.Atlas);
		yield return 5;
		Log($"MEASURE late join {Describe(gone)} gold={Gold(gone)} networth={Bot(gone).PlayerDataGlobal.GoldNetWorth} others={Bot(_slots[0]).PlayerDataGlobal.GoldNetWorth}");
		Require(back.Team == LobbyTeam.Amber && Gold(gone) > 5000
			&& Bot(gone).PlayerDataGlobal.GoldNetWorth >= 0.9 * Bot(_slots[0]).PlayerDataGlobal.GoldNetWorth, "did not catch up with the team");
		Log("CASE catch_up=ok");
	}
}
