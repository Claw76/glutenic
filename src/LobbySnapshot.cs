using DeadworksManaged.Api;

internal sealed class SavedLobby
{
	public string Map { get; set; } = "";
	public MatchRules Rules { get; set; }
	public LootboxSettings? Lootboxes { get; set; }
	public Dictionary<string, double>? Mayhem { get; set; }
	public bool HarborBalance { get; set; }
	public bool BattleRoyale { get; set; }
	public bool CcProtection { get; set; }
	public bool RareCorruption { get; set; }
	public bool ChristmasBroker { get; set; } = true;
	public TeamItemVariant AmberVariant { get; set; }
	public TeamItemVariant SapphireVariant { get; set; }
	public Dictionary<string, double> AmberMayhem { get; set; } = [];
	public Dictionary<string, double> SapphireMayhem { get; set; } = [];
	public LobbyPhase Phase { get; set; }
	public List<SavedMember> Members { get; set; } = [];
	public List<SavedMember> Returning { get; set; } = [];
}

internal sealed class SavedMember
{
	public int Slot { get; set; }
	public ulong SteamId { get; set; }
	public string Name { get; set; } = "";
	public bool IsBot { get; set; }
	public LobbyTeam Team { get; set; }
	public int TeamRow { get; set; } = -1;
	public Heroes? Hero { get; set; }
	public int? HeroBeforePicker { get; set; }
	public bool HasBootstrap { get; set; }
	public bool WelcomedVanilla { get; set; }
	public long ConnectedAtTicks { get; set; }
	public bool JoinPending { get; set; }
	public Dictionary<string, double> MayhemOverrides { get; set; } = [];
	public string MayhemTarget { get; set; } = "all";
}

public sealed partial class LobbyState
{
	internal SavedLobby Save() => new()
	{
		Map = Settings.Target.Map,
		Rules = Settings.Target.Rules,
		Lootboxes = Settings.Lootboxes,
		Mayhem = Settings.Mayhem is { } mayhem
			? MayhemPolicy.Controls.ToDictionary(c => c.Key, c => MayhemPolicy.GetValue(mayhem, c.Key)) : null,
		HarborBalance = Settings.HarborBalance != null,
		BattleRoyale = Settings.BattleRoyale != null,
		CcProtection = CcProtection,
		RareCorruption = RareCorruption,
		ChristmasBroker = ChristmasBroker,
		AmberVariant = AmberVariant,
		SapphireVariant = SapphireVariant,
		AmberMayhem = _amber,
		SapphireMayhem = _sapphire,
		Phase = Phase,
		Members = _members.Values.Select(Save).ToList(),
		Returning = _returning.Values.Select(Save).ToList(),
	};

	/// <summary>Replaces the whole lobby, including settings that are locked during a match.</summary>
	internal void Restore(SavedLobby saved)
	{
		Settings = new MatchSettings(
			MatchTarget.Find(saved.Map, saved.Rules),
			saved.Lootboxes,
			saved.Mayhem == null ? null : ApplyControls(MayhemPolicy.Defaults, saved.Mayhem),
			saved.HarborBalance ? new HarborBalanceSettings() : null,
			saved.BattleRoyale ? new BattleRoyaleSettings() : null);
		CcProtection = saved.CcProtection;
		RareCorruption = saved.RareCorruption;
		ChristmasBroker = saved.ChristmasBroker;
		AmberVariant = saved.AmberVariant;
		SapphireVariant = saved.SapphireVariant;
		CopyControls(saved.AmberMayhem, _amber);
		CopyControls(saved.SapphireMayhem, _sapphire);
		Phase = saved.Phase;

		ClearAll();
		foreach (var member in saved.Members)
		{
			_members[member.Slot] = Load(member);
			// Rows index an array, so re-check them against the new code's team size.
			TryJoinTeam(member.Slot, member.Team, member.TeamRow < MaxTeamSize ? member.TeamRow : -1, out _);
		}
		foreach (var member in saved.Returning)
		{
			var loaded = Load(member);
			loaded.Team = member.Team;
			loaded.TeamRow = member.TeamRow;
			_returning[member.SteamId] = loaded;
		}
	}

	private static SavedMember Save(LobbyMember member) => new()
	{
		Slot = member.Slot,
		SteamId = member.SteamId,
		Name = member.Name,
		IsBot = member.IsBot,
		Team = member.Team,
		TeamRow = member.TeamRow,
		Hero = member.Hero,
		HeroBeforePicker = member.HeroBeforePicker,
		HasBootstrap = member.HasBootstrap,
		WelcomedVanilla = member.WelcomedVanilla,
		ConnectedAtTicks = member.ConnectedAtTicks,
		JoinPending = member.JoinPending,
		MayhemOverrides = member.MayhemOverrides,
		MayhemTarget = member.MayhemTarget,
	};

	private static LobbyMember Load(SavedMember saved)
	{
		var member = new LobbyMember(saved.Slot, saved.SteamId, saved.Name, saved.IsBot, saved.ConnectedAtTicks)
		{
			Hero = saved.Hero,
			HeroBeforePicker = saved.HeroBeforePicker,
			HasBootstrap = saved.HasBootstrap,
			WelcomedVanilla = saved.WelcomedVanilla,
			JoinPending = saved.JoinPending,
			MayhemTarget = saved.MayhemTarget,
		};
		CopyControls(saved.MayhemOverrides, member.MayhemOverrides);
		return member;
	}

	// The new code may have added or removed Mayhem controls.
	private static void CopyControls(Dictionary<string, double> from, Dictionary<string, double> to)
	{
		to.Clear();
		foreach (var (key, value) in from)
			if (MayhemPolicy.TryFindControl(key, out var control))
				to[control.Key] = value;
	}

	private static MayhemSettings ApplyControls(MayhemSettings settings, Dictionary<string, double> values)
	{
		foreach (var (key, value) in values)
			if (MayhemPolicy.TryFindControl(key, out var control))
				settings = MayhemPolicy.WithValue(settings, control.Key, value);
		return settings;
	}
}
