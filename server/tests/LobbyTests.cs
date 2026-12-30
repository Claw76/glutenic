using System;
using System.Linq;
using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;

public static class LobbyTests
{
	public static void RunAll()
	{
		TestTeamCapAndRowAssignment();
		TestReloadAndLateJoin();
		TestReconnectDuringMatch();
		TestReconnectInNextLobby();
		TestMayhemInheritance();
		TestControlAndCorruption();
		TestMatchConfiguration();
		TestSixPlayerTeams();
		TestDuplicateHeroesAndReadyLogic();
		TestSwapTeams();
		TestRandomizeTeams();
		TestShuffleWithinTeams();
		TestHeroLookup();
		TestHost();
		TestHostHandover();
		TestSourceOffer();
		TestLastHumanDisconnect();
		TestEmptyMatchWait();
		TestExplicitLifecycleTransitions();
		TestGameStatePolicy();
		TestTeamVariantPresetsAndAdminUi();
		TestHarborAvailabilityAndSelection();
		TestPanoramaUiTreesBuildCleanly();
		Console.WriteLine("Passed all LobbyState & LobbyHeroes tests.");
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception("LobbyTest failed: " + message);
	}

	private static void TestReloadAndLateJoin()
	{
		var state = new LobbyState();
		var member = state.AddOrUpdateMember(1, 101, "Returning", false, 0);
		state.TryJoinTeam(1, LobbyTeam.Sapphire, 3, out _);
		state.TrySelectHero(1, Heroes.Haze, out _);
		member.HeroBeforePicker = 1;
		state.TrySetMayhemEnabled(true, out _);
		state.EditOverride("#1", "fire", "2x", out _);
		state.SaveRoster();
		state.RemoveMember(1);
		state.ClearAll(keepRoster: true);
		Assert(state.AddOrUpdateMember(1, 102, "Different", false, 0).Team == LobbyTeam.Unassigned,
			"Slot reuse never inherits a roster entry");
		var returned = state.AddOrUpdateMember(4, 101, "Returning", false, 1);
		Assert(returned.Team == LobbyTeam.Sapphire && returned.TeamRow == 3 && returned.Hero == Heroes.Haze
			&& returned.IsReady && !returned.HasBootstrap && state.TargetSettings("#4").FireRate == 2,
			"Reload restores picks and overrides without stale picker or bootstrap");
		state.TryJoinTeam(1, LobbyTeam.Spectator, -1, out _);
		Assert(!state.TryLateJoin(1, LobbyTeam.Amber, Heroes.Haze, out _), "No late join before match");
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		Assert(state.TryLateJoin(1, LobbyTeam.Amber, Heroes.Haze, out _) &&
			!state.TryLateJoin(1, LobbyTeam.Sapphire, Heroes.Haze, out _), "Spectators can join once");
		for (int i = 10; i < 14; i++)
			state.AddOrUpdateMember(i, (ulong)i, "Spectator", false, 0);
		for (int i = 10; i < 13; i++)
			Assert(state.TryLateJoin(i, LobbyTeam.Amber, Heroes.Haze, out _), "Fill Amber");
		Assert(!state.TryLateJoin(13, LobbyTeam.Amber, Heroes.Haze, out _) &&
			state.TryLateJoin(13, LobbyTeam.Sapphire, Heroes.Haze, out _), "Full team rejection leaves other team open");
	}

	private static long _now;

	/// <summary>A started match: Ana (slot 0, joined first) on Amber, Ben on Sapphire and a bot.</summary>
	private static LobbyState MatchWithOverrides()
	{
		_now = 0;
		var state = new LobbyState { Now = () => _now };
		state.TrySetMayhemEnabled(true, out _);
		state.AddOrUpdateMember(0, 101, "Ana", false, 10);
		state.AddOrUpdateMember(1, 102, "Ben", false, 20);
		state.AddOrUpdateMember(2, 1, "Bot", true, 5);
		state.TryJoinTeam(0, LobbyTeam.Amber, 1, out _);
		state.TryJoinTeam(1, LobbyTeam.Sapphire, 2, out _);
		state.TrySelectHero(0, Heroes.Haze, out _);
		state.TrySelectHero(1, Heroes.Haze, out _);
		state.EditOverride("#0", "fire", "3x", out _);
		state.EditOverride("#2", "fire", "3x", out _);
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		return state;
	}

