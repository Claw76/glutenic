using System;
using System.Linq;
using DeadworksManaged.Api.UI;
using static MayhemPolicy;

public static class MayhemTests
{
	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception("MayhemTest failed: " + message);
	}

	public static void Run()
	{
		TestControls();
		TestCommandValues();
		TestNativePlan();
		TestLobby();
		TestConfiguration();
		TestReconnect();
		Console.WriteLine("Passed Total Mayhem policy and lobby tests.");
	}

	private static void TestControls()
	{
		Assert(DescribeLines(Defaults).SequenceEqual([
			"Regular ability cooldown: -50% (0.5x)", "Ultimate cooldown: -30% (0.7x)",
			"Active item cooldown: 0% (1x)", "Charge recovery speed: 2x", "Reload speed: 0% (1x)",
			"Fire rate: +50% (1.5x)", "Ability duration: 0% (1x)"
		]), "Effective defaults");
		foreach (var control in Controls)
		{
			string key = control.Key;
			foreach (double invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
			{
				Assert(!TryNormalize(WithValue(Defaults, key, invalid), out _, out _), $"Reject nonfinite {key}");
				Assert(!TrySet(Defaults, key, invalid, out var unchanged, out _) && unchanged == Defaults, $"Reject invalid {key} edit");
			}
			foreach (int direction in new[] { -1, 1 })
			{
				double limit = direction < 0 ? control.Min : control.Max;
				Assert(TrySet(Defaults, key, direction * 100, out var capped, out _) && GetValue(capped, key) == limit,
					$"Clamp {key} to {limit}");
				Assert(TryAdjust(capped, key, direction, out var adjusted, out _) && adjusted == capped, $"Stop at {key} limit");
			}
		}
		Assert(TryNormalize(new(-1, 20, 0, 100, -2, 10, 0), out var normalized, out _)
			&& normalized == new MayhemSettings(.1, 2, .1, 4, .25, 4, .25), "Clamp all fields on configuration");
		Assert(!TrySet(Defaults, "unknown", 1, out _, out _) && !TryAdjust(Defaults, "fire", 0, out _, out _),
			"Reject unknown controls and empty adjustments");
	}

	private static void TestCommandValues()
	{
		foreach (var (key, text, expected) in new[] {
			("ability", "-50%", .5), ("fire_rate", "+50%", 1.5), ("item", "0%", 1d),
			("charge", "2x", 2d), ("duration", "0.5", .5), ("ULT", " −30% ", .7), ("reload", "2×", 2d)
		})
			Assert(TryParseCommandValue(key, text, out double value, out _) && value == expected, $"Parse {key} {text}");
		foreach (string text in new[] { "", "bad", "50%x", "NaN", "Infinity", "1e999" })
			Assert(!TryParseCommandValue("ability", text, out _, out string error) && error.Length > 0, $"Reject '{text}'");
		Assert(!TryParseCommandValue("unknown", "1", out _, out _), "Reject unknown command key");
	}

	private static void TestNativePlan()
	{
		Assert(ScaleCooldown(10, 20, .5) == 15, "Scale the interval, not the start time");
		Assert(ScaleCooldown(10, 9, .5) == 9 && ScaleCooldown(10, 20, 0) == 20 && ScaleCooldown(10, 20, double.NaN) == 20,
			"Ignore expired timers and invalid multipliers");

		// Defaults: Ability -50%, Ult -30% (needs -40% compensating UltCDR), Charge 2x (already covered by Ability -50%, no double scaling!), Fire +50%.
		var def = BuildNativePlan(Defaults);
		Assert(Math.Abs(def.ChargeFallbackScale - 1.0) < Epsilon, "Defaults need no charge fallback");
		Assert(def.Modifiers.Any(m => m.VData == ModCooldown && Math.Abs(m.Values["CooldownReduction"] - 50f) < 0.01f), "Defaults apply +50 CDR");
		Assert(def.Modifiers.Any(m => m.VData == ModUltAndDuration
			&& Math.Abs(m.Values["UltimateCooldownReduction"] - (-40f)) < 0.01f
			&& Math.Abs(m.Values["BonusAbilityDurationPercent"]) < 0.01f), "Defaults compensate ult to 0.7x");
		Assert(def.Modifiers.Any(m => m.VData == ModFireRate && Math.Abs(m.Values["BonusFireRate"] - 50f) < 0.01f), "Defaults apply +50 fire rate");
		Assert(def.Modifiers.All(m => m.VData != ModItemCooldown && m.VData != ModReloadSpeed), "Neutral settings add no modifier");

		// Regular-only (Ability 0.5, Charge 1.0): Charge fallback lifts 14s back to 28s (2.0x).
		var regOnly = BuildNativePlan(new MayhemSettings(0.5, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0));
		Assert(Math.Abs(regOnly.ChargeFallbackScale - 2.0) < Epsilon, "Regular-only uses 2x charge fallback");
		Assert(regOnly.Modifiers.Any(m => m.VData == ModUltAndDuration && Math.Abs(m.Values["UltimateCooldownReduction"] - (-100f)) < 0.01f),
			"Regular-only compensates ult back to 1.0x");

		var fastCharge = BuildNativePlan(Defaults with { ChargeSpeed = 4.0 });
		Assert(Math.Abs(fastCharge.ChargeFallbackScale - 0.5) < Epsilon, "4x charge halves the already halved interval");

		// Custom reload + duration + item cooldown.
		var custom = BuildNativePlan(new MayhemSettings(0.5, 0.7, 0.5, 2.0, 2.0, 1.5, 0.5));
		Assert(custom.Modifiers.Any(m => m.VData == ModItemCooldown && Math.Abs(m.Values["ItemCooldownReduction"] - 50f) < 0.01f), "Item CDR 50%");
		Assert(custom.Modifiers.Any(m => m.VData == ModReloadSpeed && Math.Abs(m.Values["ReloadSpeedMultipler"] - (-50f)) < 0.01f), "Reload 2x -> -50%");
		Assert(custom.Modifiers.Any(m => m.VData == ModUltAndDuration && Math.Abs(m.Values["BonusAbilityDurationPercent"] - (-50f)) < 0.01f), "Duration 0.5x -> -50%");

		// Neutral baseline emits zero modifiers.
		var neutral = BuildNativePlan(new MayhemSettings(1, 1, 1, 1, 1, 1, 1));
		Assert(neutral.Modifiers.Count == 0 && Math.Abs(neutral.ChargeFallbackScale - 1.0) < Epsilon, "Neutral settings emit no modifiers");
	}

	private static void TestLobby()
	{
		var state = new LobbyState();
		var original = state.Settings;
		Assert(!state.MayhemEnabled && !state.TrySetMayhemValue("fire", 2, out _)
			&& !state.TryAdjustMayhemValue("charge", 1, out _) && !state.TryResetMayhem(out _), "Disabled edits rejected");
		Assert(state.TrySetMayhemEnabled(true, out _) && state.Settings.Mayhem == Defaults, "Enable defaults");
		Assert(state.TrySetMayhemValue("ULT", .4, out _) && state.TryAdjustMayhemValue("charge", -1, out _)
			&& state.Mayhem == (Defaults with { UltimateCooldown = .4, ChargeSpeed = 1.75 }), "Set and step independently");
		string summary = state.BuildTextSummary();
		Assert(summary.Contains("Total Mayhem: ON") && DescribeLines(state.Mayhem).All(summary.Contains), "Chat reports effective values");
		Assert(state.TryResetMayhem(out _) && state.Settings.Mayhem == Defaults, "Reset while enabled");
		Assert(state.TrySetMayhemEnabled(false, out _) && state.Settings == original
			&& state.BuildTextSummary().Contains("Total Mayhem: OFF"), "Disable restores base rules");
		Assert(state.TrySetMayhemEnabled(true, out _) && state.TrySetMayhemValue("fire", 2, out _), "Customize before start");
		var locked = state.Settings;
		Assert(!state.TrySetMayhemEnabled(true, out _) && state.Settings == locked, "Repeated enable preserves edits");
		foreach (var evt in new[] { LobbyEvent.BeginStarting, LobbyEvent.MatchStarted, LobbyEvent.MatchEnded })
		{
			Assert(state.TryTransition(evt, out _), $"Transition {evt}");
			Assert(!state.TrySetMayhemEnabled(false, out _) && !state.TryResetMayhem(out _)
				&& !state.TrySetMayhemValue("fire", 1, out _) && !state.TryAdjustMayhemValue("charge", 1, out _)
				&& !state.TryConfigure(original, out _) && state.Settings == locked, $"Lock settings in {state.Phase}");
		}
	}

	private static void TestConfiguration()
	{
		var state = new LobbyState();
		foreach (var target in new[] { MatchTarget.Brawl, MatchTarget.Midtown })
		{
			var settings = new MatchSettings(target, Mayhem: new(ItemCooldown: .75));
			Assert(state.TryConfigure(settings, out string reason) && state.Settings == settings,
				$"Configure Mayhem for {settings.Title}: {reason}");
			Assert(!state.TryConfigure(settings with { Mayhem = new(ReloadSpeed: double.NaN) }, out _)
				&& state.Settings == settings, "Invalid configuration leaves settings intact");
			Assert(state.TryConfigure(settings with { Mayhem = new(ChargeSpeed: 10) }, out _)
				&& state.Settings.Mayhem == new MayhemSettings(ChargeSpeed: 4), "Normalize configured speed");
		}
		var current = state.Settings;
		Assert(!state.TryConfigure(current with { Target = MatchTarget.Harbor }, out _)
			&& !state.TryConfigure(new MatchSettings(MatchTarget.Brawl, Lootboxes: new(), Mayhem: current.Mayhem), out _)
			&& state.Settings == current,
			"Mayhem cannot bypass unverified Harbor or Brawl+Lootboxes restrictions");
		var lootMayhem = current with { Lootboxes = new() };
		Assert(state.TryConfigure(lootMayhem, out _) && state.Settings == lootMayhem,
			"Mayhem combines cleanly with Lootboxes under Normal rules");
	}

	private static void TestReconnect()
	{
		var state = new LobbyState();
		state.TrySetMayhemEnabled(true, out _);
		var ana = state.AddOrUpdateMember(0, 101, "Ana", false, 0);
		state.EditOverride("amber", "reload", "2x", out _);
		state.EditOverride("#0", "fire", "3x", out _);
		state.TryTransition(LobbyEvent.MatchStarted, out _);
		var before = state.ResolveMayhem(LobbyTeam.Amber, ana);
		state.RemoveMember(0);

		// The pawn can exist before the full connect, so TotalMayhem replans when this value changes.
		var early = state.ResolveMayhem(LobbyTeam.Amber, state.GetMember(4));
		var back = state.AddOrUpdateMember(4, 101, "Ana", false, 1);
		var after = state.ResolveMayhem(LobbyTeam.Amber, back);
		Assert(early != after && after == before && after is { FireRate: 3, ReloadSpeed: 2 }, "Reconnect restores the pawn's settings");
		var other = state.AddOrUpdateMember(0, 102, "Ben", false, 2);
		Assert(state.ResolveMayhem(LobbyTeam.Amber, other) == early, "The old slot holds only team settings");
	}

	public static void CheckControls(UINode tree, MayhemSettings settings, bool admin)
	{
		var section = UiTree.Nodes(tree).Single(n => n.Id == "mayhemSection");
		var nodes = UiTree.Nodes(section).ToList();
		UINode Find(string id) => nodes.SingleOrDefault(n => n.Id == id);
		bool enabled = settings != null;
		int adminButtons = enabled ? 3 + 2 * Controls.Count : 1;
		Assert(nodes.OfType<UIButton>().Count() == (admin ? adminButtons : 0), "Only admins get Mayhem buttons");
		if (admin)
			Assert(Find("btnMayhemToggle") is UIButton { ClickEvent: LobbyUi.EvMayhemToggle }, "Admin toggle");
		if (!enabled)
		{
			Assert(admin || Find("mayhemValue_off") is UILabel { Text: "Base rules (disabled)" }, "Show base rules");
			return;
		}
		if (admin)
			Assert(Find("btnMayhemReset") is UIButton { ClickEvent: LobbyUi.EvMayhemReset }, "Admin reset");
		foreach (var control in Controls)
		{
			string key = control.Key;
			string expected = admin ? FormatValue(key, GetValue(settings, key)) : DescribeLine(settings, control);
			Assert(Find("mayhemValue_" + key) is UILabel label && label.Text == expected, $"Effective {key} value");
			if (!admin) continue;
			foreach (var (button, step) in new[] { ("Minus", "-1"), ("Plus", "1") })
				Assert(Find($"btnMayhem{button}_{key}") is UIButton { ClickEvent: LobbyUi.EvMayhemAdjust } adjust
					&& adjust.ClickArgs.SequenceEqual([key, step]), $"{button} adjusts {key}");
		}
	}
}
