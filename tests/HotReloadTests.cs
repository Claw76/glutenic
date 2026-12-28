using System;
using System.Collections.Generic;
using System.Linq;
using DeadworksManaged.Api;

/// <summary>Round-trips plugin state through the JSON the old plugin hands to the new one.</summary>
internal static class HotReloadTests
{
	public static void Run()
	{
		TestLobby();
		TestRosterChecks();
		TestAwayPlayer();
		TestChosenHost();
		TestLootboxes();
		TestBattleRoyale();
		TestFreeForAll();
		TestControlWindow();
		TestEmptyMatchWait();
		TestValidity();
		Console.WriteLine("Passed hot reload snapshot tests.");
	}

	private static void TestLobby()
	{
		var state = new LobbyState(new MatchSettings(MatchTarget.Harbor,
			new LootboxSettings(LootPool.StreetBrawl, BoxLayout.TypeAndTier),
			MayhemPolicy.Defaults with { ChargeSpeed = 3 }, new HarborBalanceSettings()));
		state.AddOrUpdateMember(0, 1000, "Ana", false, 42);
		state.AddOrUpdateMember(1, 1001, "Ben", false, 0);
		state.AddOrUpdateMember(2, 0, "Bot", true, 0);
		state.SaveRoster();
		state.TryJoinTeam(0, LobbyTeam.Amber, 2, out _);
		state.TryJoinTeam(2, LobbyTeam.Sapphire, 1, out _);
		state.TrySelectHero(0, Heroes.Haze, out _);
		Assert(state.TryToggleRule("cc") && state.TryToggleRule("christmas"), "Toggle rules");
		Assert(state.EditOverride("sapphire", "ultimate", "0.5", out string teamMessage), teamMessage);
		Assert(state.EditOverride("#0", "charge", "2.5", out string playerMessage), playerMessage);
		var ana = state.GetMember(0)!;
		ana.MayhemTarget = "#2";
		ana.HasBootstrap = ana.JoinPending = true;
		ana.HeroBeforePicker = 7;

		var restored = Reload(state);
		Assert(restored.Settings == state.Settings, "Settings survive");
		Assert(restored.CcProtection && !restored.ChristmasBroker, "Rules survive");
		Assert(restored.GetMember(0) is { Name: "Ana", SteamId: 1000, Team: LobbyTeam.Amber, TeamRow: 2, Hero: Heroes.Haze,
			MayhemTarget: "#2", HasBootstrap: true, JoinPending: true, HeroBeforePicker: 7, ConnectedAtTicks: 42 }, "Player survives");
		Assert(restored.GetMember(1) is { Team: LobbyTeam.Unassigned } && restored.GetMember(2) is { IsBot: true, TeamRow: 1 },
			"Unassigned players and bots survive");
		foreach (int slot in new[] { 0, 1, 2 })
			Assert(restored.ResolveMayhem(restored.GetMember(slot)!.Team, restored.GetMember(slot))
				== state.ResolveMayhem(state.GetMember(slot)!.Team, state.GetMember(slot)), $"Mayhem overrides survive for slot {slot}");
		Assert(HotReload.Encode(Session(restored)) == HotReload.Encode(Session(state)), "A second reload loses nothing");

		foreach (var phase in new[] { LobbyEvent.BeginStarting, LobbyEvent.MatchStarted, LobbyEvent.MatchEnded })
		{
			Assert(state.TryTransition(phase, out _) && Reload(state).Phase == state.Phase, $"Phase survives {phase}");
			Assert(Reload(state).Settings == state.Settings, "Locked settings survive");
		}

		var brawl = new LobbyState();
		brawl.TryApplyVariantPreset("vanilla", out _);
		brawl.SetTeamVariant(LobbyTeam.Amber, TeamItemVariant.Enhanced, out _);
		brawl.TryToggleRule("rare");
		Assert(Reload(brawl) is { AmberVariant: TeamItemVariant.Enhanced, SapphireVariant: TeamItemVariant.Vanilla,
			RareCorruption: true, Settings.UsesDraft: true }, "Street Brawl variants survive");
	}

