using DeadworksManaged.Api;

/// <summary>Plays the last player of a match for test_empty_match.py, because an offline server has no real clients.</summary>
public sealed partial class Plugin
{
	private const int PlayerSlot = 20;

	private int _polls = -1;

	/// <summary>The console still answers while the server hibernates, so this shows which clocks go on.</summary>
	[Command("probe_wait", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeWait(Caller caller)
	{
		if (_polls < 0)
		{
			_polls = 0;
			Timer.Every(500.Milliseconds(), () => _polls++);
		}
		caller.Reply($"[EmptyProbe] build={Build} real={Environment.TickCount64} curtime={GlobalVars.CurTime:0.00} timers={_polls}"
			+ $" phase={_lobby.Phase} changing={Server.IsChangingLevel} deadline={_lobby.EmptyMatch.Deadline ?? 0} end");
	}

	[Command("probe_warmup_off", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeWarmupOff(Caller caller)
	{
		if (_lobby.State.Warmup)
			_lobby.State.TryToggleRule("warmup");
		caller.Reply($"[EmptyProbe] warmup {(_lobby.State.Warmup ? "ON" : "OFF")}");
	}

	[Command("probe_player", ServerOnly = true, ConsoleOnly = true)]
	public void ProbePlayer(Caller caller, string action)
	{
		if (action == "leave")
		{
			_lobby.State.AddOrUpdateMember(PlayerSlot, 1, "Player", false, 0);
			OnClientDisconnect(new ClientDisconnectedEvent { Slot = PlayerSlot, Reason = ENetworkDisconnectionReason.NetworkDisconnectTimedout });
		}
		else if (action == "connect")
			OnClientConnect(new ClientConnectEvent { Slot = PlayerSlot, Name = "Player", SteamId = 1, IpAddress = "" });
		else // Skip most of the wait, so the test does not take minutes.
			_lobby.EmptyMatch.Restore(Environment.TickCount64 + 8000);
		ProbeWait(caller);
	}
}
