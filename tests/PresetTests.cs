using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using DeadworksManaged.Api;

/// <summary>Saves lobby settings to a real file and loads them into a fresh lobby, as after a server restart.</summary>
internal static class PresetTests
{
	private static string _path = "";

	public static void Run()
	{
		string directory = Directory.CreateTempSubdirectory("glutenic-presets-").FullName;
		try
		{
			// The folder does not exist yet, as on a new server.
			_path = Path.Combine(directory, "configs", "glutenic-presets.json");
			TestRoundTrip();
			TestNoPlayers();
			TestRefusedLoads();
			TestPlayerOverrides();
			TestNamesAndLimits();
			TestUnreadableFiles();
		}
		finally
		{
			Directory.Delete(directory, recursive: true);
		}
		Console.WriteLine("Passed lobby preset tests.");
	}

	private static LobbyState HarborLobby()
	{
		var state = new LobbyState { HarborEnabled = true };
		state.SetHarborAvailability(true);
		var mayhem = MayhemPolicy.Defaults;
		// A different value for every control, so that none can be lost or swapped.
		foreach (var (control, index) in MayhemPolicy.Controls.Select((c, i) => (c, i)))
			mayhem = MayhemPolicy.WithValue(mayhem, control.Key, control.Min + (index + 1) * control.Step);
		Assert(state.TryConfigure(new MatchSettings(MatchTarget.Harbor, new LootboxSettings(LootPool.StreetBrawl, BoxLayout.TypeAndTier),
			mayhem, new HarborBalanceSettings()), out string message), message);
		Assert(state.EditOverride("amber", "fire", "0.35", out message), message);
		Assert(state.EditOverride("sapphire", "charge", "3.75", out message), message);
		Assert(state.TryToggleRule("cc") && state.TryToggleRule("christmas"), "Toggle rules");
		return state;
	}

	private static LobbyState BrawlLobby()
	{
		var state = new LobbyState { HarborEnabled = true };
		Assert(state.SetTeamVariant(LobbyTeam.Amber, TeamItemVariant.Vanilla, out string message), message);
		Assert(state.SetTeamVariant(LobbyTeam.Sapphire, TeamItemVariant.Corrupted, out message), message);
		Assert(state.TryToggleRule("rare"), "Toggle rare corruption");
		return state;
	}

	private static string Text(LobbyState state) => HotReload.Encode(new SavedSession { Lobby = state.Save() });

	private static SavedSettings SaveAndRead(LobbyState state)
	{
		Assert(new PresetStore(_path).TrySave("test", state.SaveSettings(), out string message), message);
		Assert(new PresetStore(_path).TryGet("test", out var preset, out message), message);
		return preset;
	}

	private static void TestRoundTrip()
	{
		var midtown = new LobbyState(new MatchSettings(MatchTarget.Midtown));
		var royale = new LobbyState();
		Assert(royale.TryEnableBattleRoyale(out string enabled), enabled);
		foreach (var saved in new[] { HarborLobby(), BrawlLobby(), midtown, royale })
		{
			var preset = SaveAndRead(saved);
			// Start from settings that differ, so that values missing in the preset show up too.
			foreach (var target in new[] { new LobbyState { HarborEnabled = true }, HarborLobby(), BrawlLobby() })
			{
				target.SetHarborAvailability(true);
				Assert(target.TryLoadPreset(preset, out string message), message);
				Assert(target.Settings == saved.Settings, $"Match settings: {target.Settings}");
				Assert(Text(target) == Text(saved), "Rules, variants and team Mayhem values");
			}
		}

		var brawl = new LobbyState();
		brawl.SetLoadedMatch("dl_midtown", MatchRules.StreetBrawl);
		Assert(brawl.TryLoadPreset(SaveAndRead(midtown), out _) && brawl.NeedsReload, "Other rules need a map reload");
		Assert(brawl.TryLoadPreset(SaveAndRead(BrawlLobby()), out _) && !brawl.NeedsReload, "The loaded target needs none");
	}

