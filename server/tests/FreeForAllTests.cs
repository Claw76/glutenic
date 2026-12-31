using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DeadworksManaged.Api;

internal static class FreeForAllTests
{
	public static void Run()
	{
		LootboxCatalog.Use(LootboxTests.Synthetic);
		TestSettings();
		TestLobby();
		TestPlayers();
		TestReconnectAndMayhem();
		TestSpots();
		TestUi();
		Console.WriteLine("Passed Free For All tests.");
	}

	private static void TestSettings()
	{
		var match = new MatchSettings(MatchTarget.Midtown, FreeForAll: new());
		Assert(match is { Title: "Free For All", EveryoneAlone: true, UsesDraft: false, FreeForAll.KillLimit: 15 }
			&& match.StartBlockerFor(true) == null, "Runs on Midtown");
		Assert((match with { Lootboxes = new(), Mayhem = new() }).StartBlockerFor(true) == null, "Allows Lootboxes and Mayhem");
		Assert((match with { BattleRoyale = new() }).StartBlockerFor(true) != null, "Refuse Battle Royale at the same time");
		foreach (var target in new[] { MatchTarget.Brawl, MatchTarget.Harbor })
			Assert((match with { Target = target }).StartBlockerFor(true)!.Contains("Midtown"), $"Refuse {target.MapName} {target.Rules}");
		foreach (var (limit, ok) in new[] { (-1, false), (0, false), (1, true), (99, true), (100, false) })
			Assert(new LobbyState().TryConfigure(match with { FreeForAll = new(limit) }, out _) == ok, $"Kill limit {limit}");
		Assert(FreeForAllPolicy.Goal(new(1)) == "First to 1 kill" && FreeForAllPolicy.Goal(new(15)) == "First to 15 kills", "Goal");
		Assert(new LobbyState().Settings.FreeForAll == null, "Off by default");
	}

	private static void TestLobby()
	{
		long now = 0;
		var lobby = new LobbyState { Now = () => now };
		Assert(lobby.TryEnableFreeForAll(7, out string message) && message.Contains("First to 7 kills")
			&& lobby.Settings == new MatchSettings(MatchTarget.Midtown, FreeForAll: new(7)), "Switches Street Brawl to Midtown");
		Assert(!lobby.TryEnableFreeForAll(0, out string low) && low.Contains("between 1 and 99") && lobby.Settings.FreeForAll!.KillLimit == 7,
			"A wrong limit changes nothing");
		Assert(lobby.TryEnableLootboxes(LootPool.Random, BoxLayout.Tier, out _) && lobby.Settings is { FreeForAll: not null, Lootboxes: not null },
			"Combines with Lootboxes");
		Assert(lobby.TryEnableBattleRoyale(out _) && lobby.Settings.FreeForAll == null, "Battle Royale replaces it");
		Assert(lobby.TryEnableFreeForAll(3, out _) && lobby.Settings.BattleRoyale == null, "It replaces Battle Royale");
		Assert(lobby.BuildTextSummary().Contains("Free For All: ON"), "Summary");
		var preset = lobby.SaveSettings();
		Assert(new LobbyState() is var other && other.TryLoadPreset(preset, out _) && other.Settings == lobby.Settings, "Presets keep it");
		preset.FreeForAll = new(500);
		Assert(!other.TryLoadPreset(preset, out _), "Refuse a preset with a wrong limit");

		lobby.AddOrUpdateMember(0, 100, "A", false, 0);
		lobby.AddOrUpdateMember(1, 101, "B", false, 0);
		lobby.TryJoinTeam(0, LobbyTeam.Sapphire, -1, out _);
		lobby.TrySelectHero(0, Heroes.Haze, out _);
		Assert(lobby.CanStartMatch(out string ready), ready);
		lobby.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(!lobby.TryEnableFreeForAll(5, out string locked) && locked.Contains("locked"), "Locked after the start");
		lobby.TryTransition(LobbyEvent.MatchStarted, out _);
		Assert(lobby.TryLateJoin(1, LobbyTeam.Amber, Heroes.Haze, out _), "Allows late joins");

		// The engine team of someone who reconnects no longer says which side they were on.
		lobby.RemoveMember(0);
		var back = lobby.AddOrUpdateMember(4, 100, "A", false, 0);
		Assert(!back.IsAssigned && lobby.TryRestoreSide(back, SoloTeams.For(3)) && back.Team == LobbyTeam.Sapphire, "Returns to the same side");
		var stranger = lobby.AddOrUpdateMember(5, 105, "C", false, 0);
		Assert(lobby.TryRestoreSide(stranger, 3) && stranger.Team == LobbyTeam.Sapphire, "Normal teams stay as they are");
		now += LobbyState.PlaceMs; // Places from before are free again.
		for (int slot = 6; slot < 10; slot++)
		{
			lobby.AddOrUpdateMember(slot, 100 + (ulong)slot, "D", false, 0);
			lobby.TryJoinTeam(slot, LobbyTeam.Sapphire, -1, out _);
		}
		lobby.RemoveMember(4);
		now += LobbyState.PlaceMs;
		lobby.AddOrUpdateMember(10, 110, "E", false, 0);
		lobby.TryJoinTeam(10, LobbyTeam.Sapphire, -1, out _);
		back = lobby.AddOrUpdateMember(4, 100, "A", false, 0);
		Assert(lobby.TryRestoreSide(back, SoloTeams.For(3)) && back.Team == LobbyTeam.Amber, "Uses the other side when full");
	}

