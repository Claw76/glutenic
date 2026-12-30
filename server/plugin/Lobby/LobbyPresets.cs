/// <summary>Applies a saved preset with the same checks as the settings commands.</summary>
public sealed partial class LobbyState
{
	/// <summary>
	/// Applies all of the preset or nothing. Mayhem overrides of single players are not part of a
	/// preset: they stay while Total Mayhem is on and end when the preset turns it off.
	/// </summary>
	internal bool TryLoadPreset(SavedSettings preset, out string message)
	{
		if (!CanEdit(out message))
			return false;
		if (PresetProblem(preset) is { } problem)
		{
			message = problem;
			return false;
		}
		if (!TryConfigure(ReadMatch(preset), out message))
			return false;
		if (!MayhemEnabled)
			ClearOverrides();
		RestoreRules(preset);
		AllowWarmup();
		message = $"{Settings.Title} on {Settings.Target.MapName}."
			+ (Members.Any(m => m.MayhemOverrides.Count > 0) ? " Mayhem overrides of single players stay." : "");
		return true;
	}

	/// <summary>The file can be edited by hand or come from another version, so check what the commands cannot produce.</summary>
	private static string? PresetProblem(SavedSettings preset)
	{
		if (!MatchTarget.All.Any(t => t.Map == preset.Map && t.Rules == preset.Rules)
			|| !Enum.IsDefined(preset.AmberVariant) || !Enum.IsDefined(preset.SapphireVariant)
			|| preset.Lootboxes is { } loot && !(Enum.IsDefined(loot.Pool) && Enum.IsDefined(loot.Layout)))
			return "The preset has an unknown map, mode or option.";
		if (preset.Mayhem == null && preset.AmberMayhem.Count + preset.SapphireMayhem.Count > 0)
			return "The preset has team Mayhem values, but Total Mayhem is off.";
		foreach (var (key, value) in (preset.Mayhem ?? []).Concat(preset.AmberMayhem).Concat(preset.SapphireMayhem))
		{
			if (!MayhemPolicy.TryFindControl(key, out var control))
				return $"The preset has an unknown Mayhem setting '{key}'.";
			if (!(value >= control.Min && value <= control.Max))
				return $"The preset's value for {control.Label} is outside {MayhemPolicy.FormatValue(control.Key, control.Min)} to {MayhemPolicy.FormatValue(control.Key, control.Max)}.";
		}
		return null;
	}
}
