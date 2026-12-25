using System;
using System.Collections.Generic;
using System.Linq;
using DeadworksManaged.Api;

internal static class BattleRoyaleTests
{
	public static void Run()
	{
		LootboxCatalog.Use(LootboxTests.Synthetic);
		TestSettings();
		TestLobby();
		TestSurvivors();
		TestCrates();
		TestSoloTeams();
		TestUi();
		Console.WriteLine("Passed Battle Royale tests.");
	}

	private static void TestSettings()
	{
		var royale = new MatchSettings(MatchTarget.Midtown, BattleRoyale: new());
		Assert(royale.Title == "Battle Royale" && !royale.UsesDraft && royale.StartBlockerFor(true) == null, "Runs on Midtown");
		Assert((royale with { Lootboxes = new() }).StartBlockerFor(true)!.Contains("Lootboxes"), "Refuse Lootboxes");
		foreach (var target in new[] { MatchTarget.Brawl, MatchTarget.Harbor })
			Assert((royale with { Target = target }).StartBlockerFor(true)!.Contains("Midtown"), $"Refuse {target.MapName} {target.Rules}");
		Assert(new LobbyState().Settings.BattleRoyale == null, "Off by default");
	}

	private static void TestLobby()
	{
		var lobby = new LobbyState();
		Assert(lobby.TryEnableBattleRoyale(out string message) && message.Contains("last survivor") && message.Contains("no shrinking circle"),
			"The message explains the rules");
		Assert(lobby.Settings == new MatchSettings(MatchTarget.Midtown, BattleRoyale: new()), "Switches Street Brawl to Midtown");
		Assert(lobby.TrySetMayhemEnabled(true, out _) && lobby.TryEnableLootboxes(LootPool.Random, BoxLayout.Tier, out _)
			&& lobby.Settings is { BattleRoyale: null, Lootboxes: not null, Mayhem: not null }, "Lootboxes replace it and keep Mayhem");
		Assert(lobby.TryEnableBattleRoyale(out _) && lobby.Settings is { Lootboxes: null, Mayhem: not null }, "It replaces Lootboxes and keeps Mayhem");
		Assert(lobby.BuildTextSummary().Contains("Battle Royale: ON"), "Summary");

		for (int slot = 0; slot < 3; slot++)
		{
			lobby.AddOrUpdateMember(slot, 100 + (ulong)slot, $"P{slot}", false, 0);
			lobby.TrySelectHero(slot, Heroes.Haze, out _);
		}
		lobby.TryJoinTeam(0, LobbyTeam.Amber, -1, out _);
		Assert(!lobby.CanStartMatch(out string alone) && alone.Contains("two players"), "One player cannot fight");
		lobby.TryJoinTeam(1, LobbyTeam.Amber, -1, out _);
		Assert(lobby.CanStartMatch(out string ready), ready);

		LootboxCatalog.Use([]);
		Assert(!lobby.CanStartMatch(out string noItems) && noItems.Contains("item data"), "Refuse without item data");
		LootboxCatalog.Use(LootboxTests.Synthetic);

		lobby.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(!lobby.TryEnableBattleRoyale(out string locked) && locked.Contains("locked"), "Locked after the start");
		lobby.TryTransition(LobbyEvent.MatchStarted, out _);
		Assert(!lobby.TryLateJoin(2, LobbyTeam.Amber, Heroes.Haze, out string late) && late == LobbyState.NoLateJoin
			&& !lobby.GetMember(2)!.IsAssigned, "Refuse late joins");
	}

	private static void TestSurvivors()
	{
		var state = new BattleRoyaleState();
		Assert(!state.Start([]) && !state.Started && !state.Finished && state.Observe(Keys()).Count == 0, "Needs players");
		Assert(state.Start([new(1, 2, "A"), new(2, 3, "B"), new(3, 2, "C"), new(2, 3, "Duplicate")])
			&& state.Entrants.Count == 3 && !state.Start([new(4, 2, "D")]), "Starts once, one entry for each player");
		Assert(state.Observe(Keys(1, 2, 3)).Count == 0 && !state.Finished && state.Winner == null, "Everyone alive");
		Assert(state.Observe(Keys(1, 3)).Single().Key == 2 && state.IsEliminated(2) && !state.Finished, "One death");
		Assert(state.Observe(Keys(1, 2, 3)).Count == 0 && state.IsEliminated(2), "Nobody returns");
		Assert(state.Observe(Keys(2, 3)).Single().Key == 1 && state.Finished && state.Winner is { Key: 3, Team: 2 }, "Last survivor wins");
		Assert(state.Observe(Keys()).Count == 0 && state.Winner?.Key == 3, "The result stays");

		var draw = new BattleRoyaleState();
		draw.Start([new(1, 2, "A"), new(2, 3, "B")]);
		Assert(draw.Observe(Keys()).Count == 2 && draw.Finished && draw.Winner == null, "Simultaneous deaths are a draw");
	}

