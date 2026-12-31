using System;
using System.Linq;
using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;

/// <summary>Reserved places, taking over, warmup, starting after a map load, and giving up.</summary>
internal static class WarmupTests
{
	private static long _now;

	public static void Run()
	{
		TestReservedPlace();
		TestTakeOver();
		TestAloneFreesThePlace();
		TestReturningPlayer();
		TestPlacesAcrossMaps();
		TestSameRowTwice();
		TestFailedMapChange();
		TestDropOutAgain();
		TestWarmupRules();
		TestPendingStart();
		TestSnapshot();
		TestStatusLine();
		TestForfeit();
		TestCatchUp();
		Console.WriteLine("Passed warmup, reserved place and forfeit tests.");
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception("WarmupTest failed: " + message);
	}

	private static LobbyState New(MatchTarget? target = null)
	{
		_now = 1000;
		return new LobbyState(new MatchSettings(target ?? MatchTarget.Midtown)) { Now = () => _now };
	}

	private static LobbyMember Seat(LobbyState state, int slot, LobbyTeam team, Heroes? hero = Heroes.Haze, bool bot = false)
	{
		var member = state.AddOrUpdateMember(slot, bot ? 0 : (ulong)slot + 100, $"P{slot}", bot, slot);
		if (team != LobbyTeam.Unassigned)
			Assert(state.TryJoinTeam(slot, team, -1, out string reason), reason);
		member.Hero = hero;
		return member;
	}

	/// <summary>Brawl 4v4 with a full Amber team, P9 on Sapphire and P8 watching.</summary>
	private static LobbyState FullMatch(MatchTarget? target = null)
	{
		var state = New(target ?? MatchTarget.Brawl);
		for (int i = 0; i < state.MaxTeamSize; i++)
			Seat(state, i, LobbyTeam.Amber);
		Seat(state, 9, LobbyTeam.Sapphire);
		Seat(state, 8, LobbyTeam.Spectator, null);
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		return state;
	}

	private static void ChangeMap(LobbyState state)
	{
		state.SaveRoster();
		foreach (int slot in state.Members.Select(m => m.Slot).ToList())
			state.RemoveMember(slot, mapChange: true);
		state.ClearAll(keepRoster: true);
		state.TryTransition(LobbyEvent.MapStartup, out _);
		state.BeginMap();
	}

	private static void TestReservedPlace()
	{
		Assert(LobbyState.PlaceMs == 180_000, "Three minutes");
		var state = FullMatch();
		state.RemoveMember(1);
		_now += LobbyState.PlaceMs - 1;
		Assert(!state.TryLateJoin(8, LobbyTeam.Amber, Heroes.Haze, out string message) && message.Contains("P1") && message.Contains("0:01"),
			"Nobody gets a reserved place, and the reason says how long: " + message);
		Assert(state.FreePlace(LobbyTeam.Amber) == null && state.TakeExpiredPlaces().Count == 0, "Not free yet");
		var back = state.AddOrUpdateMember(5, 101, "P1", false, 0);
		Assert(back is { WantsPlace: true, IsAssigned: false, PreviousTeam: LobbyTeam.Amber } && state.TryRestoreSide(back, 2)
			&& back.TeamRow == 1, "The leaver gets the same row back in another slot");
		Assert(LobbyState.FormatTime(125_001) == "2:06" && LobbyState.FormatTime(-5) == "0:00", "Time format");
	}