	private static void TestReconnectDuringMatch()
	{
		var state = MatchWithOverrides();
		double shared = state.Mayhem.FireRate;
		bool Hosts(int slot, params int[] admins) => state.IsHost(slot, admins.Contains);

		foreach (int slot in new[] { 0, 3 })
		{
			Assert(state.RemoveMember(0), "Leave");
			Assert(Hosts(1) && Hosts(1, 1), "The next player hosts meanwhile");
			var back = state.AddOrUpdateMember(slot, 101, "Ana", false, 90);
			Assert(back is { ConnectedAtTicks: 10, Hero: Heroes.Haze, Team: LobbyTeam.Unassigned, TeamRow: -1 }
				&& state.TargetSettings($"#{slot}").FireRate == 3, $"Restore in slot {slot}, the engine picks the team");
			Assert(Hosts(slot) && !Hosts(1), "Seniority gives the host role back");
			Assert(Hosts(1, 1) && !Hosts(slot, 1), "A connected admin keeps it");
		}

		state.RemoveMember(3);
		_now += LobbyState.PlaceMs;
		var other = state.AddOrUpdateMember(3, 103, "Cleo", false, 91);
		Assert(other is { ConnectedAtTicks: 91, Hero: null, Team: LobbyTeam.Unassigned }
			&& state.TargetSettings("#3").FireRate == shared, "A reused slot inherits nothing");

		// Ana came back without her place before, so nobody keeps one for her.
		foreach (int i in new[] { 4, 5, 6, 7 })
		{
			state.AddOrUpdateMember(i, (ulong)i + 100, "Filler", false, 92);
			if (state.FreePlace(LobbyTeam.Amber) is { } place)
				state.DropPlace(place);
			Assert(state.TryLateJoin(i, LobbyTeam.Amber, Heroes.Haze, out string reason), "Fill Amber while Ana is away: " + reason);
			_now += LobbyState.PlaceMs;
		}
		var late = state.AddOrUpdateMember(8, 101, "Ana", false, 93);
		Assert(!late.IsAssigned && !state.TryJoinTeam(8, LobbyTeam.Amber, 1, out _)
			&& state.GetTeamSlots(LobbyTeam.Amber).All(m => m != null && m != late), "Nobody loses a row to a returning player");

		state.RemoveMember(2);
		state.AddOrUpdateMember(9, 1, "Bot", true, 94);
		state.AddOrUpdateMember(10, 0, "Unknown", false, 94);
		state.RemoveMember(10);
		Assert(state.TargetSettings("#9").FireRate == shared && state.Save().Returning.Count == 0, "Bots and unknown IDs are not remembered");

		// A disconnect can also come while the match is starting or after it ends.
		state = MatchWithOverrides();
		state.TryTransition(LobbyEvent.MapStartup, out _);
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		state.RemoveMember(0);
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		Assert(state.AddOrUpdateMember(4, 101, "Ana", false, 90).ConnectedAtTicks == 10, "Remembered from Starting");
		state.TryTransition(LobbyEvent.MatchEnded, out _);
		state.RemoveMember(4);
		Assert(state.AddOrUpdateMember(5, 101, "Ana", false, 91).ConnectedAtTicks == 10, "Remembered after the match");
	}

	private static void TestReconnectInNextLobby()
	{
		// The map change after a match: save the roster, disconnect everyone, load the lobby.
		static void Reload(LobbyState state)
		{
			state.SaveRoster();
			foreach (var member in state.Members.ToList())
				state.RemoveMember(member.Slot);
			state.ClearAll(keepRoster: true);
			state.TryTransition(LobbyEvent.MapStartup, out _);
		}

		var state = MatchWithOverrides();
		state.RemoveMember(0);
		_now += LobbyState.PlaceMs;
		Reload(state);
		var ben = state.AddOrUpdateMember(5, 102, "Ben", false, 90);
		Assert(ben is { Team: LobbyTeam.Sapphire, TeamRow: 2, Hero: Heroes.Haze, ConnectedAtTicks: 20 },
			"Players present at the reload keep their places");
		Reload(state); // Reload Map from the lobby.
		var ana = state.AddOrUpdateMember(6, 101, "Ana", false, 91);
		Assert(ana is { Team: LobbyTeam.Unassigned, Hero: null, ConnectedAtTicks: 10 }
			&& state.TargetSettings("#6").FireRate == 3, "Someone who dropped out keeps overrides and seniority only");

		state = MatchWithOverrides();
		state.RemoveMember(0);
		_now += LobbyState.PlaceMs;
		Reload(state);
		_now += LobbyState.PlaceMs;
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(state.Save().Returning.Count == 0, "The next match forgets everyone");
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		Assert(state.AddOrUpdateMember(0, 101, "Ana", false, 92) is { ConnectedAtTicks: 92, MayhemOverrides.Count: 0 },
			"Old data does not return");
	}

	private static void TestMayhemInheritance()
	{
		var state = new LobbyState();
		state.AddOrUpdateMember(1, 1, "Alice", false, 0);
		state.TryJoinTeam(1, LobbyTeam.Amber, -1, out _);
		state.TrySetMayhemEnabled(true, out _);
		Assert(state.EditOverride("amber", "fire", "2x", out _) &&
			state.EditOverride("amber", "reload", "2x", out _) &&
			state.EditOverride("#1", "fire", "3x", out _), "Override player and team");
		state.TrySetMayhemValue("charge", 3, out _);
		Assert(state.TargetSettings("#1") is { FireRate: 3, ReloadSpeed: 2, ChargeSpeed: 3 }
			&& state.TargetSettings("sapphire").FireRate == state.Mayhem.FireRate, "Inherit per field");
		var viewer = state.GetMember(1)!;
		state.CycleMayhemTarget(viewer);
		Assert(viewer.MayhemTarget == "amber", "Admin selects team");
		state.CycleMayhemTarget(viewer);
		state.CycleMayhemTarget(viewer);
		Assert(viewer.MayhemTarget == "#1", "Admin selects player");
		state.TryApplyVariantPreset("vanilla", out _);
		var admin = LobbyUi.BuildLobbyTree(state, 1, true);
		var guest = LobbyUi.BuildLobbyTree(state, 1);
		foreach (string id in new[] { "btnMayhemTarget", "inherit_fire", "rule_rare", "rule_cc" })
			Assert(UiTree.HasButton(admin, id) && !UiTree.HasButton(guest, id), $"Admin-only control: {id}");
		Assert(!UiTree.HasButton(admin, "inherit_reload"), "Only player overrides get a player reset");
		UiTree.CheckWireBudget(admin, "Vanilla with scoped Mayhem and protection controls");
		state.EditOverride("#1", "fire", "inherit", out _);
		Assert(state.TargetSettings("#1").FireRate == 2, "Remove override");
		state.TryJoinTeam(1, LobbyTeam.Sapphire, -1, out _);
		Assert(state.TargetSettings("#1") == state.Mayhem, "Team changes recompute inherited values");
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(!state.EditOverride("amber", "reset", "", out _) && !state.TryToggleRule("cc"), "Match locks overrides");
	}