	private static void TestNoPlayers()
	{
		var state = HarborLobby();
		state.AddOrUpdateMember(0, 76543210, "Secret Name", false, 0);
		state.TryJoinTeam(0, LobbyTeam.Amber, 0, out _);
		state.TrySelectHero(0, Heroes.Haze, out _);
		Assert(state.EditOverride("#0", "fire", "2", out string message), message);
		state.SaveRoster();
		SaveAndRead(state);
		string json = File.ReadAllText(_path);
		foreach (string secret in new[] { "76543210", "Secret", "Haze", "Hero", "Member", "Slot", "Host" })
			Assert(!json.Contains(secret, StringComparison.OrdinalIgnoreCase), $"The file must not contain {secret}");
	}

	private static void TestRefusedLoads()
	{
		static void Refused(LobbyState state, SavedSettings preset, string expected)
		{
			string before = Text(state);
			Assert(!state.TryLoadPreset(preset, out string message) && message.Contains(expected), $"Expected '{expected}', got '{message}'");
			Assert(Text(state) == before, $"A refused load changes nothing ({expected})");
		}

		var noHarbor = BrawlLobby();
		noHarbor.SetHarborAvailability(false, "Harbor is not installed.");
		Refused(noHarbor, HarborLobby().SaveSettings(), "Harbor is not installed.");
		Refused(new LobbyState(), HarborLobby().SaveSettings(), "GLUTENIC_MAPS=dl_harbor");

		var full = new LobbyState(new MatchSettings(MatchTarget.Midtown));
		for (int slot = 0; slot < 5; slot++)
		{
			full.AddOrUpdateMember(slot, (ulong)slot + 1, $"P{slot}", false, slot);
			Assert(full.TryJoinTeam(slot, LobbyTeam.Amber, -1, out string message), message);
		}
		Refused(full, BrawlLobby().SaveSettings(), "Move 1 player(s) off Amber");

		var lobby = BrawlLobby();
		lobby.SetHarborAvailability(true);
		var harbor = HarborLobby().SaveSettings();
		LootboxCatalog.Use([]);
		try
		{
			Refused(lobby, harbor, "Lootboxes are not available");
		}
		finally
		{
			LootboxCatalog.Use(LootboxTests.Synthetic);
		}

		// Only an edited file or another version can contain these.
		void Edited(Action<SavedSettings> edit, string expected)
		{
			var preset = HarborLobby().SaveSettings();
			edit(preset);
			Refused(lobby, preset, expected);
		}
		Edited(p => p.Map = "../dl_midtown", "unknown map");
		Edited(p => p.Rules = MatchRules.StreetBrawl, "unknown map");
		Edited(p => p.AmberVariant = (TeamItemVariant)9, "unknown map");
		Edited(p => p.Lootboxes = new((LootPool)9), "unknown map");
		Edited(p => p.Map = "dl_midtown", "Harbor Balance requires");
		Edited(p => (p.Map, p.Rules, p.HarborBalance) = ("dl_midtown", MatchRules.StreetBrawl, false), "Lootboxes require Normal");
		Edited(p => p.Mayhem!["fire"] = 100, "Fire rate");
		Edited(p => p.AmberMayhem["fire"] = 0, "Fire rate");
		Edited(p => p.SapphireMayhem["fire"] = double.NaN, "Fire rate");
		Edited(p => p.SapphireMayhem["gravity"] = 1, "'gravity'");
		Edited(p => p.Mayhem = null, "Total Mayhem is off");

		foreach (var phase in new[] { LobbyEvent.BeginStarting, LobbyEvent.MatchStarted, LobbyEvent.MatchEnded })
		{
			Assert(lobby.TryTransition(phase, out _), $"{phase}");
			Refused(lobby, harbor, "locked");
		}
	}

	private static void TestPlayerOverrides()
	{
		var state = HarborLobby();
		state.AddOrUpdateMember(0, 1, "Ana", false, 0);
		Assert(state.EditOverride("#0", "fire", "2", out string message), message);
		Assert(state.TryLoadPreset(HarborLobby().SaveSettings(), out message) && message.Contains("single players stay")
			&& state.HasOverride("#0", "fire"), "Overrides of a player stay with Total Mayhem on");
		Assert(state.TryLoadPreset(BrawlLobby().SaveSettings(), out message) && !message.Contains("stay")
			&& !state.HasOverride("#0", "fire"), "They end when the preset turns it off");
	}

