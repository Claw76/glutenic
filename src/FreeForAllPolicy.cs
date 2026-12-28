/// <param name="Team">The combat team, which nobody else is on. 0 after someone else needed it.</param>
public sealed record FreeForAllPlayer(ulong Key, int Team, string Name, int Score = 0);

/// <summary>Combat teams and scores of one Free For All. Players can leave, return and join late.</summary>
public sealed class FreeForAllState(int killLimit)
{
	private readonly List<FreeForAllPlayer> _players = [];

	public int KillLimit { get; } = killLimit;
	public IReadOnlyList<FreeForAllPlayer> Players => _players;
	public FreeForAllPlayer? Winner => _players.Find(p => p.Score >= KillLimit);
	public IEnumerable<FreeForAllPlayer> Leaderboard => _players.OrderByDescending(p => p.Score);

	public FreeForAllPlayer? Find(ulong key) => _players.Find(p => p.Key == key);

	/// <summary>
	/// Returns the player with a team of their own. Someone who returns keeps the score, and also the team
	/// unless every other one was taken by the players in <paramref name="present"/>.
	/// </summary>
	public FreeForAllPlayer Join(ulong key, string name, IReadOnlySet<ulong> present)
	{
		var known = Find(key);
		if (known is { Team: not 0 })
			return known;
		var teams = Enumerable.Range(SoloTeams.First, SoloTeams.Count);
		int team = teams.Except(_players.Select(p => p.Team)).FirstOrDefault();
		if (team == 0)
		{
			int absent = _players.FindIndex(p => p.Team != 0 && !present.Contains(p.Key));
			if (absent < 0)
				throw new InvalidOperationException("Every solo team is in use.");
			team = _players[absent].Team;
			_players[absent] = _players[absent] with { Team = 0 };
		}
		var player = (known ?? new FreeForAllPlayer(key, team, name)) with { Team = team };
		if (known == null)
			_players.Add(player);
		else
			_players[_players.IndexOf(known)] = player;
		return player;
	}

	/// <summary>The attacker with the new score, or null if this kill does not count.</summary>
	public FreeForAllPlayer? RecordKill(ulong attacker, ulong victim)
	{
		int index = _players.FindIndex(p => p.Key == attacker);
		if (Winner != null || attacker == victim || index < 0 || Find(victim) == null)
			return null;
		return _players[index] = _players[index] with { Score = _players[index].Score + 1 };
	}

	public void Restore(IEnumerable<FreeForAllPlayer> players)
	{
		_players.Clear();
		_players.AddRange(players);
	}
}

internal static class FreeForAllPolicy
{
	public const int MinKillLimit = 1;
	public const int MaxKillLimit = 99;

	public static string? Problem(FreeForAllSettings settings) => settings.KillLimit is < MinKillLimit or > MaxKillLimit
		? $"The Free For All kill limit must be between {MinKillLimit} and {MaxKillLimit}." : null;

	public static string Goal(FreeForAllSettings settings) =>
		$"First to {settings.KillLimit} kill{(settings.KillLimit == 1 ? "" : "s")}";

	public static string Rules(FreeForAllSettings settings) =>
		$"Everyone fights alone. {Goal(settings)} wins. You respawn at a shop away from the others. There are no troopers or objectives.";

	/// <summary>Index of the spot whose nearest enemy is the farthest away.</summary>
	public static int SafestSpot(IReadOnlyList<System.Numerics.Vector3> spots, IReadOnlyCollection<System.Numerics.Vector3> enemies) =>
		Enumerable.Range(0, spots.Count).MaxBy(i => enemies.Select(e => System.Numerics.Vector3.Distance(e, spots[i])).DefaultIfEmpty(0).Min());
}

/// <summary>What the engine does not know about a running Free For All.</summary>
internal sealed class SavedFreeForAll
{
	public List<FreeForAllPlayer> Players { get; set; } = [];
	public bool OutcomeApplied { get; set; }
}