	private sealed class Rolls : Random
	{
		public int Count;
		public override int Next(int maxValue) => Count++;
	}

	private static void TestControlAndCorruption()
	{
		var state = new LobbyState();
		Assert(!state.CcProtection && !state.RareCorruption && !state.TryToggleRule("rare"), "Optional rules off");
		Assert(state.ChristmasBroker && state.TryToggleRule("christmas") && !state.ChristmasBroker,
			"Christmas Broker defaults on and can be disabled independently");
		Assert(state.TryToggleRule("christmas") && state.ChristmasBroker, "Re-enable Christmas Broker");
		state.TryApplyVariantPreset("vanilla", out _);
		Assert(state.TryToggleRule("rare") && state.TryToggleRule("cc"), "Toggle rare rewards and guard");
		var rolls = new CorruptionRolls();
		var rng = new Rolls();
		for (uint handle = 1; handle <= 100; handle++)
			for (int tick = 0; tick < 3; tick++)
				Assert(rolls.Won(handle, rng) == (handle <= 5), "Exactly 5% threshold, stable per item");
		Assert(rng.Count == 100, "One roll per grant");
		var guard = new ControlWindow();
		Assert(!guard.Sample(0, true) && !guard.Sample(3, false) && !guard.Sample(7, true)
			&& guard.Sample(8, true), "Accumulate separate disables");
		Assert(!guard.Sample(9, true) && !guard.Sample(10, true) && !guard.Sample(13.9f, true)
			&& guard.Sample(14, true), "Ignore immunity time and reset spent window");
		guard = new ControlWindow();
		Assert(!guard.Sample(0, true) && !guard.Sample(3, false) && !guard.Sample(8, true)
			&& !guard.Sample(10, true) && guard.Sample(12, true), "Clip expired control time");
	}

	/// <summary>Adds a human and optionally seats them and picks their hero.</summary>
	private static LobbyMember Seat(LobbyState state, int slot, LobbyTeam team = LobbyTeam.Unassigned, int row = -1, Heroes? hero = null)
	{
		var member = state.AddOrUpdateMember(slot, (ulong)slot + 100, $"P{slot}", false, 0);
		if (team != LobbyTeam.Unassigned)
			Assert(state.TryJoinTeam(slot, team, row, out string reason), $"Seat {slot} on {team}: {reason}");
		if (hero is { } pick)
			Assert(state.TrySelectHero(slot, pick, out _), $"Pick {pick} for {slot}");
		return member;
	}

	private static int Count(LobbyState state, LobbyTeam team) => state.GetTeamSlots(team).Count(m => m != null);

	private static void TestTeamCapAndRowAssignment()
	{
		var state = new LobbyState();
		for (int i = 0; i < 4; i++)
			Seat(state, i, LobbyTeam.Amber, i);
		Seat(state, 4);
		Assert(!state.TryJoinTeam(4, LobbyTeam.Amber, -1, out string full) && full.Contains("4/4"), "Reject a fifth player");
		foreach (int row in new[] { 2, 0 })
		{
			Assert(state.TryJoinTeam(4, LobbyTeam.Sapphire, row, out _), $"Move to row {row}");
			Assert(state.GetTeamSlots(LobbyTeam.Sapphire)[row]?.Slot == 4 && Count(state, LobbyTeam.Sapphire) == 1,
				"Take the preferred row and vacate the old one");
		}
	}

	private static void TestMatchConfiguration()
	{
		var normal = new MatchSettings(MatchTarget.Midtown);
		var brawl = new MatchSettings(MatchTarget.Brawl);
		var state = new LobbyState();
		Assert(state.TryConfigure(normal, out _), "Switch lobby to Normal");
		Assert(!state.TryApplyVariantPreset("corrupted", out _), "No Brawl preset in Normal");
		Assert(!state.CycleTeamVariant(LobbyTeam.Amber, out _), "No Brawl toggles in Normal");
		Assert(state.GetTeamVariant(2) == TeamItemVariant.Vanilla, "Normal does not inherit Brawl effects");
		var loot = normal with { Lootboxes = new() };
		Assert(state.TryConfigure(loot, out _) && state.Settings == loot, "Enable Lootboxes in Normal");
		var mayhem = normal with { Mayhem = new() };
		Assert(state.TryConfigure(mayhem, out _) && state.Settings == mayhem, "Enable Mayhem in Normal");
		for (int i = 0; i < 6; i++)
			Seat(state, i, LobbyTeam.Sapphire, i, Heroes.Haze);
		Assert(!state.TryJoinTeam(0, (LobbyTeam)99, -1, out _), "Reject forged team");
		Assert(!state.TryConfigure(brawl, out string reason) && reason.Contains("Sapphire"), "Refuse unsafe shrink");
		Assert(state.Settings == mayhem && state.GetTeamSlots(LobbyTeam.Sapphire)[5]?.Slot == 5 && state.ReadyCount == 6,
			"Failed shrink leaves roster intact");
		state.TryJoinTeam(0, LobbyTeam.Spectator, -1, out _);
		state.TryJoinTeam(1, LobbyTeam.Unassigned, -1, out _);
		Assert(state.TryConfigure(brawl, out _) && state.CanStartMatch(out _), "Compact sparse rows");
		var slots = state.GetTeamSlots(LobbyTeam.Sapphire);
		Assert(slots.Length == 4 && slots[2]?.Slot == 2 && slots[3]?.Slot == 3 && slots.All(m => m?.IsReady == true),
			"Retain legal rows and all assigned picks");
		Assert(!state.TryJoinTeam(1, LobbyTeam.Amber, 5, out _), "Reject stale row after capacity change");
		Assert(state.TryTransition(LobbyEvent.BeginStarting, out _), "Lock lobby");
		Assert(!state.TryConfigure(normal, out _) && !state.TryApplyVariantPreset("enhanced", out _)
			&& !state.SetTeamVariant(LobbyTeam.Amber, TeamItemVariant.Enhanced, out _), "Lock all settings paths");
		state.ClearAll();
		state.TryTransition(LobbyEvent.MapStartup, out _);
		Assert(state.Settings == brawl && state.TryConfigure(normal, out _), "Map startup clears roster and unlocks settings");
	}

