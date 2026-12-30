public sealed partial class LobbyState
{
	private readonly Dictionary<string, double> _amber = [];
	private readonly Dictionary<string, double> _sapphire = [];

	private void ClearOverrides()
	{
		_amber.Clear();
		_sapphire.Clear();
		foreach (var member in Members.Concat(_returning.Values))
		{
			member.MayhemOverrides.Clear();
			member.MayhemTarget = "all";
		}
	}

	private LobbyMember? TargetPlayer(string target) =>
		target.StartsWith('#') && int.TryParse(target.AsSpan(1), out int slot) ? GetMember(slot) : null;

	private Dictionary<string, double>? Overrides(string target) => target switch
	{
		"amber" => _amber,
		"sapphire" => _sapphire,
		_ => TargetPlayer(target)?.MayhemOverrides,
	};

	public string TargetLabel(string target) => TargetPlayer(target) is { } member
		? $"#{member.Slot} {member.Name}" : target;

	public void CycleMayhemTarget(LobbyMember viewer)
	{
		var targets = new List<string> { "all", "amber", "sapphire" };
		targets.AddRange(Members.OrderBy(m => m.Slot).Select(m => $"#{m.Slot}"));
		viewer.MayhemTarget = targets[(targets.IndexOf(viewer.MayhemTarget) + 1) % targets.Count];
	}

	public MayhemSettings ResolveMayhem(LobbyTeam team, LobbyMember? player)
	{
		var shared = Overrides(team == LobbyTeam.Amber ? "amber" : team == LobbyTeam.Sapphire ? "sapphire" : "");
		var settings = Mayhem;
		foreach (var (key, value) in (shared ?? []).Concat(player?.MayhemOverrides ?? []))
			settings = MayhemPolicy.WithValue(settings, key, value);
		return settings;
	}

	public MayhemSettings TargetSettings(string target)
	{
		var player = TargetPlayer(target);
		return ResolveMayhem(target switch
		{
			"amber" => LobbyTeam.Amber,
			"sapphire" => LobbyTeam.Sapphire,
			_ => player?.Team ?? LobbyTeam.Unassigned
		}, player);
	}

	public bool HasOverride(string target, string key) => Overrides(target)?.ContainsKey(key) == true;

	public bool EditOverride(string target, string key, string value, out string message)
	{
		message = "Enable Mayhem in the lobby and select amber, sapphire or #slot.";
		if (Phase != LobbyPhase.Lobby || !MayhemEnabled || Overrides(target) is not { } edits)
			return false;
		if (key == "reset")
		{
			edits.Clear();
			message = $"{TargetLabel(target)} now inherits all Mayhem settings.";
			return true;
		}
		if (!MayhemPolicy.TryFindControl(key, out var control))
		{
			message = "Unknown Mayhem setting.";
			return false;
		}
		if (value == "inherit")
		{
			edits.Remove(control.Key);
			message = $"{TargetLabel(target)} now inherits {control.Label}.";
			return true;
		}
		var current = TargetSettings(target);
		MayhemSettings updated;
		if (value is "step+" or "step-")
		{
			if (!MayhemPolicy.TryAdjust(current, key, value == "step+" ? 1 : -1, out updated, out message))
				return false;
		}
		else if (!MayhemPolicy.TryParseCommandValue(key, value, out double parsed, out message)
			|| !MayhemPolicy.TrySet(current, key, parsed, out updated, out message))
			return false;
		edits[control.Key] = MayhemPolicy.GetValue(updated, control.Key);
		message = $"{TargetLabel(target)}: {message}";
		return true;
	}
}