	private static void TestPlayers()
	{
		var state = new FreeForAllState(2);
		var all = Enumerable.Range(1, SoloTeams.Count).Select(i => (ulong)i).ToHashSet();
		foreach (ulong key in all)
			state.Join(key, $"P{key}", all);
		Assert(state.Players.Select(p => p.Team).Distinct().Count() == SoloTeams.Count && state.Players.All(p => p.Team >= SoloTeams.First),
			"Everyone in a full match has a team of their own");
		Assert(state.Join(3, "P3", all) == state.Find(3) && state.Players.Count == SoloTeams.Count, "Joining again changes nothing");
		bool refused = false;
		try { state.Join(50, "Late", all); }
		catch (InvalidOperationException) { refused = true; }
		Assert(refused, "Never shares a team");

		Assert(state.RecordKill(3, 3) == null && state.RecordKill(50, 3) == null && state.RecordKill(3, 50) == null, "Only kills between players count");
		Assert(state.RecordKill(3, 4) is { Score: 1 } && state.Winner == null, "First kill");
		int team = state.Find(3)!.Team;
		all.Remove(3);
		all.Add(50);
		Assert(state.Join(50, "Late", all).Team == team && state.Find(3) is { Team: 0, Score: 1 }, "A late joiner gets the team of someone who left");
		all.Remove(7);
		all.Add(3);
		Assert(state.Join(3, "P3", all) is { Score: 1, Team: not 0 } returned && state.Players.Count(p => p.Team == returned.Team) == 1,
			"A returning player keeps the score");

		var restored = new FreeForAllState(2);
		restored.Restore(state.Players);
		Assert(restored.RecordKill(3, 4) is { Score: 2 } && restored.Winner?.Key == 3 && restored.Leaderboard.First().Key == 3, "The limit wins");
		Assert(restored.RecordKill(4, 3) == null && restored.Winner?.Key == 3, "Later kills do not count");
	}