	private static void TestSixPlayerTeams()
	{
		var state = new LobbyState(new MatchSettings(MatchTarget.Midtown));
		for (int i = 0; i < 14; i++)
			state.AddOrUpdateMember(i, (ulong)i + 1, $"Spieler遊戲{i}長いプレイヤー名", false, 0);
		state.TryJoinTeam(13, LobbyTeam.Spectator, -1, out _);
		Assert(UiTree.HasId(LobbyUi.BuildLobbyTree(state, 0), "slot_3_5"), "Sixth join button");
		state.RandomizeTeams(new Random(5), out _);
		state.SwapTeams(out _);
		state.ShuffleWithinTeams(new Random(6), out _);
		Assert(state.AssignedCount == 12 && state.GetUnassigned().Count == 1 && state.GetSpectators().Count == 1, "6v6 overflow");
		Assert(!state.TryJoinTeam(state.GetUnassigned()[0].Slot, LobbyTeam.Amber, -1, out var reason) && reason.Contains("6/6"), "Seventh rejected");
		foreach (var member in state.GetAssignedMembers())
			state.TrySelectHero(member.Slot, Heroes.Atlas, out _);
		Assert(state.CanStartMatch(out _) && state.BuildTextSummary().Contains("Normal 6v6")
			&& !state.BuildTextSummary().Contains("Corrupted"), "Normal chat summary");
		var tree = LobbyUi.BuildLobbyTree(state, state.GetAssignedMembers()[0].Slot, viewerIsAdmin: true);
		Assert(UiTree.HasId(tree, "occ_2_5") && UiTree.HasId(tree, "occ_3_5") && !UiTree.HasId(tree, "btnAmberVariant"),
			"Show all twelve rows without draft controls");
		CheckLobbyViews(state, state.GetAssignedMembers()[0].Slot);
	}

	private static void CheckLobbyViews(LobbyState state, int viewer)
	{
		foreach (bool enabled in new[] { false, true })
		{
			Assert(state.TrySetMayhemEnabled(enabled, out _), "Toggle Mayhem for lobby views");
			if (enabled)
				Assert(state.TrySetMayhemValue("charge", 2.75, out _), "Display a custom charge speed");
			foreach (bool admin in new[] { false, true })
			{
				var tree = LobbyUi.BuildLobbyTree(state, viewer, admin, admin);
				string label = $"{state.MaxTeamSize}v{state.MaxTeamSize} {(admin ? "admin" : "player")} Mayhem {(enabled ? "on" : "off")}";
				UiTree.CheckWireBudget(tree, label);
				MayhemTests.CheckControls(tree, state.Settings.Mayhem, admin);
			}
		}
		Assert(state.TrySetMayhemEnabled(false, out _), "Restore base lobby");
	}

	private static void TestDuplicateHeroesAndReadyLogic()
	{
		var state = new LobbyState();
		void Ready(bool expected, string message) => Assert(state.CanStartMatch(out _) == expected, message);

		Ready(false, "Cannot start with nobody assigned");
		Seat(state, 0, LobbyTeam.Amber);
		Seat(state, 1, LobbyTeam.Amber);
		Seat(state, 2, LobbyTeam.Spectator);
		Ready(false, "Cannot start without heroes");
		state.TrySelectHero(0, Heroes.Atlas, out _);
		Ready(false, "Still waiting on one pick");
		Assert(state.TrySelectHero(1, Heroes.Atlas, out _), "Allow duplicate heroes on a team");
		state.GetMember(1)!.HeroBeforePicker = (int)Heroes.Atlas;
		Ready(false, "Wait for Change Hero to finish");
		state.TrySelectHero(1, Heroes.Atlas, out _);
		Ready(true, "Re-selecting the same hero readies again; spectators do not block");
		state.TryClearHero(1, out _);
		Ready(false, "Clearing a hero blocks the start");
		state.TryJoinTeam(1, LobbyTeam.Unassigned, -1, out _);
		Ready(true, "One assigned ready player is enough");
	}

	private static void TestSwapTeams()
	{
		var state = new LobbyState();
		var alice = Seat(state, 0, LobbyTeam.Amber, 1, Heroes.Haze);
		var bob = Seat(state, 1, LobbyTeam.Sapphire, 3, Heroes.Atlas);
		Assert(state.SwapTeams(out _)
			&& alice is { Team: LobbyTeam.Sapphire, TeamRow: 1, Hero: Heroes.Haze }
			&& bob is { Team: LobbyTeam.Amber, TeamRow: 3, Hero: Heroes.Atlas }, "Swap keeps rows and heroes");
	}

