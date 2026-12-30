/// <summary>A match that starts after the map reloaded and its players are back.</summary>
/// <param name="Expected">Steam IDs of the players to wait for.</param>
public sealed record PendingStart(string StartedBy, IReadOnlySet<ulong> Expected)
{
	/// <summary>Counts from the moment the map loaded. Loading Midtown from a hard disk can take a minute.</summary>
	public const long WaitMs = 90_000;

	/// <summary>Null while the map still loads.</summary>
	public long? Deadline { get; internal set; }
}

public enum StartDecision { Wait, Start, Cancel }

/// <summary>Warmup before the match, and starting the match after a map reload.</summary>
public sealed partial class LobbyState
{
	/// <summary>Whether players can fight on the map while the lobby is open.</summary>
	public bool Warmup { get; private set; } = true;

	/// <summary>Whether this map load can have a warmup. It always uses Normal rules.</summary>
	public bool WarmupMap { get; internal set; }

	/// <summary>The engine has left its pregame for the warmup. Only a map load ends that.</summary>
	public bool WarmupRunning { get; internal set; }

	public PendingStart? Pending { get; private set; }

	/// <summary>The rules to load now. They differ from the match's own during a warmup.</summary>
	public MatchTarget LoadTarget => WarmupMap ? MatchTarget.Find(Settings.Target.Map, MatchRules.Normal) : Settings.Target;

	/// <summary>Decides what a new map load is for.</summary>
	internal void BeginMap()
	{
		WarmupRunning = false;
		WarmupMap = Warmup && Pending == null;
		if (Pending != null)
			Pending.Deadline = Now() + PendingStart.WaitMs;
	}

	internal void BeginPendingStart(string startedBy) => Pending = new PendingStart(startedBy,
		GetAssignedMembers().Where(m => !m.IsBot && m.SteamId != 0).Select(m => m.SteamId).ToHashSet());

	/// <summary>Opens the lobby again. A warmup can follow if the loaded rules allow it.</summary>
	internal void CancelPendingStart()
	{
		Pending = null;
		AllowWarmup();
	}

	/// <summary>The engine could not change the map, so everyone is still here.</summary>
	internal void MapChangeFailed()
	{
		foreach (var member in _members.Values)
			if (_returning.GetValueOrDefault(member.SteamId) == member)
				_returning.Remove(member.SteamId);
		_botPlaces.Clear();
		CancelPendingStart();
	}

	private void AllowWarmup()
	{
		if (!WarmupRunning && Phase == LobbyPhase.Lobby)
			WarmupMap = Warmup && LoadedRules == MatchRules.Normal;
	}

	/// <summary>Names of the players the start still waits for.</summary>
	public IReadOnlyList<string> MissingPlayers()
	{
		if (Pending is not { } pending)
			return [];
		var here = _members.Values.Select(m => m.SteamId).ToHashSet();
		return [.. pending.Expected.Where(id => !here.Contains(id))
			.Select(id => _returning.GetValueOrDefault(id)?.Name ?? "a player").Concat(_botPlaces.Where(b => b.IsAssigned).Select(b => b.Name))];
	}

	/// <summary>Whoever is still missing at the deadline keeps their reserved place in the match.</summary>
	public StartDecision DecidePendingStart(out string reason)
	{
		reason = "";
		if (Pending?.Deadline is not { } deadline)
			return StartDecision.Wait;
		bool ready = CanStartMatch(out reason);
		if (ready && MissingPlayers().Count == 0)
			return StartDecision.Start;
		if (Now() < deadline)
			return StartDecision.Wait;
		return ready ? StartDecision.Start : StartDecision.Cancel;
	}

	/// <summary>Everyone who still has to pick a team or a hero. Spectators do not count.</summary>
	public IReadOnlyList<string> NotReady() => [.. _members.Values
		.Where(m => m.Team != LobbyTeam.Spectator && !m.IsReady && (!m.IsBot || m.IsAssigned)).OrderBy(m => m.Slot).Select(m => m.Name)];
}