	private static void TestReconnectAndMayhem()
	{
		var lobby = new LobbyState();
		Assert(lobby.TryEnableFreeForAll(4, out _) && lobby.TrySetMayhemEnabled(true, out _), "Enable Free For All with Mayhem");
		var ana = lobby.AddOrUpdateMember(0, 101, "Ana", false, 0);
		Assert(lobby.TryJoinTeam(0, LobbyTeam.Sapphire, 2, out _) && lobby.TrySelectHero(0, Heroes.Haze, out _), "Seat Ana");
		Assert(lobby.EditOverride("sapphire", "fire", "2x", out _) && lobby.EditOverride("#0", "reload", "2x", out _),
			"Set side and player Mayhem overrides");
		var expected = lobby.ResolveMayhem(ana.Team, ana);
		Assert(expected.FireRate == 2 && expected.ReloadSpeed == 2, "Side and player overrides combine");
		Assert(lobby.TryTransition(LobbyEvent.MatchStarted, out _), "Match starts");

		// The real reconnect path: remove stores the side, AddOrUpdateMember reads it back,
		// and TrackPlayingTeam passes the engine's solo team to TryRestoreSide.
		Assert(lobby.RemoveMember(0), "Disconnect Ana");
		var sameSlot = lobby.AddOrUpdateMember(0, 101, "Ana", false, 10);
		Assert(!sameSlot.IsAssigned && sameSlot.PreviousTeam == LobbyTeam.Sapphire && sameSlot.Hero == Heroes.Haze,
			"Reconnect remembers the side and hero");
		Assert(lobby.TryRestoreSide(sameSlot, SoloTeams.For(3)) && sameSlot.Team == LobbyTeam.Sapphire && sameSlot.IsReady,
			"Reconnect restores the same side");
		Assert(lobby.ResolveMayhem(sameSlot.Team, sameSlot) == expected, "Reconnect keeps Mayhem overrides");

		Assert(lobby.RemoveMember(0), "Disconnect again");
		var moved = lobby.AddOrUpdateMember(7, 101, "Ana", false, 20);
		Assert(moved.PreviousTeam == LobbyTeam.Sapphire && moved.Hero == Heroes.Haze && !moved.IsAssigned,
			"Second reconnect remembers the side after a slot change");
		Assert(lobby.TryRestoreSide(moved, SoloTeams.For(2)) && moved.Team == LobbyTeam.Sapphire, "Second reconnect restores the kept side");
		Assert(lobby.ResolveMayhem(moved.Team, moved) == expected, "Mayhem override follows the player");

		// Even if a reconnecting engine controller briefly reports a lobby side, FFA keeps the saved side.
		Assert(lobby.RemoveMember(7), "Disconnect before engine-side reconnect");
		var misreported = lobby.AddOrUpdateMember(9, 101, "Ana", false, 30);
		Assert(misreported.PreviousTeam == LobbyTeam.Sapphire && lobby.TryRestoreSide(misreported, 2)
			&& misreported.Team == LobbyTeam.Sapphire, "A remembered side wins over a lobby-side engine number in FFA");
		Assert(lobby.ResolveMayhem(misreported.Team, misreported) == expected, "Mayhem overrides still apply");
	}

	private static void TestSpots()
	{
		var spots = new Vector3[] { new(0, 0, 0), new(100, 0, 0), new(200, 0, 0) };
		Assert(FreeForAllPolicy.SafestSpot(spots, [new(0, 0, 0), new(110, 0, 0)]) == 2, "The nearest enemy decides");
		Assert(FreeForAllPolicy.SafestSpot(spots, []) is >= 0 and < 3, "Nobody else is alive");
	}

	private static void TestUi()
	{
		var lobby = new LobbyState(new MatchSettings(MatchTarget.Midtown, Lootboxes: new(), Mayhem: new(), FreeForAll: new(7)));
		lobby.AddOrUpdateMember(0, 1, "Admin", false, 0);
		var admin = LobbyUi.BuildLobbyTree(lobby, 0, viewerIsAdmin: true);
		Assert(UiTree.HasButton(admin, "btnFreeForAll") && UiTree.HasText(admin, "First to 7 kills (/ffa <number>)"), "Admin controls");
		UiTree.CheckWireBudget(admin, "Free For All admin");
		var guest = LobbyUi.BuildLobbyTree(lobby, 0);
		Assert(!UiTree.HasButton(guest, "btnFreeForAll") && UiTree.HasText(guest, "Game Mode - Free For All")
			&& UiTree.HasText(guest, "First to 7 kills") && !UiTree.HasText(guest, "/ffa"), "Guests only see the rules");
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception($"Free For All test failed: {message}");
	}
}
