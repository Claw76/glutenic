/// <summary>
/// Keeps a match for a while after its last player left, so a crash or network failure does not end it.
/// All times are real milliseconds from <see cref="Environment.TickCount64"/>. An empty server hibernates,
/// which stops timers, so the end of the wait is also checked when somebody connects.
/// </summary>
public sealed class EmptyMatchWait
{
	public const long GraceMs = 180_000;

	/// <summary>When the match ends, or null while nobody is missing. A hot reload keeps it.</summary>
	public long? Deadline { get; private set; }

	public void Restore(long? deadline) => Deadline = deadline;

	/// <summary>Returns whether to reload at once, because the match is over anyway. Otherwise starts the wait again.</summary>
	public bool LastPlayerLeft(LobbyPhase phase, long now)
	{
		if (phase == LobbyPhase.PostGame)
			return true;
		Deadline = now + GraceMs;
		return false;
	}

	/// <summary>
	/// Returns whether the player is too late. Otherwise gives them the full time again to load the map.
	/// The wait goes on until they are in the game, because they can still drop out before that.
	/// </summary>
	public bool PlayerConnecting(long now)
	{
		if (IsOver(now))
			return true;
		if (Deadline != null)
			Deadline = now + GraceMs;
		return false;
	}

	public bool IsOver(long now) => now >= Deadline;

	public void Cancel() => Deadline = null;
}
