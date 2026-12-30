/// <summary>
/// Someone who leaves keeps their team, row and hero for a while, so a crash does not cost them the match.
/// All times come from <see cref="Now"/>, which goes on during a hot reload.
/// </summary>
public sealed partial class LobbyState
{
	public const long PlaceMs = EmptyMatchWait.GraceMs;

	internal Func<long> Now { get; init; } = () => Environment.TickCount64;

	/// <summary>Bots have no Steam ID to recognise them by, so after a map change they take these places in order.</summary>
	private readonly List<LobbyMember> _botPlaces = [];

	/// <summary>Whether a leaver's hero can be handed to someone else. Where everyone fights alone, a new hero is fairer.</summary>
	private bool CanTakeOver => !Settings.EveryoneAlone;

	private bool IsReserved(LobbyMember away) => away.IsAssigned && Now() < away.PlaceUntil;

	/// <summary>The hero stays on the map, so its row stays taken until somebody takes the hero over.</summary>
	private bool HoldsRow(LobbyMember away) => Phase is LobbyPhase.Starting or LobbyPhase.InMatch
		&& away.IsAssigned && (CanTakeOver || IsReserved(away));

	/// <summary>The place on this team that has been free the longest, or null.</summary>
	internal LobbyMember? FreePlace(LobbyTeam team) => Phase != LobbyPhase.InMatch || !CanTakeOver ? null
		: _returning.Values.Where(m => m.Team == team && m.IsAssigned && !IsReserved(m)).OrderBy(m => m.PlaceUntil).FirstOrDefault();

	/// <summary>Leavers whose time just ran out. Returns each of them once.</summary>
	internal List<LobbyMember> TakeExpiredPlaces()
	{
		var expired = Phase != LobbyPhase.InMatch || !CanTakeOver ? []
			: _returning.Values.Where(m => m.IsAssigned && !IsReserved(m) && !m.PlaceAnnounced).ToList();
		foreach (var away in expired)
			away.PlaceAnnounced = true;
		return expired;
	}

	/// <summary>Seats a spectator in a free place. The previous owner can only come back as a spectator.</summary>
	internal bool TryTakePlace(int slot, LobbyMember away, out string message)
	{
		message = "Only spectators can take over a hero.";
		if (Phase != LobbyPhase.InMatch || GetMember(slot) is not { IsAssigned: false, IsBot: false } member)
			return false;
		if (!_returning.ContainsValue(away) || FreePlace(away.Team) == null || IsReserved(away))
		{
			message = "That place is no longer free.";
			return false;
		}
		(member.Team, member.TeamRow, member.Hero) = (away.Team, away.TeamRow, away.Hero);
		member.HeroBeforePicker = null;
		member.WantsPlace = false;
		Vacate(away);
		message = $"{member.Name} takes over from {away.Name}.";
		return true;
	}

	internal void DropPlace(LobbyMember away) => Vacate(away);

	/// <summary>Why a full team is full, when a leaver still has a place on it.</summary>
	private string? DescribeReserved(LobbyTeam team) =>
		_returning.Values.Where(m => m.Team == team && HoldsRow(m) && IsReserved(m)).MinBy(m => m.PlaceUntil) is { } away
			? $"{away.Name}'s place is free in {FormatTime(away.PlaceUntil - Now())} if they do not return." : null;

	internal static string FormatTime(long ms)
	{
		long seconds = Math.Max(0, (ms + 999) / 1000);
		return $"{seconds / 60}:{seconds % 60:00}";
	}

	private static void Vacate(LobbyMember away) => (away.Team, away.TeamRow, away.Hero) = (LobbyTeam.Unassigned, -1, null);

	/// <summary>Someone dropped out again before they were back in the match.</summary>
	private void TryKeepPlace(LobbyMember member)
	{
		if (member.PreviousTeam is not (LobbyTeam.Amber or LobbyTeam.Sapphire))
			return;
		var rows = GetTeamSlots(member.PreviousTeam, member);
		int row = member.ReturnRow >= 0 && member.ReturnRow < rows.Length ? member.ReturnRow : -1;
		if (row >= 0 && rows[row] == null)
			(member.Team, member.TeamRow) = (member.PreviousTeam, row);
	}

	/// <summary>A new match keeps only reserved places. Someone may have taken the row while the lobby was open.</summary>
	private void ReseatReserved()
	{
		_botPlaces.Clear();
		foreach (var (id, away) in _returning.ToList())
		{
			if (!IsReserved(away) || !away.Hero.HasValue)
			{
				_returning.Remove(id);
				continue;
			}
			var (team, row) = (away.Team, away.TeamRow);
			away.Team = LobbyTeam.Unassigned;
			var rows = GetTeamSlots(team);
			if (row < 0 || row >= rows.Length || rows[row] != null)
				row = Array.IndexOf(rows, null);
			if (row < 0)
				_returning.Remove(id);
			else
				(away.Team, away.TeamRow) = (team, row);
		}
	}

	private void SeatReturningBot(LobbyMember bot)
	{
		if (Phase != LobbyPhase.Lobby || _botPlaces.Count == 0)
			return;
		var place = _botPlaces.Find(b => b.Name == bot.Name) ?? _botPlaces[0];
		_botPlaces.Remove(place);
		TryJoinTeam(bot.Slot, place.Team, place.TeamRow < MaxTeamSize ? place.TeamRow : -1, out _);
		bot.Hero = place.Hero;
	}
}