	private static void TestTakeOver()
	{
		var state = FullMatch();
		state.RemoveMember(1);
		_now += LobbyState.PlaceMs;
		var free = state.FreePlace(LobbyTeam.Amber)!;
		Assert(free.Name == "P1" && state.FreePlace(LobbyTeam.Sapphire) == null, "The place is free after the wait");
		Assert(state.TakeExpiredPlaces().Single() == free && state.TakeExpiredPlaces().Count == 0, "Announced once");
		Assert(!state.TryLateJoin(8, LobbyTeam.Amber, Heroes.Atlas, out string message) && message.Contains("/amber without a hero"),
			"The hero on the map keeps its row, so a new one does not fit: " + message);
		Assert(!state.TryTakePlace(9, free, out _), "Players cannot switch heroes this way");
		Assert(state.TryTakePlace(8, free, out _) && state.GetMember(8) is { Team: LobbyTeam.Amber, TeamRow: 1, Hero: Heroes.Haze }, "Take over");
		Assert(!state.TryTakePlace(8, free, out _) && state.FreePlace(LobbyTeam.Amber) == null, "Only once");
		Assert(state.AddOrUpdateMember(5, 101, "P1", false, 0) is { WantsPlace: false, IsAssigned: false }, "The old owner watches");

		// Nobody took it: the leaver can still come back, however late.
		state = FullMatch();
		state.RemoveMember(1);
		_now += 10 * LobbyState.PlaceMs;
		var late = state.AddOrUpdateMember(1, 101, "P1", false, 0);
		Assert(late.WantsPlace && state.TryRestoreSide(late, 2) && state.FreePlace(LobbyTeam.Amber) == null, "An untouched place stays");
	}

	private static void TestAloneFreesThePlace()
	{
		var state = New();
		Assert(state.TryEnableFreeForAll(5, out string message), message);
		for (int i = 0; i < 6; i++)
			Seat(state, i, LobbyTeam.Amber);
		Seat(state, 8, LobbyTeam.Spectator, null);
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		state.RemoveMember(1);
		Assert(!state.TryLateJoin(8, LobbyTeam.Amber, Heroes.Haze, out _), "Reserved in Free For All too");
		_now += LobbyState.PlaceMs;
		var expired = state.TakeExpiredPlaces();
		Assert(expired.Single().Name == "P1" && state.FreePlace(LobbyTeam.Amber) == null, "Nobody takes the hero over, so it must go");
		state.DropPlace(expired[0]);
		Assert(state.TryLateJoin(8, LobbyTeam.Amber, Heroes.Haze, out _), "Then someone else can join with a new hero");
	}

	private static void TestReturningPlayer()
	{
		var state = FullMatch(MatchTarget.Midtown);
		state.RemoveMember(3);
		state.RemoveMember(0);
		state.RemoveMember(5);
		_now += LobbyState.PlaceMs;
		var free = state.FreePlace(LobbyTeam.Amber)!;
		var back = state.AddOrUpdateMember(3, 103, "P3", false, 0);
		Assert(!state.TryLateJoin(3, LobbyTeam.Sapphire, Heroes.Atlas, out string message) && message == LobbyState.ReturnsSoon
			&& !state.TryTakePlace(3, free, out _) && back.WantsPlace, "Someone who returns cannot switch heroes or teams");

		state.TryTakePlace(8, free, out _);
		state.RemoveMember(8);
		_now += LobbyState.PlaceMs;
		state.DropPlace(state.FreePlace(LobbyTeam.Amber)!);
		Assert(state.GetTeamSlots(LobbyTeam.Amber).Count(m => m == null) >= 1 && state.TryRestoreSide(back, 2) && back.TeamRow == 3,
			"They get their own row, not the first free one");

		// Loading takes time, and the place must not run out meanwhile.
		state = FullMatch();
		state.RemoveMember(1);
		_now += LobbyState.PlaceMs - 1;
		state.KeepWhileLoading(101);
		_now += LobbyState.PlaceMs - 1;
		Assert(state.TakeExpiredPlaces().Count == 0, "Kept while loading");
		_now += 1;
		Assert(state.TakeExpiredPlaces().Count == 1, "But not forever");
		state.KeepWhileLoading(101);
		Assert(state.FreePlace(LobbyTeam.Amber) != null, "An offered place stays on offer");
		Assert(!state.CanTakePlace(9, state.FreePlace(LobbyTeam.Amber)!, out _) && state.CanTakePlace(8, state.FreePlace(LobbyTeam.Amber)!, out _)
			&& state.FreePlace(LobbyTeam.Amber)?.Name == "P1" && !state.GetMember(8)!.IsAssigned, "Asking changes nothing");
	}