	private static void TestRosterChecks()
	{
		// A returning player still gets their team back when the reload lands between a map change and their reconnect.
		var state = new LobbyState();
		state.AddOrUpdateMember(3, 1000, "Ana", false, 0);
		state.TryJoinTeam(3, LobbyTeam.Sapphire, 2, out _);
		state.TrySelectHero(3, Heroes.Haze, out _);
		state.SaveRoster();
		state.ClearAll(keepRoster: true);
		var restored = Reload(state);
		Assert(restored.AddOrUpdateMember(5, 1000, "Ana", false, 0) is { Team: LobbyTeam.Sapphire, TeamRow: 2, Hero: Heroes.Haze },
			"Returning roster survives");

		// Rows from a larger team, or a duplicate row, must not break the row table.
		var saved = new SavedLobby { Map = "dl_midtown", Rules = MatchRules.StreetBrawl };
		foreach (int slot in new[] { 0, 1 })
			saved.Members.Add(new SavedMember { Slot = slot, SteamId = 1, Name = "P", Team = LobbyTeam.Amber, TeamRow = slot * 5 });
		saved.Members.Add(new SavedMember { Slot = 2, SteamId = 2, Name = "P", Team = LobbyTeam.Amber, TeamRow = 0 });
		saved.Mayhem = new() { ["removed_control"] = 9 };
		restored = new LobbyState();
		restored.Restore(saved);
		Assert(restored.GetTeamSlots(LobbyTeam.Amber).Count(m => m != null) == 3, "Invalid rows move to free ones");
		Assert(restored.Settings.Mayhem == MayhemPolicy.Defaults, "Unknown Mayhem controls are ignored, new ones use defaults");
	}

	private static void TestAwayPlayer()
	{
		var state = new LobbyState();
		state.TrySetMayhemEnabled(true, out _);
		state.AddOrUpdateMember(0, 1000, "Ana", false, 42);
		state.TryJoinTeam(0, LobbyTeam.Amber, 2, out _);
		state.TrySelectHero(0, Heroes.Haze, out _);
		Assert(state.EditOverride("#0", "charge", "2.5", out string message), message);
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		state.RemoveMember(0);

		var restored = Reload(state);
		Assert(restored.AddOrUpdateMember(3, 1000, "Ana", false, 99) is { ConnectedAtTicks: 42, Hero: Heroes.Haze, IsAssigned: false }
			&& restored.TargetSettings("#3").ChargeSpeed == 2.5, "A player who is away survives a reload");
	}

	private static void TestChosenHost()
	{
		static bool Hosts(LobbyState state, int slot) => state.IsHost(slot, _ => false);
		var state = new LobbyState();
		state.AddOrUpdateMember(0, 1000, "Ana", false, 1);
		state.AddOrUpdateMember(1, 1001, "Ben", false, 2);
		Assert(state.TryHandOverHost("Ben", _ => false, out string message), message);
		var restored = Reload(state);
		Assert(Hosts(restored, 1) && !Hosts(restored, 0), "Chosen host survives");
		restored.RemoveMember(1);
		Assert(Hosts(restored, 0), "A restored choice still ends when the player leaves");

		// The reload lands between a map change and the host's return.
		state.SaveRoster();
		state.ClearAll(keepRoster: true);
		restored = Reload(state);
		restored.AddOrUpdateMember(3, 1000, "Ana", false, 3);
		restored.AddOrUpdateMember(4, 1001, "Ben", false, 4);
		Assert(Hosts(restored, 4), "Chosen host survives while returning");
		Assert(HotReload.Decode("{}").Lobby.ChosenHost == 0, "Older snapshots have no chosen host");
	}

