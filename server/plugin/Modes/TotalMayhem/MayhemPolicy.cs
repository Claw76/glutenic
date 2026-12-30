using System.Globalization;

public sealed record MayhemControlInfo(
	string Key, string Label, double Min, double Max, double Step,
	Func<MayhemSettings, double> Get, Func<MayhemSettings, double, MayhemSettings> With, params string[] Aliases);

public sealed record MayhemNativeSpec(string VData, IReadOnlyDictionary<string, float> Values);

public sealed record MayhemNativePlan(
	IReadOnlyList<MayhemNativeSpec> Modifiers,
	double ChargeFallbackScale);

/// <summary>
/// Pure Total Mayhem rules shared by the lobby UI, chat and runtime.
/// </summary>
public static class MayhemPolicy
{
	public const double Epsilon = 0.0001;
	private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

	public static readonly MayhemSettings Defaults = new();

	public static readonly IReadOnlyList<MayhemControlInfo> Controls =
	[
		new("ability", "Regular ability cooldown", 0.1, 2.0, 0.05, s => s.AbilityCooldown,
			(s, value) => s with { AbilityCooldown = value }, "regular", "cooldowns", "abilitycooldown"),
		new("ultimate", "Ultimate cooldown", 0.1, 2.0, 0.05, s => s.UltimateCooldown,
			(s, value) => s with { UltimateCooldown = value }, "ult", "ultimatecooldown"),
		new("item", "Active item cooldown", 0.1, 2.0, 0.05, s => s.ItemCooldown,
			(s, value) => s with { ItemCooldown = value }, "items", "itemcooldown"),
		new("charge", "Charge recovery speed", 0.25, 4.0, 0.25, s => s.ChargeSpeed,
			(s, value) => s with { ChargeSpeed = value }, "charges", "chargespeed"),
		new("reload", "Reload speed", 0.25, 4.0, 0.05, s => s.ReloadSpeed,
			(s, value) => s with { ReloadSpeed = value }, "reloadspeed"),
		new("fire", "Fire rate", 0.25, 4.0, 0.05, s => s.FireRate,
			(s, value) => s with { FireRate = value }, "firerate"),
		new("duration", "Ability duration", 0.25, 4.0, 0.05, s => s.AbilityDuration,
			(s, value) => s with { AbilityDuration = value }, "abilityduration"),
	];

	private static readonly Dictionary<string, MayhemControlInfo> ControlsByName = Controls
		.SelectMany(control => control.Aliases.Append(control.Key), (control, name) => (control, name))
		.ToDictionary(c => c.name, c => c.control, StringComparer.OrdinalIgnoreCase);

	public static bool TryFindControl(string? key, out MayhemControlInfo info) =>
		ControlsByName.TryGetValue((key ?? "").Trim().Replace("_", ""), out info!);

	private static bool TryFindControl(string key, out MayhemControlInfo info, out string error)
	{
		error = $"Unknown Total Mayhem control '{key}'. Use: {string.Join(", ", Controls.Select(c => c.Key))}.";
		return TryFindControl(key, out info);
	}

	public static double GetValue(MayhemSettings settings, string key) => ControlsByName[key].Get(settings);

	public static MayhemSettings WithValue(MayhemSettings settings, string key, double value) =>
		ControlsByName[key].With(settings, value);

	public static bool TryNormalize(MayhemSettings input, out MayhemSettings normalized, out string error)
	{
		normalized = input;
		error = "Total Mayhem values must be finite numbers.";
		foreach (var control in Controls)
		{
			double value = control.Get(input);
			if (!double.IsFinite(value))
				return false;
			normalized = control.With(normalized, Math.Clamp(value, control.Min, control.Max));
		}
		return true;
	}