	private static void TestNamesAndLimits()
	{
		foreach (string good in new[] { "a", "7", "-", "friday-4v4", new string('z', 24) })
			Assert(PresetStore.TryParseName(good, out string name) && name == good, $"Accept {good}");
		Assert(PresetStore.TryParseName("Friday-4V4", out string lower) && lower == "friday-4v4", "Ignore case");
		foreach (string bad in new[] { "", " ", "a b", "../a", "a/b", "a\\b", "a.json", "a_b", "é", "a\n", new string('z', 25) })
			Assert(!PresetStore.TryParseName(bad, out _), $"Refuse '{bad}'");

		File.Delete(_path);
		var store = new PresetStore(_path);
		Assert(store.TryList(out var names, out string message) && names.Count == 0, message);
		Assert(!store.TryGet("p1", out _, out message) && message.Contains("no preset 'p1'"), message);
		Assert(!store.TryDelete("p1", out message) && !File.Exists(_path), "Nothing to delete");
		var settings = BrawlLobby().SaveSettings();
		for (int i = 0; i < PresetStore.MaxPresets; i++)
			Assert(store.TrySave($"p{i}", settings, out message), message);
		Assert(!store.TrySave("one-more", settings, out message) && message.Contains("20"), "Limit the number of presets");
		Assert(store.TrySave("p3", HarborLobby().SaveSettings(), out message) && message.Contains("Replaced"), "Replacing works at the limit");
		Assert(store.TryGet("p3", out var replaced, out _) && replaced.Map == "dl_harbor", "The new settings are stored");
		Assert(store.TryDelete("p4", out message) && store.TrySave("one-more", settings, out message), message);
		Assert(store.TryList(out names, out _) && names.Count == 20 && names[0] == "one-more" && !names.Contains("p4"), "List the presets");
		Assert(Directory.GetFiles(Path.GetDirectoryName(_path)!).SequenceEqual([_path]), "Only the one file is left");
	}

	private static void TestUnreadableFiles()
	{
		var settings = BrawlLobby().SaveSettings();
		File.Delete(_path);
		Assert(new PresetStore(_path).TrySave("test", settings, out string message), message);
		string good = File.ReadAllText(_path);

		void Untouched(string text, string expected)
		{
			File.WriteAllText(_path, text);
			var store = new PresetStore(_path);
			var console = Console.Out;
			using var log = new StringWriter();
			Console.SetOut(log);
			try
			{
				Assert(!store.TryList(out _, out string error) && error.Contains(expected), $"{expected}: {error}");
				Assert(!store.TryGet("test", out _, out _) && !store.TrySave("test", settings, out _) && !store.TryDelete("test", out _),
					$"Refuse a file that is {expected}");
			}
			finally
			{
				Console.SetOut(console);
			}
			Assert(File.ReadAllText(_path) == text, $"Leave a file alone that is {expected}");
			Assert(log.ToString().Split("[Presets]").Length == 2, $"Report it once: {log}");
		}
		foreach (string damaged in new[] { "", "null", "{", "[]", "{}", good[..^20], good.Replace("\"test\"", "\"../test\""),
			"""{"Schema":1,"Presets":null}""", """{"Schema":1,"Presets":{"test":null}}""",
			"""{"Schema":1,"Presets":{"test":{"AmberMayhem":null}}}""", good.Replace("dl_midtown\"", "dl_midtown\", \"Rules\": \"Chess\"") })
			Untouched(damaged, "damaged");
		Untouched(good.Replace("\"Schema\": 1", "\"Schema\": 2"), "newer version");
		Untouched(good.Replace("\"Map\"", "\"Added\": 1, \"Map\""), "newer version");

		// It works again after a repair, without a restart. Windows editors may add a BOM.
		File.WriteAllText(_path, good, System.Text.Encoding.UTF8);
		Assert(new PresetStore(_path).TryGet("test", out _, out message), message);

		// A path that cannot be written is an answer, not a crash.
		File.Delete(_path);
		Directory.CreateDirectory(_path);
		Assert(!new PresetStore(_path).TrySave("test", settings, out _), "A folder in place of the file is refused");
		Directory.Delete(_path);
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception($"Preset test failed: {message}");
	}
}