	private static void TestLootboxes()
	{
		var item = LootboxTests.Synthetic[0];
		var ledger = new LootboxLedger();
		const ulong ana = 1000, bot = 0x8000000000000001UL;
		ledger.Get(ana).Offer = new PendingOffer(new LootBox(2, LootItemType.Spirit), item, 1600, RerollUsed: true, FirstItem: "first");
		ledger.Get(ana).AcceptedBoxPrices["upgrade_a"] = 800;
		ledger.Get(bot).AcceptedBoxPrices["upgrade_b"] = 3200;

		var session = new SavedSession { Match = { Shop = new SavedShop
		{
			Players = ledger.Save(),
			BaselineItems = { [ana] = ["starter"] },
			BlockedPurchases = { [4] = 12.5 },
			NativeSales = { 4 },
			Open = { 4 },
		} } };
		var shop = HotReload.Decode(HotReload.Encode(session)).Match.Shop!;
		var restored = new LootboxLedger();
		restored.Restore(shop.Players);
		var offer = restored.Offer(ana)!;
		Assert(offer with { Item = item } == ledger.Offer(ana), "Pending offer and reroll survive");
		Assert(offer.Item.Name == item.Name && offer.Item.DisabledHeroes.SequenceEqual(item.DisabledHeroes), "Offered item survives");
		Assert(restored.ResaleRefund(ana, "UPGRADE_A") == 400 && restored.ResaleRefund(bot, "upgrade_b") == 1600, "Resale caps survive");
		Assert(shop.BaselineItems[ana][0] == "starter" && shop.BlockedPurchases[4] == 12.5
			&& shop.NativeSales[0] == 4 && shop.Open[0] == 4, "Shop bookkeeping survives");
		int refunded = 0;
		Assert(restored.TryDecline(ana, souls => { refunded = souls; return true; }).Ok && refunded == 800, "Restored offer still works");
	}

	private static void TestBattleRoyale()
	{
		var state = new LobbyState(new MatchSettings(MatchTarget.Midtown, BattleRoyale: new()));
		Assert(Reload(state).Settings == state.Settings, "Battle Royale survives");

		const ulong ana = 1000, bot = 0x8000000000000001UL;
		var running = new BattleRoyaleState();
		running.Start([new(ana, 5, "Ana"), new(1001, 6, "Ben"), new(bot, 7, "Bot")]);
		running.Observe(new HashSet<ulong> { ana, bot });
		var session = new SavedSession { Match = { BattleRoyale = new()
		{
			Entrants = [.. running.Entrants], OutcomeApplied = true, IntactCrates = { 7 },
		} } };
		var saved = HotReload.Decode(HotReload.Encode(session)).Match.BattleRoyale!;
		Assert(saved.OutcomeApplied && saved.IntactCrates.SequenceEqual([7u]), "Outcome and intact crates survive");
		var restored = new BattleRoyaleState();
		restored.Start(saved.Entrants);
		Assert(restored.Entrants.SequenceEqual(running.Entrants) && restored.IsEliminated(1001) && !restored.Finished,
			"Players and eliminations survive");
		restored.Observe(new HashSet<ulong> { ana, 1001 });
		Assert(restored.Finished && restored.Winner?.Key == ana, "The restored match can still be won");
	}

	private static void TestFreeForAll()
	{
		var state = new LobbyState(new MatchSettings(MatchTarget.Midtown, FreeForAll: new(9)));
		Assert(Reload(state).Settings == state.Settings, "Free For All survives");
		var players = new List<FreeForAllPlayer> { new(1000, 5, "Ana", 3), new(0x8000000000000001UL, 6, "Bot") };
		var session = new SavedSession { Match = { FreeForAll = new() { Players = players, OutcomeApplied = true } } };
		var saved = HotReload.Decode(HotReload.Encode(session)).Match.FreeForAll!;
		Assert(saved.OutcomeApplied && saved.Players.SequenceEqual(players), "Teams and scores survive");

		var lobby = new LobbyState(state.Settings);
		lobby.AddOrUpdateMember(0, 1000, "Ana", false, 0);
		lobby.TryJoinTeam(0, LobbyTeam.Sapphire, 2, out _);
		lobby.TrySelectHero(0, Heroes.Haze, out _);
		lobby.TryTransition(LobbyEvent.MatchStarted, out _);
		var active = Reload(lobby);
		Assert(active.GetMember(0) is { Team: LobbyTeam.Sapphire, Hero: Heroes.Haze }, "Active side survives a reload");
		Assert(active.RemoveMember(0), "Leave after reload");
		var back = active.AddOrUpdateMember(4, 1000, "Ana", false, 1);
		Assert(back is { PreviousTeam: LobbyTeam.Sapphire, Hero: Heroes.Haze, IsAssigned: false }
			&& active.TryRestoreSide(back, SoloTeams.For(3)) && back.Team == LobbyTeam.Sapphire,
			"Free For All side survives a reload and reconnect");
		lobby.RemoveMember(0);
		var away = Reload(lobby);
		var returning = away.AddOrUpdateMember(5, 1000, "Ana", false, 2);
		Assert(returning.PreviousTeam == LobbyTeam.Sapphire && away.TryRestoreSide(returning, SoloTeams.For(4))
			&& returning.Team == LobbyTeam.Sapphire, "Returning Free For All player keeps their side across reload");
	}