	private static void TestRandomizeTeams()
	{
		foreach (var (players, seated) in new[] { (9, 8), (5, 5) })
		{
			var state = new LobbyState();
			for (int i = 0; i < players; i++)
				Seat(state, i);
			var spectator = Seat(state, players, LobbyTeam.Spectator);
			state.TrySelectHero(0, Heroes.Inferno, out _);
			Assert(state.RandomizeTeams(new Random(42), out _), "Randomize");
			int amber = Count(state, LobbyTeam.Amber), sapphire = Count(state, LobbyTeam.Sapphire);
			Assert(amber + sapphire == seated && Math.Abs(amber - sapphire) == seated % 2
				&& state.GetUnassigned().Count == players - seated, $"Split {players} evenly, got {amber}/{sapphire}");
			Assert(spectator.Team == LobbyTeam.Spectator && state.GetMember(0)!.Hero == Heroes.Inferno,
				"Keep spectators and hero picks");
		}
	}

	private static void TestShuffleWithinTeams()
	{
		var state = new LobbyState();
		for (int i = 0; i < 4; i++)
			Seat(state, i, LobbyTeam.Amber, i);
		var sapphire = Seat(state, 4, LobbyTeam.Sapphire, 0);
		Assert(state.ShuffleWithinTeams(new Random(99), out _) && Count(state, LobbyTeam.Amber) == 4
			&& state.GetTeamSlots(LobbyTeam.Amber).All(m => m!.Slot < 4)
			&& sapphire.Team == LobbyTeam.Sapphire, "Shuffle rows without changing teams");
	}

	private static void TestHeroLookup()
	{
		LobbyHeroes.Reset();
		Assert(LobbyHeroes.FindNative("hero_inferno")?.Hero == Heroes.Inferno, "Native internal hero name");
		Assert(LobbyHeroes.FindNative("infer") == null, "Reject partial native picks");
		foreach (var (query, hero) in new (string, Heroes?)[]
		{
			("abrams", Heroes.Atlas), ("grey talon", Heroes.Orion), ("talon", Heroes.Orion), ("mo & krill", Heroes.Krill),
			("hero_inferno", Heroes.Inferno), ("haze", Heroes.Haze), ("notarealhero", null),
		})
			Assert(LobbyHeroes.Find(query)?.Hero == hero, $"Lookup '{query}' -> {hero}");
	}

	private static void TestPanoramaUiTreesBuildCleanly()
	{
		var state = new LobbyState();
		for (int i = 0; i < 8; i++)
			Seat(state, i, i < 4 ? LobbyTeam.Amber : LobbyTeam.Sapphire, i % 4, i < 4 ? Heroes.Atlas : i < 7 ? Heroes.Haze : null);
		Seat(state, 8, LobbyTeam.Spectator);
		Seat(state, 9);

		var lobbyTree = LobbyUi.BuildLobbyTree(state, viewerSlot: 0, viewerIsHost: true);
		var guestTree = LobbyUi.BuildLobbyTree(state, viewerSlot: 0);
		foreach (string id in new[] { "btnSwap", "btnRandomize", "btnShuffle", "btnStartMatch" })
			Assert(UiTree.HasButton(lobbyTree, id) && !UiTree.HasButton(guestTree, id), $"Host-only control: {id}");
		Assert(UiTree.HasId(guestTree, "hostText") && UiTree.HasButton(guestTree, "btnPickHeroBar"), "Guests see who starts and pick heroes");
		CheckLobbyViews(state, 0);
		static bool HasPicker(UINode node) =>
			node is UIButton { Id: "btnSelfPick", ClickEvent: LobbyUi.EvOpenPicker }
			|| node.Children.Any(HasPicker);
		Assert(HasPicker(lobbyTree), "Change Hero must open the native selector");
		state.SetLoadedMatch("dl_midtown", MatchRules.Normal);
		var reloadTree = LobbyUi.BuildLobbyTree(state, viewerSlot: 0, viewerIsAdmin: true, viewerIsHost: true);
		Assert(UiTree.HasButton(reloadTree, "btnStartMatch") && UiTree.HasButton(reloadTree, "rule_warmup"),
			"Start Match also works when the map has to reload first");
		state.SetLoadedMatch("dl_midtown", MatchRules.StreetBrawl);
		state.TryClearHero(0, out _);
		Assert(HasPicker(LobbyUi.BuildLobbyTree(state, 0)), "Ready Up must open the native selector");
	}

	private static void TestSourceOffer()
	{
		const string url = "https://github.com/example/game/tree/0123456789abcdef";
		Assert(SourceCode.Describe(url, "1.0.0+ff").EndsWith("Source of this version: " + url), "Link to the exact source");
		foreach (string bad in new[] { null, "", "not a link", "http://example.com" })
			Assert(SourceCode.Describe(bad, "1.0.0+0123456789abcdef").Contains("(commit 0123456789ab). Ask its host"), $"No link: {bad}");
		Assert(SourceCode.Describe(null, "1.0.0").Contains("own build. Ask"), "No commit");
		Assert(SourceCode.Describe().StartsWith("[Source] "), "This build");
		Assert(UiTree.HasId(LobbyUi.BuildLobbyTree(new LobbyState(), 0), "sourceText"), "The lobby offers the source");
	}

