using System.Globalization;

/// <summary>The current host can hand the role to another player.</summary>
public sealed partial class LobbyState
{
	/// <summary>Steam ID of the player who was made host, or 0. It ends when that player leaves.</summary>
	private ulong _chosenHost;

	private bool HasAdmin(Func<int, bool> isAdmin) => _members.Values.Any(m => !m.IsBot && isAdmin(m.Slot));

	private bool IsChosenHost(LobbyMember member) => !member.IsBot && member.SteamId != 0 && member.SteamId == _chosenHost;

	public string DescribeHost(Func<int, bool> isAdmin)
	{
		var hosts = _members.Values.Where(m => IsHost(m.Slot, isAdmin)).OrderBy(m => m.Slot).Select(m => m.Name).ToList();
		return hosts.Count == 0 ? "There is no lobby host yet."
			: HasAdmin(isAdmin) ? $"Connected admins host the lobby: {string.Join(", ", hosts)}."
			: $"The lobby host is {hosts[0]}.";
	}

	/// <summary>Changes nothing unless the query names exactly one player. The caller checks who may do this.</summary>
	/// <param name="query">A player name, a part of one, or #slot.</param>
	public bool TryHandOverHost(string query, Func<int, bool> isAdmin, out string message)
	{
		if (HasAdmin(isAdmin))
		{
			message = "The host role cannot be handed over while an admin is connected, because admins are always the hosts.";
			return false;
		}
		var matches = FindMembers(query.Trim());
		var players = matches.Where(m => !m.IsBot).ToList();
		if (players.Count != 1)
		{
			message = players.Count > 1 ? $"Several players match '{query}': {ListMembers(players)}. Use /host #slot."
				: matches.Count > 0 ? "Bots cannot be the lobby host."
				: $"No player matches '{query}'. Players: {ListMembers(_members.Values.Where(m => !m.IsBot))}.";
			return false;
		}
		var player = players[0];
		if (IsHost(player.Slot, isAdmin))
			message = $"{player.Name} is already the lobby host.";
		else if (player.SteamId == 0)
			message = $"{player.Name} has no Steam ID yet. Try again in a moment.";
		else
		{
			_chosenHost = player.SteamId;
			message = $"{player.Name} is now the lobby host.";
			return true;
		}
		return false;
	}

	/// <summary>An exact name wins over names that only contain the query.</summary>
	private List<LobbyMember> FindMembers(string query)
	{
		if (query.StartsWith('#') && int.TryParse(query.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int slot))
			return GetMember(slot) is { } member ? [member] : [];
		var exact = _members.Values.Where(m => m.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
		return exact.Count > 0 || query.Length == 0 ? exact
			: _members.Values.Where(m => m.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
	}

	private static string ListMembers(IEnumerable<LobbyMember> members) =>
		string.Join(", ", members.OrderBy(m => m.Slot).Select(m => $"#{m.Slot} {m.Name}"));
}