	/// <summary>Two people left from the same row of an open lobby.</summary>
	private static void TestSameRowTwice()
	{
		var state = New(MatchTarget.Brawl);
		Seat(state, 9, LobbyTeam.Sapphire);
		Seat(state, 0, LobbyTeam.Amber);
		state.RemoveMember(0);
		Seat(state, 1, LobbyTeam.Amber);
		state.RemoveMember(1);
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(state.GetTeamSlots(LobbyTeam.Amber).OfType<LobbyMember>().Select(m => m.Name).Order().SequenceEqual(["P0", "P1"]), "Each has a row of their own");
	}

	private static void TestFailedMapChange()
	{
		var state = New(MatchTarget.Brawl);
		state.BeginMap();
		state.WarmupRunning = true;
		Seat(state, 0, LobbyTeam.Amber);
		Seat(state, 1, LobbyTeam.Sapphire, bot: true);
		state.BeginPendingStart("P0");
		state.SaveRoster();
		Assert(!state.TryToggleRule("cc"), "Locked while the map loads");
		state.MapChangeFailed();
		Assert(state.Pending == null && state.TryToggleRule("cc") && state is { WarmupRunning: true, WarmupMap: true }, "The lobby and warmup go on");
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(state.GetTeamSlots(LobbyTeam.Amber).Count(m => m != null) == 1, "Nobody counts as away");
	}

	private static void TestPlacesAcrossMaps()
	{
		// Leaving the lobby or a match shortly before the next start keeps the place in that match.
		foreach (bool inTime in new[] { true, false })
		{
			var state = New(MatchTarget.Brawl);
			Seat(state, 0, LobbyTeam.Amber);
			Seat(state, 1, LobbyTeam.Amber);
			Seat(state, 2, LobbyTeam.Sapphire, bot: true);
			state.RemoveMember(1);
			Assert(state.GetTeamSlots(LobbyTeam.Amber)[1] == null, "An open lobby shows the row as free");
			_now += inTime ? 1000 : LobbyState.PlaceMs;
			var heroes = state.HeroesInUse().ToList();
			ChangeMap(state);
			Assert(heroes.Count == 1 && state.HeroesInUse().SequenceEqual(heroes), "The next map loads the heroes of players who reconnect");
			Seat(state, 7, LobbyTeam.Amber);
			Assert(state.AddOrUpdateMember(4, 0, "P2", true, 0) is { Team: LobbyTeam.Sapphire, Hero: Heroes.Haze }, "Bots get their places back");
			state.AddOrUpdateMember(3, 100, "P0", false, 0);
			state.TryTransition(LobbyEvent.BeginStarting, out _);
			Assert(state.GetTeamSlots(LobbyTeam.Amber).Any(m => m?.Name == "P1") == inTime, $"Reserved in the next match: {inTime}");
			Assert(state.GetTeamSlots(LobbyTeam.Amber).Count(m => m != null) == (inTime ? 3 : 2), "Everyone has a row of their own");
		}
	}

	private static void TestDropOutAgain()
	{
		var bots = New(MatchTarget.Brawl);
		Seat(bots, 1, LobbyTeam.Sapphire, bot: true);
		Seat(bots, 2, LobbyTeam.Spectator, null, bot: true);
		bots.BeginPendingStart("P0");
		ChangeMap(bots);
		Assert(bots.MissingPlayers().SequenceEqual(["P1"]) && bots.AddOrUpdateMember(5, 0, "P2", true, 0).Team == LobbyTeam.Spectator, "Bots keep watching too");

		var state = FullMatch();
		state.RemoveMember(1);
		state.AddOrUpdateMember(1, 101, "P1", false, 0);
		state.RemoveMember(1);
		Assert(!state.TryLateJoin(8, LobbyTeam.Amber, Heroes.Haze, out _)
			&& state.AddOrUpdateMember(1, 101, "P1", false, 0).WantsPlace, "Dropping out while loading keeps the place");
	}