	private static HashSet<ulong> Keys(params ulong[] keys) => [.. keys];

	private static void TestCrates()
	{
		Assert(BattleRoyalePolicy.IsToughCrate("citadel_breakable_prop_tough_crate")
			&& BattleRoyalePolicy.IsToughCrate("citadel_breakable_prop_tough_crate_xmaspresent")
			&& !BattleRoyalePolicy.IsToughCrate("citadel_breakable_prop_wooden_crate") && !BattleRoyalePolicy.IsToughCrate(null), "Only Tough Crates count");
		Assert(BattleRoyalePolicy.PlayerKey(76, 3) == 76 && BattleRoyalePolicy.PlayerKey(0, 3) != BattleRoyalePolicy.PlayerKey(0, 4),
			"Bots differ by slot");

		const int slots = LootboxCatalog.DefaultItemSlots;
		var haze = BattleRoyalePolicy.EligibleItems(Heroes.Haze, [], slots);
		Assert(haze.Select(i => i.Tier).Distinct().Order().SequenceEqual([1, 2, 3, 4]) && haze.All(i => !i.RequiresStreetBrawl), "Ordinary items");
		Assert(haze.All(i => i.Name != "upgrade_test_charged")
			&& BattleRoyalePolicy.EligibleItems(Heroes.Wraith, [], slots).Any(i => i.Name == "upgrade_test_charged"), "Charge items need charges");
		Assert(haze.Any(i => i.Name == "upgrade_test_some_heroes")
			&& BattleRoyalePolicy.EligibleItems(Heroes.Necro, [], slots).All(i => i.Name != "upgrade_test_some_heroes"), "Hero limits apply");
		Assert(BattleRoyalePolicy.EligibleItems(Heroes.Haze, [haze[0].Name], slots).All(i => i.Name != haze[0].Name), "No duplicates");
		Assert(BattleRoyalePolicy.TryPickItem(Heroes.Haze, [], slots, new Random(7), out var item, out _) && haze.Contains(item), "Picks an item");
		Assert(!BattleRoyalePolicy.TryPickItem(Heroes.Haze, ["a", "b"], 2, new Random(1), out _, out string full)
			&& full.Contains("full"), "Refuse a full inventory");
		Assert(!BattleRoyalePolicy.TryPickItem(Heroes.Haze, [.. haze.Select(i => i.Name)], 500, new Random(1), out _, out string none)
			&& none.Contains("No eligible"), "Refuse when every item is owned");
	}

	private static void TestSoloTeams()
	{
		int players = MatchTarget.Midtown.TeamSize * 2;
		var teams = Enumerable.Range(0, players).Select(SoloTeams.For).ToList();
		Assert(teams.Distinct().Count() == players && teams.All(t => t > 4), "Everyone in a full lobby has a team of their own");
		Assert(teams.All(SoloTeams.IsPlaying) && SoloTeams.IsPlaying(2) && SoloTeams.IsPlaying(3)
			&& new[] { 0, 1, 4, players + SoloTeams.First }.All(t => !SoloTeams.IsPlaying(t)), "Playing teams");
		Assert(BattleRoyalePolicy.IsObjective("npc_boss_tier3") && !BattleRoyalePolicy.IsObjective("npc_trooper_neutral")
			&& !BattleRoyalePolicy.IsObjective("player") && !BattleRoyalePolicy.IsObjective(null), "Neutral camps stay");
		var state = new BattleRoyaleState();
		state.Start([new(7, SoloTeams.For(0), "A")]);
		Assert(state.Find(7)?.Team == SoloTeams.First && state.Find(8) == null, "Finds a player");
	}

	private static void TestUi()
	{
		var lobby = new LobbyState(new MatchSettings(MatchTarget.Midtown, BattleRoyale: new()));
		lobby.AddOrUpdateMember(0, 1, "Admin", false, 0);
		var admin = LobbyUi.BuildLobbyTree(lobby, 0, viewerIsAdmin: true);
		Assert(UiTree.HasButton(admin, "btnBattleRoyale") && UiTree.HasText(admin, "Last survivor")
			&& !UiTree.HasButton(admin, "btnLootboxesEnable"), "Admin controls");
		UiTree.CheckWireBudget(admin, "Battle Royale admin");
		var guest = LobbyUi.BuildLobbyTree(lobby, 0);
		Assert(!UiTree.HasButton(guest, "btnBattleRoyale") && UiTree.HasText(guest, "Game Mode - Battle Royale")
			&& UiTree.HasText(guest, "Last survivor"), "Guests only see the rules");
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception($"Battle Royale test failed: {message}");
	}
}