	public static bool TrySet(MayhemSettings current, string key, double value, out MayhemSettings updated, out string message)
	{
		updated = current;
		if (!TryFindControl(key, out var info, out message))
			return false;
		if (!double.IsFinite(value))
		{
			message = $"{info.Label} must be a finite number.";
			return false;
		}
		double clamped = Math.Clamp(value, info.Min, info.Max);
		updated = info.With(current, clamped);
		message = $"{info.Label} set to {FormatValue(info.Key, clamped)}" + (Math.Abs(clamped - value) > Epsilon
			? $" (clamped to {info.Min.ToString("0.##", Culture)}x–{info.Max.ToString("0.##", Culture)}x)." : ".");
		return true;
	}

	public static bool TryAdjust(MayhemSettings current, string key, int direction, out MayhemSettings updated, out string message)
	{
		updated = current;
		if (!TryFindControl(key, out var info, out message))
			return false;
		if (direction is not (-1 or 1))
		{
			message = "Adjustment must be one step.";
			return false;
		}
		double next = Math.Clamp(info.Get(current) + direction * info.Step, info.Min, info.Max);
		return TrySet(current, key, next, out updated, out message);
	}

	public static bool TryParseCommandValue(string key, string? raw, out double value, out string error)
	{
		value = 0;
		if (!TryFindControl(key, out var info, out error))
			return false;
		string text = (raw ?? "").Trim().ToLowerInvariant().Replace('−', '-').Replace('×', 'x');
		bool percent = text.EndsWith('%');
		if (percent || text.EndsWith('x'))
			text = text[..^1];
		error = $"Invalid value for {info.Label}. Use a multiplier like 0.5 or 2x, or a signed change like -50%.";
		if (!double.TryParse(text, NumberStyles.Float, Culture, out double parsed))
			return false;
		value = percent ? 1.0 + parsed / 100.0 : parsed;
		return double.IsFinite(value);
	}

	public static string FormatValue(string key, double value)
	{
		string multiplier = value.ToString("0.##", Culture) + "x";
		return key == "charge" ? multiplier : $"{FormatPercent(value)} ({multiplier})";
	}

	public static string DescribeLine(MayhemSettings settings, MayhemControlInfo info) =>
		$"{info.Label}: {FormatValue(info.Key, GetValue(settings, info.Key))}";

	public static IReadOnlyList<string> DescribeLines(MayhemSettings settings) =>
		Controls.Select(c => DescribeLine(settings, c)).ToList();

	public static string DescribeSummary(MayhemSettings settings) =>
		string.Join(", ", DescribeLines(settings));

	private static string FormatPercent(double multiplier)
	{
		double percent = (multiplier - 1.0) * 100.0;
		if (Math.Abs(percent) < 0.05)
			percent = 0;
		string sign = percent > 0 ? "+" : "";
		string number = Math.Abs(percent - Math.Round(percent)) < 0.05
			? Math.Round(percent).ToString("0", Culture)
			: percent.ToString("0.#", Culture);
		return sign + number + "%";
	}

	public static float ScaleCooldown(float start, float end, double multiplier)
	{
		float interval = end - start;
		if (!(interval > 0f) || !double.IsFinite(multiplier) || multiplier <= 0)
			return end;
		return start + interval * (float)multiplier;
	}

	// ─── Native Deadlock modifier plan ──

	public const string ModCooldown = "upgrade_magic_tempo/modifier_intrinsic_base";
	public const string ModUltAndDuration = "upgrade_diviners_kevlar/modifier_diviners_kevlar";
	public const string ModItemCooldown = "upgrade_transcendent_cooldown/modifier_intrinsic_base";
	public const string ModFireRate = "ability_vampirebat_batblink/buff";
	public const string ModReloadSpeed = "upgrade_reload_speed/modifier_intrinsic_base";

	/// <summary>
	/// Translates Mayhem settings into stock modifiers and a per-charge timer correction.
	/// </summary>
	public static MayhemNativePlan BuildNativePlan(MayhemSettings settings)
	{
		static float Bonus(double multiplier) => (float)((multiplier - 1.0) * 100.0);
		static float Reduction(double multiplier) => (float)((1.0 - multiplier) * 100.0);

		var plan = new List<MayhemNativeSpec>();
		void Add(string vdata, Dictionary<string, float> values)
		{
			if (values.Values.Any(value => Math.Abs(value) > 0.01f))
				plan.Add(new(vdata, values));
		}

		Add(ModCooldown, new() { ["CooldownReduction"] = Reduction(settings.AbilityCooldown) });
		// Native CooldownReduction scales both regular abilities and ultimates
		// multiplicatively; compensate with UltimateCooldownReduction so ultimate
		// cooldown reaches its exact independent target.
		Add(ModUltAndDuration, new()
		{
			["UltimateCooldownReduction"] = Reduction(settings.UltimateCooldown / settings.AbilityCooldown),
			["BonusAbilityDurationPercent"] = Bonus(settings.AbilityDuration),
		});
		// Native CooldownReduction does not affect active items.
		Add(ModItemCooldown, new()
		{
			["CooldownReduction"] = 0f,
			["ItemCooldownReduction"] = Reduction(settings.ItemCooldown),
			["OutOfCombatHealthRegen"] = 0f,
		});
		Add(ModFireRate, new() { ["BonusFireRate"] = Bonus(settings.FireRate) });
		Add(ModReloadSpeed, new() { ["ReloadSpeedMultipler"] = Bonus(1.0 / settings.ReloadSpeed) });

		// Positive native CooldownReduction already reduces charged-ability recharge
		// by AbilityCooldown (negative CDR leaves charge recharge at 1.0x).
		return new MayhemNativePlan(plan, 1.0 / settings.ChargeSpeed / Math.Min(1.0, settings.AbilityCooldown));
	}
}