	private static void TestHost()
	{
		var state = new LobbyState();
		string Hosts(params int[] admins) =>
			string.Join(",", Enumerable.Range(0, 5).Where(slot => state.IsHost(slot, admins.Contains)));
		Assert(Hosts() == "", "Nobody hosts an empty lobby");
		state.AddOrUpdateMember(0, 0, "Bot", true, 1);
		state.AddOrUpdateMember(2, 20, "Late", false, 30);
		state.AddOrUpdateMember(3, 30, "First", false, 20);
		Assert(Hosts() == "3", "The first player hosts, never a bot");
		Assert(Hosts(2) == "2", "A connected admin replaces the first player");
		Assert(Hosts(4, 0) == "3", "Absent admins and bots do not count");

		// Players return in any order after a map change.
		state.SaveRoster();
		state.ClearAll(keepRoster: true);
		state.AddOrUpdateMember(1, 20, "Late", false, 40);
		state.AddOrUpdateMember(4, 30, "First", false, 50);
		Assert(Hosts() == "4", "The host stays the same after a map change");
		state.RemoveMember(4);
		Assert(Hosts() == "1", "The next player takes over");
	}

	private static void TestHostHandover()
	{
		var state = new LobbyState();
		static bool NoAdmin(int slot) => false;
		string Host(Func<int, bool> isAdmin = null) => string.Join(",",
			state.Members.Where(m => state.IsHost(m.Slot, isAdmin ?? NoAdmin)).Select(m => m.Name));
		void Refused(string query, string expected, Func<int, bool> isAdmin = null)
		{
			string before = Host(isAdmin);
			Assert(!state.TryHandOverHost(query, isAdmin ?? NoAdmin, out string message) && message.Contains(expected)
				&& Host(isAdmin) == before, $"/host {query} is refused with '{expected}', got '{message}'");
		}
		void HandOver(string query, string name) =>
			Assert(state.TryHandOverHost(query, NoAdmin, out string message) && message.Contains(name) && Host() == name, message);

		Assert(state.DescribeHost(NoAdmin).Contains("no lobby host"), "An empty lobby has no host");
		state.AddOrUpdateMember(0, 0, "Bot Ben", true, 0);
		state.AddOrUpdateMember(1, 10, "Ana", false, 1);
		state.AddOrUpdateMember(2, 20, "Anabel", false, 2);
		state.AddOrUpdateMember(3, 30, "Ben Two", false, 3);
		state.AddOrUpdateMember(4, 40, "Annika", false, 4);
		state.AddOrUpdateMember(5, 0, "No ID", false, 5);
		Assert(state.DescribeHost(NoAdmin).Contains("Ana."), "Say who hosts");

		Refused("an", "#1 Ana, #2 Anabel, #4 Annika");
		Refused("zed", "Players: #1 Ana, #2 Anabel, #3 Ben Two, #4 Annika");
		Refused("#9", "Players: ");
		Refused("#", "Players: ");
		Refused("Bot Ben", "Bots");
		Refused("#0", "Bots");
		Refused("ANA", "already");
		Refused("no id", "no Steam ID");
		// Admins stay hosts, and the reason says why a handover would do nothing.
		Refused("#3", "admin", slot => slot == 4);
		Assert(Host(slot => slot == 4) == "Annika" && state.DescribeHost(slot => slot == 4).Contains("admins host the lobby: Annika"),
			"A connected admin hosts");

		HandOver("ben", "Ben Two"); // The bot's name matches too, but bots do not count.
		HandOver("#2", "Anabel");
		HandOver("ana", "Ana");
		HandOver("Annika", "Annika");
		Assert(state.GetMember(1)!.ConnectedAtTicks == 1 && state.GetMember(4)!.ConnectedAtTicks == 4, "Join times stay");
		Assert(Host(slot => slot == 1) == "Ana" && Host() == "Annika", "An admin overrides the choice only while connected");

		// A rematch disconnects everyone. Players return in other slots and any order.
		void ChangeMap()
		{
			state.SaveRoster();
			foreach (int slot in state.Members.Select(m => m.Slot).ToList())
				state.RemoveMember(slot, mapChange: true);
			state.ClearAll(keepRoster: true);
			state.TryTransition(LobbyEvent.MapStartup, out _);
		}
		ChangeMap();
		state.AddOrUpdateMember(1, 10, "Ana", false, 50);
		Assert(Host() == "Ana", "The old rule applies until the chosen host is back");
		state.AddOrUpdateMember(7, 40, "Annika", false, 60);
		Assert(Host() == "Annika", "The choice survives a rematch");
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		Assert(Host() == "Annika", "The choice survives a match start");

		// Leaving ends the choice, also when the player comes back.
		state.RemoveMember(7);
		Assert(Host() == "Ana", "The old rule applies again");
		state.AddOrUpdateMember(7, 40, "Annika", false, 70);
		Assert(Host() == "Ana", "Reconnecting does not restore the choice");

		// A chosen host who does not return from a map change loses the role with the next match or map.
		foreach (bool start in new[] { true, false })
		{
			HandOver("Annika", "Annika");
			ChangeMap();
			state.AddOrUpdateMember(1, 10, "Ana", false, 80);
			if (start)
				state.TryTransition(LobbyEvent.MatchStarted, out _);
			else
				ChangeMap();
			state.AddOrUpdateMember(1, 10, "Ana", false, 90);
			state.AddOrUpdateMember(7, 40, "Annika", false, 100);
			Assert(Host() == "Ana", $"The choice ends without its player (start={start})");
		}
	}

	private static void TestLastHumanDisconnect()
	{
		var state = new LobbyState();
		state.AddOrUpdateMember(0, 1, "Alice", false, 0);
		state.AddOrUpdateMember(1, 0, "Bot", true, 0);
		Assert(!state.ShouldReloadAfterDisconnect(0), "No lobby reload loop");
		Assert(state.TryTransition(LobbyEvent.MatchStarted, out _), "Start match");
		Assert(!state.ShouldReloadAfterDisconnect(1), "Bot departure");
		Assert(state.ShouldReloadAfterDisconnect(0), "Bots cannot keep a match alive");
		state.AddOrUpdateMember(2, 2, "Bob", false, 0);
		Assert(!state.ShouldReloadAfterDisconnect(0), "Keep match for remaining human");
		state.RemoveMember(0);
		Assert(state.TryTransition(LobbyEvent.MatchEnded, out _), "End match");
		Assert(state.ShouldReloadAfterDisconnect(2), "Last human after match");
	}