	private static void TestWarmupRules()
	{
		var state = New(MatchTarget.Brawl);
		Assert(state.Warmup && state.LoadTarget == MatchTarget.Brawl, "On by default, but not before a map load");
		state.BeginMap();
		Assert(state.WarmupMap && state.LoadTarget == MatchTarget.Midtown, "Street Brawl warms up with Normal rules");
		state.SetLoadedMatch("dl_midtown", MatchRules.Normal);
		Assert(state.NeedsReload, "And then reloads");
		state.WarmupRunning = true;
		Assert(state.TryConfigure(new MatchSettings(MatchTarget.Midtown), out _) && state.NeedsReload, "Every warmup ends with a reload");
		Assert(state.TryToggleRule("warmup") && !state.Warmup && state.WarmupRunning, "Turning it off does not stop a running one");
		state.BeginMap();
		Assert(!state.WarmupMap && !state.NeedsReload, "The next map has none");
		Assert(state.TryToggleRule("warmup") && state.WarmupMap, "Turning it on works at once under Normal rules");
		state.SetLoadedMatch("dl_midtown", MatchRules.StreetBrawl);
		state.TryToggleRule("warmup");
		Assert(state.TryToggleRule("warmup") && !state.WarmupMap, "But not under Street Brawl rules");

		foreach (var (from, to, allowed) in new[]
		{
			(EGameState.PreGameWait, EGameState.GameInProgress, true),
			(EGameState.GameInProgress, EGameState.PostGame, false),
			(EGameState.GameInProgress, EGameState.End, false),
		})
			Assert(LobbyLifecycle.ShouldAllowGameStateChange(LobbyPhase.Lobby, from, to, warmup: true) == allowed, $"Warmup {from} -> {to}");
		Assert(LobbyLifecycle.ShouldHoldPreGameClock(LobbyPhase.Lobby, EGameState.GameInProgress, warmup: true)
			&& !LobbyLifecycle.ShouldHoldPreGameClock(LobbyPhase.InMatch, EGameState.GameInProgress, warmup: true), "Only the warmup clock stands still");
	}

	private static LobbyState Pending()
	{
		var state = New(MatchTarget.Brawl);
		Seat(state, 0, LobbyTeam.Amber);
		Seat(state, 1, LobbyTeam.Sapphire);
		Seat(state, 2, LobbyTeam.Spectator, null);
		state.BeginPendingStart("P0");
		ChangeMap(state);
		return state;
	}

	private static void TestPendingStart()
	{
		var state = Pending();
		Assert(!state.WarmupMap && state.LoadTarget == MatchTarget.Brawl, "The match map has no warmup");
		Assert(!state.TryConfigure(new MatchSettings(MatchTarget.Midtown), out _) && !state.TryToggleRule("cc"), "Settings are locked");
		state.AddOrUpdateMember(5, 100, "P0", false, 0);
		Assert(state.DecidePendingStart(out _) == StartDecision.Wait && state.MissingPlayers().SequenceEqual(["P1"]), "Wait for players, not spectators");
		state.AddOrUpdateMember(6, 101, "P1", false, 0);
		Assert(state.DecidePendingStart(out _) == StartDecision.Start, "Start when everyone is back");
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(state.Pending == null, "Done");

		state = Pending();
		state.AddOrUpdateMember(5, 100, "P0", false, 0);
		_now += PendingStart.WaitMs;
		Assert(state.DecidePendingStart(out _) == StartDecision.Start, "Do not wait forever");
		state.TryTransition(LobbyEvent.BeginStarting, out _);
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		Assert(state.GetTeamSlots(LobbyTeam.Sapphire).Any(m => m?.Name == "P1")
			&& state.AddOrUpdateMember(6, 101, "P1", false, 0).WantsPlace, "Someone who loads too slowly still has a place");

		state = Pending();
		_now += PendingStart.WaitMs;
		Assert(state.DecidePendingStart(out string reason) == StartDecision.Cancel && reason.Length > 0, "Nobody came back");
		state.CancelPendingStart();
		Assert(state.TryToggleRule("cc"), "The lobby is open again");
	}

