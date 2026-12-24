using System;
using System.Linq;

public static class MatchTests
{
	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception("MatchTest failed: " + message);
	}

	public static void Run()
	{
		TestVariants();
		TestProcessOptions();
		TestStartRules();
		Console.WriteLine("Passed item variant, match target and startup checks.");
	}

	private static void TestVariants()
	{
		const int enhanced = 2, corrupted = 128, broker = 256, other = unchecked((int)0xA5FF0000) | 0x7D;
		foreach (int input in new[] { 0, enhanced, corrupted, enhanced | corrupted })
		{
			Assert(Variants.Apply(TeamItemVariant.Corrupted, input | other) == (corrupted | other), "Corrupted replaces Enhanced");
			Assert(Variants.Apply(TeamItemVariant.Enhanced, input | other) == (enhanced | other), "Enhanced replaces Corrupted");
			Assert(Variants.Apply(TeamItemVariant.Vanilla, input | other) == (input | other), "Vanilla keeps existing flags");
			foreach (var variant in Enum.GetValues<TeamItemVariant>())
				Assert(Variants.Apply(variant, input | broker) == (input | broker), "Preserve Christmas Broker items");
		}
	}

	private static void TestStartRules()
	{
		var brawl = new MatchSettings(MatchTarget.Brawl);
		var normal = new MatchSettings(MatchTarget.Midtown);
		var harbor = new MatchSettings(MatchTarget.Harbor);
		Assert(brawl.UsesDraft && brawl.Title == "Street Brawl 4v4", "Brawl title");
		Assert(!normal.UsesDraft && normal.Title == "Normal 6v6", "Normal Midtown title");
		Assert(!harbor.UsesDraft && harbor.Title == "Normal 4v4", "Normal Harbor title");
		foreach (var settings in new[] { brawl, normal, harbor })
		{
			var variants = new[] { settings, settings with { Mayhem = new() }, settings with { Lootboxes = new() },
				settings with { HarborBalance = new() } };
			bool isHarbor = settings == harbor;
			Assert(variants.Select(v => v.StartBlockerFor(true) == null).SequenceEqual([true, true, settings != brawl, isHarbor]),
				$"Allowed modifiers for {settings.Title}");
			Assert(!isHarbor || variants.All(v => v.StartBlockerFor(false) != null), "Harbor needs a verified installation");
			foreach (var loaded in new[] { brawl, normal, harbor })
				Assert(settings.Target.RequiresReload(loaded.Target.Map, loaded.Target.Rules) == (settings != loaded),
					"Reload for map or rules change");
			Assert(settings.Target.RequiresReload(settings.Target.Map, null), "Unverified rules cannot start");
		}
	}

	private static void TestProcessOptions()
	{
		Assert(new Plugin().Name == "Glutenic Custom Matches", "Deadworks reports the custom match host");
		var defaults = ServerOptions.Read(_ => null);
		Assert(!defaults.SelectRules && !defaults.LobbyEnabled && !defaults.VariantsEnabled,
			"Plain server startup leaves the engine alone");
		var brawl = ServerOptions.Read(key => key == "STREET_BRAWL" ? "1" : null);
		Assert(brawl.SelectRules && brawl.InitialTarget == MatchTarget.Brawl && brawl.LobbyEnabled
			&& !brawl.VariantsEnabled, "Brawl defaults to lobby and observation");
		var noLobby = ServerOptions.Read(key => key == "BRAWL_LOBBY" ? "0" : "1");
		Assert(noLobby.SelectRules && !noLobby.LobbyEnabled && noLobby.VariantsEnabled,
			"Disabling the lobby preserves explicit Brawl and server services");
		var normal = ServerOptions.Read(key => key == "STREET_BRAWL" ? "0" : "1");
		Assert(normal.SelectRules && normal.LobbyEnabled && normal.InitialTarget == MatchTarget.Midtown
			&& !new LobbyController(normal).State.Settings.UsesDraft,
			"Managed Normal never inherits Brawl draft processing");
	}
}
