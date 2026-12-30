using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;

/// <summary>
/// A small line at the top of the screen for players whose lobby is hidden, and the bar before a match starts.
/// It never takes the cursor.
/// </summary>
internal sealed class LobbyStatusUi
{
	public const string PanelId = "sb_lobby_status";
	private const string BarId = "startBarFill";
	private const string BoxStyle = "horizontal-align: center; margin-top: 96px; padding: 7px 18px; background-color: #0D0F0DD8; " +
		"border: 1px solid #FFFFFF22; border-radius: 3px";
	private const string TextStyle = "horizontal-align: center; font-size: 16px; color: #EFE7D6";

	/// <summary>What each slot sees now, so an unchanged line is not sent again.</summary>
	private readonly Dictionary<int, string> _shown = [];
	private long _countdownEnd;
	private float _countdownSeconds;

	public void Show(int slot, string? text)
	{
		if (_shown.GetValueOrDefault(slot) == text)
			return;
		if (text == null)
			Hide(slot);
		else if (UI.HasClientBootstrap(slot))
		{
			UI.Panel(PanelId).BuildLayout(RecipientFilter.Single(slot), BuildLine(text));
			_shown[slot] = text;
		}
	}

	public void StartCountdown(float seconds)
	{
		HideAll();
		(_countdownSeconds, _countdownEnd) = (seconds, Environment.TickCount64 + (long)(seconds * 1000));
	}

	/// <summary>
	/// Shows the bar to everyone who does not have it yet. After a map load, a player's UI is often ready only
	/// when the countdown already runs. Their game moves the bar by itself, so it stays smooth when the server is busy.
	/// </summary>
	public void SyncCountdown(IEnumerable<int> slots, DeadworksManaged.Api.ITimer timer)
	{
		const float delay = 0.3f;
		float seconds = (_countdownEnd - Environment.TickCount64) / 1000f;
		if (seconds < 2 * delay)
			return;
		var to = slots.Where(s => _shown.GetValueOrDefault(s) != "" && UI.HasClientBootstrap(s)).ToList();
		if (to.Count == 0)
			return;
		foreach (int slot in to)
		{
			UI.Panel(PanelId).BuildLayout(RecipientFilter.Single(slot), BuildCountdown(1 - seconds / _countdownSeconds));
			_shown[slot] = "";
		}
		// The bar must be on the screen first, or there is nothing to animate from.
		timer.Once(((int)(delay * 1000)).Milliseconds(), () =>
		{
			foreach (int slot in to.Where(s => _shown.GetValueOrDefault(s) == ""))
				UI.Panel(PanelId).Animate(RecipientFilter.Single(slot), BarId, "width", "100%",
					FormattableString.Invariant($"{seconds - delay:0.0}s"));
		}).CancelOnMapChange();
	}

	public void Hide(int slot)
	{
		if (_shown.Remove(slot))
			UI.Panel(PanelId).DestroyLayout(RecipientFilter.Single(slot));
	}

	public void HideAll()
	{
		_countdownEnd = 0;
		foreach (int slot in _shown.Keys.ToList())
			Hide(slot);
	}

	public void ForgetSlot(int slot) => _shown.Remove(slot);

	internal static UINode BuildLine(string text) => UI.Vertical("statusBox").Css(BoxStyle).Add(UI.Label("statusLine", text).Css(TextStyle));

	internal static UINode BuildCountdown(float done = 0) => UI.Vertical("statusBox").Css(BoxStyle).Css("width: 340px")
		.Add(
			UI.Label("statusLine", "Match starting").Css(TextStyle),
			UI.Container("startBar").Css("width: 100%; height: 6px; margin-top: 8px; background-color: #FFFFFF22; border-radius: 3px")
				.Add(UI.Container(BarId).Css(FormattableString.Invariant($"width: {100 * Math.Clamp(done, 0, 1):0}%; height: 100%; background-color: #E8C55A; border-radius: 3px"))));

	/// <summary>The line for someone whose lobby is hidden, or null when there is nothing to say.</summary>
	internal static string? Describe(LobbyState state, bool viewerIsHost)
	{
		if (state.Phase != LobbyPhase.Lobby)
			return null;
		if (state.Pending != null)
			return state.MissingPlayers() is { Count: > 0 } missing ? $"Match starting. Waiting for {Names(missing)}" : "Match starting";
		var waiting = state.NotReady();
		return (state.WarmupRunning ? "Warmup" : "Lobby")
			+ (waiting.Count > 0 ? $"  •  Not ready: {Names(waiting)}" : "  •  Everyone is ready")
			+ (viewerIsHost && waiting.Count == 0 ? "  •  /start" : "") + "  •  /lobby";
	}

	private static string Names(IReadOnlyList<string> names)
	{
		const int max = 4;
		return string.Join(", ", names.Take(max)) + (names.Count > max ? $" and {names.Count - max} more" : "");
	}
}