	private static void TestSnapshot()
	{
		var state = FullMatch();
		state.RemoveMember(1);
		state.RemoveMember(2);
		var back = state.AddOrUpdateMember(2, 102, "P2", false, 0);
		Assert(back.WantsPlace, "Back, but not playing yet");
		state.TryToggleRule("warmup");
		LobbyState Reload()
		{
			var session = new SavedSession { Lobby = state.Save() };
			var restored = new LobbyState { Now = () => _now };
			restored.Restore(HotReload.Decode(HotReload.Encode(session)).Lobby);
			return restored;
		}
		var after = Reload();
		Assert(!after.TryLateJoin(8, LobbyTeam.Amber, Heroes.Haze, out _), "The reserved place survives a hot reload");
		Assert(after.GetMember(2) is { WantsPlace: true, PreviousTeam: LobbyTeam.Amber }, "So does a return in progress");
		_now += LobbyState.PlaceMs;
		Assert(after.FreePlace(LobbyTeam.Amber)?.Name == "P1", "With the same end");
		Assert(after.TakeExpiredPlaces().Count == 1, "Announced");
		state = after;
		Assert(Reload().TakeExpiredPlaces().Count == 0, "And not again after a reload");

		var vote = new ForfeitVote();
		vote.Vote(1, [1, 2, 3], 5);
		var saved = HotReload.Decode(HotReload.Encode(new SavedSession { ForfeitVotes = vote.Save(), Fighters = { [4] = new SavedFighter(77, 2) } }));
		vote = new ForfeitVote();
		vote.Restore(saved.ForfeitVotes);
		Assert(vote.Vote(2, [1, 2, 3], 6) == 2 && saved.Fighters[4] == new SavedFighter(77, 2), "Votes and warmup fighters survive");

		state = New();
		state.BeginMap();
		state.WarmupRunning = true;
		after = Reload();
		Assert(after is { Warmup: true, WarmupMap: true, WarmupRunning: true }, "A running warmup survives");
		Assert(new SavedSettings().Warmup, "Older snapshots and presets have the warmup on");
	}

	private static void TestStatusLine()
	{
		var state = New();
		Seat(state, 0, LobbyTeam.Amber);
		for (int i = 1; i < 7; i++)
			Seat(state, i, LobbyTeam.Unassigned, null);
		state.WarmupRunning = true;
		string line = LobbyStatusUi.Describe(state, false)!;
		Assert(line.StartsWith("Warmup") && line.Contains("P1, P2, P3, P4 and 2 more") && !line.Contains("P0"), line);
		for (int i = 1; i < 7; i++)
			state.TryJoinTeam(i, LobbyTeam.Spectator, -1, out _);
		Assert(LobbyStatusUi.Describe(state, true)!.Contains("/start") && !LobbyStatusUi.Describe(state, false)!.Contains("/start"), "Only the host can start");
		Assert(LobbyStatusUi.Describe(Pending(), false)!.Contains("P0, P1"), "Say who still loads");
		Assert(LobbyStatusUi.Describe(FullMatch(), true) == null, "Nothing during a match");
		var bar = LobbyStatusUi.BuildCountdown();
		Assert(UiTree.HasId(bar, "startBarFill") && UiTree.HasText(bar, "Match starting"), "Countdown bar");
		UiTree.CheckWireBudget(bar, "Countdown");
	}

	private static void TestForfeit()
	{
		Assert(new[] { 1, 2, 3, 4, 6 }.Select(ForfeitVote.Needed).SequenceEqual([1, 2, 2, 3, 4]), "More than half");
		var vote = new ForfeitVote();
		ulong[] team = [1, 2, 3];
		Assert(vote.Vote(1, team, 0) == 1 && vote.Vote(1, team, 5) == 1, "One vote each");
		Assert(vote.Vote(9, [9], 10) == 1 && vote.Vote(2, team, 20) == 2, "Teams count separately");
		Assert(vote.Vote(3, team, ForfeitVote.WindowMs + 10) == 2, "Old votes expire");
		Assert(vote.Vote(3, [3], ForfeitVote.WindowMs + 11) == 1, "Players who left do not count");
		vote.Clear();
		Assert(vote.Vote(2, team, ForfeitVote.WindowMs + 12) == 1, "A new match starts without votes");
	}

	private static void TestCatchUp()
	{
		Assert(Wallet.CatchUp([4000, 6000], 600) == 4400, "Reach the average");
		Assert(Wallet.CatchUp([600], 600) == 0 && Wallet.CatchUp([100], 600) == 0 && Wallet.CatchUp([], 600) == 0, "Never take souls away");
	}
}