	private static void TestEmptyMatchWait()
	{
		const long left = 5000, end = left + EmptyMatchWait.GraceMs;
		EmptyMatchWait Waiting(LobbyPhase phase = LobbyPhase.InMatch)
		{
			var started = new EmptyMatchWait();
			Assert(!started.LastPlayerLeft(phase, left), $"{phase} waits for the player");
			return started;
		}

		var wait = new EmptyMatchWait();
		Assert(!wait.IsOver(long.MaxValue) && !wait.PlayerConnecting(left) && wait.Deadline == null, "Nothing to wait for");
		Assert(wait.LastPlayerLeft(LobbyPhase.PostGame, left) && wait.Deadline == null, "A finished match reloads at once");
		Assert(Waiting(LobbyPhase.Starting).Deadline == end, "A starting match waits too");

		wait = Waiting();
		Assert(!wait.IsOver(end - 1) && !wait.PlayerConnecting(end - 1), "Return in time");
		Assert(!wait.IsOver(end) && wait.IsOver(end - 1 + EmptyMatchWait.GraceMs), "Loading gets the full time, dropping out ends the match");
		wait.Cancel();
		Assert(!wait.IsOver(long.MaxValue), "Being back, a manual reload or a map change ends the wait");
		Assert(!wait.LastPlayerLeft(LobbyPhase.InMatch, end) && wait.Deadline == end + EmptyMatchWait.GraceMs, "A second disconnect waits again");

		wait = Waiting();
		Assert(wait.IsOver(end) && wait.PlayerConnecting(end), "Return too late, also after hibernation");
	}

	private static void TestExplicitLifecycleTransitions()
	{
		var state = new LobbyState();
		void Step(LobbyEvent evt, LobbyPhase? expected)
		{
			var before = state.Phase;
			Assert(state.TryTransition(evt, out _) == expected.HasValue && state.Phase == (expected ?? before),
				$"{before} --{evt}--> {expected?.ToString() ?? "rejected"}");
		}
		Step(LobbyEvent.MatchEnded, null);
		Step(LobbyEvent.BeginStarting, LobbyPhase.Starting);
		Step(LobbyEvent.BeginStarting, null);
		Step(LobbyEvent.MatchStarted, LobbyPhase.InMatch);
		// Repeated engine events must not reset the clock, reapply heroes or restart the return delay.
		Step(LobbyEvent.MatchStarted, null);
		Step(LobbyEvent.MatchEnded, LobbyPhase.PostGame);
		Step(LobbyEvent.MatchEnded, null);
		Step(LobbyEvent.MatchStarted, null);
		Step(LobbyEvent.MapStartup, LobbyPhase.Lobby);
		Step(LobbyEvent.RestoreInMatch, LobbyPhase.InMatch);
		Step(LobbyEvent.MatchStarted, null);
	}

	private static void TestGameStatePolicy()
	{
		foreach (var (phase, from, to, allowed) in new[]
		{
			(LobbyPhase.InMatch, EGameState.GameInProgress, EGameState.End, false),
			(LobbyPhase.Lobby, EGameState.WaitingForPlayersToJoin, EGameState.PreGameWait, true),
			(LobbyPhase.Lobby, EGameState.PreGameWait, EGameState.GameInProgress, false),
			(LobbyPhase.Lobby, EGameState.WaitingForPlayersToJoin, EGameState.GameInProgress, false),
			(LobbyPhase.Starting, EGameState.PreGameWait, EGameState.GameInProgress, true),
		})
			Assert(LobbyLifecycle.ShouldAllowGameStateChange(phase, from, to) == allowed, $"{phase}: {from} -> {to} allowed: {allowed}");
		foreach (var phase in Enum.GetValues<LobbyPhase>())
			Assert(LobbyLifecycle.ShouldEnableTrooperSpawning(phase) == phase is LobbyPhase.InMatch or LobbyPhase.PostGame,
				$"Troopers wait for the live match: {phase}");
		foreach (var (phase, state, hold) in new[]
		{
			(LobbyPhase.Lobby, EGameState.PreGameWait, true),
			(LobbyPhase.Lobby, EGameState.WaitingForPlayersToJoin, false),
			(LobbyPhase.InMatch, EGameState.PreGameWait, false),
			(LobbyPhase.InMatch, EGameState.GameInProgress, false),
		})
			Assert(LobbyLifecycle.ShouldHoldPreGameClock(phase, state) == hold, $"Hold clock in {phase}/{state}: {hold}");
		Assert(LobbyLifecycle.ShouldUseMatchIntroStart(MatchTarget.Midtown)
			&& LobbyLifecycle.ShouldUseMatchIntroStart(MatchTarget.Harbor)
			&& !LobbyLifecycle.ShouldUseMatchIntroStart(MatchTarget.Brawl),
			"Normal maps use MatchIntro + zipline start; Street Brawl transitions directly");
	}