	private static void TestControlWindow()
	{
		// Reload in the middle of a stun. Protection must trigger at the same moment as without one.
		static float Trigger(bool reload)
		{
			var window = new ControlWindow();
			for (int tick = 0; tick < 200; tick++)
			{
				float now = tick / 10f;
				if (window.Sample(now, tick is < 20 or >= 40))
					return now;
				if (reload && tick is 30 or 50)
				{
					var session = new SavedSession { Match = { CrowdControl = new() { [1] = window.Save(99) } } };
					var saved = HotReload.Decode(HotReload.Encode(session)).Match.CrowdControl![1];
					Assert(saved.Pawn == 99, "Control window stays with its pawn");
					window = ControlWindow.Load(saved);
				}
			}
			throw new Exception("Protection never triggered");
		}
		Assert(Trigger(reload: true) == Trigger(reload: false), "Crowd control window survives");

		var immune = new ControlWindow();
		for (float now = 0; !immune.Sample(now, true); now += 0.5f) { }
		Assert(ControlWindow.Load(immune.Save(1)).Save(1).ImmuneUntil == immune.Save(1).ImmuneUntil, "Immunity survives");
	}

	private static void TestEmptyMatchWait()
	{
		static EmptyMatchWait Reload(EmptyMatchWait wait)
		{
			var restored = new EmptyMatchWait();
			restored.Restore(HotReload.Decode(HotReload.Encode(new SavedSession { EmptyMatchDeadline = wait.Deadline })).EmptyMatchDeadline);
			return restored;
		}
		var wait = new EmptyMatchWait();
		Assert(Reload(wait).Deadline == null, "No wait stays no wait");
		wait.LastPlayerLeft(LobbyPhase.InMatch, 1000);
		var restored = Reload(wait);
		Assert(!restored.IsOver(1000 + EmptyMatchWait.GraceMs - 1) && restored.IsOver(1000 + EmptyMatchWait.GraceMs), "The deadline survives");
	}

	private static void TestValidity()
	{
		var session = new SavedSession { Schema = HotReload.Schema, Map = "dl_midtown", Rules = 5, Time = 100 };
		Assert(HotReload.Mismatch(session, "dl_midtown", 5, 100) == null, "Accept the same map load");
		Assert(HotReload.Mismatch(session, "dl_harbor", 5, 100) != null, "Reject another map");
		Assert(HotReload.Mismatch(session, "dl_midtown", 6, 100) != null, "Reject another map load");
		Assert(HotReload.Mismatch(session, "dl_midtown", 5, 99) != null, "Reject a clock that went back");
		session.Schema++;
		Assert(HotReload.Mismatch(session, "dl_midtown", 5, 100) != null, "Reject another schema");

		// A snapshot from older code lacks new fields and may contain removed ones.
		var old = HotReload.Decode("""{"Map":"dl_midtown","Removed":1,"Lobby":{"Map":"dl_midtown","Rules":1}}""");
		Assert(old.Lobby.ChristmasBroker && old.Lobby.Members.Count == 0 && old.Lobby.Returning.Count == 0 && old.Match.Shop == null
			&& !old.Lobby.BattleRoyale && old.Match.BattleRoyale == null && old.Lobby.FreeForAll == null && old.Match.FreeForAll == null && old.EmptyMatchDeadline == null, "Missing fields use defaults");
	}

	private static SavedSession Session(LobbyState state) => new() { Lobby = state.Save() };

	private static LobbyState Reload(LobbyState state)
	{
		var restored = new LobbyState();
		restored.Restore(HotReload.Decode(HotReload.Encode(Session(state))).Lobby);
		return restored;
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception($"Hot reload test failed: {message}");
	}
}
