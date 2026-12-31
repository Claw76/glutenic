using DeadworksManaged.Api;

/// <summary>Match settings without players. A hot reload snapshot and a saved preset both contain them.</summary>
internal class SavedSettings
{
	public string Map { get; set; } = "";
	public MatchRules Rules { get; set; }
	public LootboxSettings? Lootboxes { get; set; }
	public Dictionary<string, double>? Mayhem { get; set; }
	public bool HarborBalance { get; set; }
	public bool BattleRoyale { get; set; }
	public FreeForAllSettings? FreeForAll { get; set; }
	public bool CcProtection { get; set; }
	public bool RareCorruption { get; set; }
	public bool ChristmasBroker { get; set; } = true;
	public bool Warmup { get; set; } = true;
	public TeamItemVariant AmberVariant { get; set; }
	public TeamItemVariant SapphireVariant { get; set; }
	public Dictionary<string, double> AmberMayhem { get; set; } = [];
	public Dictionary<string, double> SapphireMayhem { get; set; } = [];
}

internal sealed class SavedLobby : SavedSettings
{
	public LobbyPhase Phase { get; set; }
	public List<SavedMember> Members { get; set; } = [];
	public List<SavedMember> Returning { get; set; } = [];
	public ulong ChosenHost { get; set; }
	public bool WarmupMap { get; set; }
	public bool WarmupRunning { get; set; }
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
	public long PlaceUntil { get; set; }
	public LobbyTeam PreviousTeam { get; set; }
	public bool PlaceAnnounced { get; set; }
	public bool WantsPlace { get; set; }
	public int ReturnRow { get; set; } = -1;
	public Dictionary<string, double> MayhemOverrides { get; set; } = [];
	public string MayhemTarget { get; set; } = "all";
}

public sealed partial class LobbyState
{
	internal SavedSettings SaveSettings() => SaveSettings(new SavedSettings());

	private T SaveSettings<T>(T saved) where T : SavedSettings
	{
		saved.Map = Settings.Target.Map;
		saved.Rules = Settings.Target.Rules;
		saved.Lootboxes = Settings.Lootboxes;
		saved.Mayhem = Settings.Mayhem is { } mayhem
			? MayhemPolicy.Controls.ToDictionary(c => c.Key, c => MayhemPolicy.GetValue(mayhem, c.Key)) : null;
		saved.HarborBalance = Settings.HarborBalance != null;
		saved.BattleRoyale = Settings.BattleRoyale != null;
		saved.FreeForAll = Settings.FreeForAll;
		saved.CcProtection = CcProtection;
		saved.RareCorruption = RareCorruption;
		saved.ChristmasBroker = ChristmasBroker;
		saved.Warmup = Warmup;
		saved.AmberVariant = AmberVariant;
		saved.SapphireVariant = SapphireVariant;
		saved.AmberMayhem = new(_amber);
		saved.SapphireMayhem = new(_sapphire);
		return saved;
	}

	internal SavedLobby Save() => SaveSettings(new SavedLobby
	{
		Phase = Phase,
		Members = _members.Values.Select(Save).ToList(),
		ChosenHost = _chosenHost,
		WarmupMap = WarmupMap,
		WarmupRunning = WarmupRunning,
		Returning = _returning.Values.Select(Save).ToList(),
	});

	private static MatchSettings ReadMatch(SavedSettings saved) => new(
		MatchTarget.Find(saved.Map, saved.Rules),
		saved.Lootboxes,
		saved.Mayhem == null ? null : ApplyControls(MayhemPolicy.Defaults, saved.Mayhem),
		saved.HarborBalance ? new HarborBalanceSettings() : null,
		saved.BattleRoyale ? new BattleRoyaleSettings() : null,
		saved.FreeForAll);

	private void RestoreRules(SavedSettings saved)
	{
		CcProtection = saved.CcProtection;
		RareCorruption = saved.RareCorruption;
		ChristmasBroker = saved.ChristmasBroker;
		Warmup = saved.Warmup;
		AmberVariant = saved.AmberVariant;
		SapphireVariant = saved.SapphireVariant;
		CopyControls(saved.AmberMayhem, _amber);
		CopyControls(saved.SapphireMayhem, _sapphire);
	}

	/// <summary>Replaces the whole lobby, including settings that are locked during a match.</summary>
	internal void Restore(SavedLobby saved)
	{
		Settings = ReadMatch(saved);
		RestoreRules(saved);
		Phase = saved.Phase;

		ClearAll();
		_chosenHost = saved.ChosenHost;
		(WarmupMap, WarmupRunning, Pending) = (saved.WarmupMap, saved.WarmupRunning, null);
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
		PlaceUntil = member.PlaceUntil,
		PreviousTeam = member.PreviousTeam,
		PlaceAnnounced = member.PlaceAnnounced,
		WantsPlace = member.WantsPlace,
		ReturnRow = member.ReturnRow,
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
			PlaceUntil = saved.PlaceUntil,
			PreviousTeam = saved.PreviousTeam,
			PlaceAnnounced = saved.PlaceAnnounced,
			WantsPlace = saved.WantsPlace,
			ReturnRow = saved.ReturnRow,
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