	private static void TestTeamVariantPresetsAndAdminUi()
	{
		const TeamItemVariant corrupted = TeamItemVariant.Corrupted, enhanced = TeamItemVariant.Enhanced;
		var state = new LobbyState();
		void Variants(TeamItemVariant amber, TeamItemVariant sapphire) =>
			Assert(state.GetTeamVariant(2) == amber && state.GetTeamVariant(3) == sapphire, $"Expect {amber} vs {sapphire}");

		Variants(corrupted, enhanced);
		foreach (var (preset, amber, sapphire) in new[]
			{ ("corrupted", corrupted, corrupted), ("default", corrupted, enhanced), ("enhanced", enhanced, enhanced) })
		{
			Assert(state.TryApplyVariantPreset(preset, out _), $"Preset {preset}");
			Variants(amber, sapphire);
		}
		foreach (var next in new[] { TeamItemVariant.Vanilla, corrupted })
		{
			Assert(state.CycleTeamVariant(LobbyTeam.Amber, out _), "Cycle Amber");
			Variants(next, enhanced);
		}

		Seat(state, 0);
		Seat(state, 1);
		var admin = LobbyUi.BuildLobbyTree(state, 0, true);
		var friend = LobbyUi.BuildLobbyTree(state, 1);
		foreach (string id in new[] { "btnAmberVariant", "btnSapphireVariant", "btnPresetCorrupted", "btnPresetEnhanced" })
			Assert(UiTree.HasButton(admin, id) && !UiTree.HasButton(friend, id), $"Admin-only control: {id}");
	}

	private static void TestHarborAvailabilityAndSelection()
	{
		var harbor = new MatchSettings(MatchTarget.Harbor);
		LobbyState Started(string? maps) => new LobbyController(
			ServerOptions.Read(key => key == "GLUTENIC_MAPS" ? maps : null)).State;
		foreach (string? maps in new[] { null, "", "dl_other" })
		{
			var off = Started(maps);
			off.SetHarborAvailability(true);
			Assert(!off.IsHarborAvailable && !off.TryConfigure(harbor, out string offReason)
				&& offReason.Contains("GLUTENIC_MAPS=dl_harbor") && off.Settings.Target == MatchTarget.Midtown,
				"Refuse Harbor when it is installed but the host did not enable it");
		}

		var state = Started("dl_harbor");
		var midtown = new MatchSettings(MatchTarget.Midtown);
		Assert(!state.IsHarborAvailable, "Harbor defaults to unavailable until verified");
		Assert(!state.TryConfigure(harbor, out string missingReason) && missingReason.Contains("Harbor"),
			"Reject Harbor selection when map is missing");

		state.SetHarborAvailability(false, "Harbor (dl_harbor.vpk) is not installed on the server.");
		Assert(!state.TryConfigure(harbor, out string customReason) && customReason.Contains("dl_harbor.vpk"),
			"Surface explicit missing-map reason");

		state.SetHarborAvailability(true);
		Assert(state.TryConfigure(midtown, out _), "Switch to 6v6 Midtown");
		for (int i = 0; i < 5; i++)
			Seat(state, i, LobbyTeam.Amber, i, Heroes.Haze);
		Assert(!state.TryConfigure(harbor, out string shrinkReason) && shrinkReason.Contains("Amber"),
			"Refuse switching to 4v4 Harbor while 5 players are on Amber");

		state.TryJoinTeam(4, LobbyTeam.Sapphire, 0, out _);
		state.SetLoadedMatch("dl_midtown", MatchRules.Normal);
		Assert(state.MapsInUse.SequenceEqual(["dl_midtown"]), "A player can join without the map before it is selected");
		Assert(state.TryConfigure(harbor, out _) && state.MaxTeamSize == 4 && state.CanStartMatch(out _),
			"Switch to 4v4 Normal Harbor once teams fit");
		Assert(state.MapsInUse.SequenceEqual(["dl_midtown", "dl_harbor"]), "The selected map is needed before it loads");
		state.SetLoadedMatch("dl_harbor", MatchRules.Normal);
		Assert(state.MapsInUse.SequenceEqual(["dl_harbor"]), "Each map is listed once");
		Assert(state.Settings.HarborBalance == null && state.BuildTextSummary().Contains("Harbor Balance: OFF"),
			"HarborBalance defaults off");
		Assert(state.TryConfigure(harbor with { HarborBalance = new() }, out _) && state.CanStartMatch(out _),
			"Enable optional HarborBalance on Harbor");
		Assert(state.BuildTextSummary().Contains("Harbor Balance: ON"), "Text summary reflects Harbor Balance ON");
		Assert(!state.TryConfigure(midtown with { HarborBalance = new() }, out string hbReason) && hbReason.Contains("Harbor"),
			"Reject HarborBalance when target is not Harbor");

		var adminTree = LobbyUi.BuildLobbyTree(state, viewerSlot: 0, viewerIsAdmin: true);
		Assert(UiTree.HasButton(adminTree, "btnTargetHarbor") && UiTree.HasButton(adminTree, "btnTargetBrawl")
			&& UiTree.HasButton(adminTree, "btnHarborBalance"),
			"Admin UI exposes mode/map target selectors and Harbor Balance toggle");
		var nonAdminTree = LobbyUi.BuildLobbyTree(state, viewerSlot: 1, viewerIsAdmin: false);
		Assert(!UiTree.HasButton(nonAdminTree, "btnTargetHarbor") && !UiTree.HasButton(nonAdminTree, "btnHarborBalance"),
			"Non-admin UI hides target and Harbor Balance toggles");
		UiTree.CheckWireBudget(adminTree, "Harbor 4v4 admin");

		state.SetHarborAvailability(false, "Harbor removed");
		Assert(!state.CanStartMatch(out string lostReason) && lostReason.Contains("Harbor"),
			"Losing Harbor availability blocks starting");
	}
}
