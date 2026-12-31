/// <summary>Votes to give up a match. More than half of a team's connected players must agree within a minute.</summary>
public sealed class ForfeitVote
{
	public const long WindowMs = 60_000;

	private readonly Dictionary<ulong, long> _votes = [];

	public void Clear() => _votes.Clear();

	public Dictionary<ulong, long> Save() => new(_votes);

	public void Restore(Dictionary<ulong, long> votes)
	{
		_votes.Clear();
		foreach (var (voter, at) in votes)
			_votes[voter] = at;
	}

	public static int Needed(int teammates) => teammates / 2 + 1;

	/// <summary>Records a vote and returns how many of this team's connected players agree now.</summary>
	/// <param name="team">Steam IDs of the connected players on the voter's team.</param>
	public int Vote(ulong voter, IReadOnlyCollection<ulong> team, long now)
	{
		_votes[voter] = now;
		return team.Count(id => _votes.TryGetValue(id, out long at) && now - at < WindowMs);
	}
}
