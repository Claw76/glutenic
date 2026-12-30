using DeadworksManaged.Api;
using ITimer = DeadworksManaged.Api.ITimer;

/// <summary>
/// Harbor-scoped server balance overrides derived from <c>harbor-balance.yaml</c>.
/// Captures stock ConVar baselines on first apply and restores them unconditionally
/// when leaving <c>dl_harbor</c> or unloading the plugin so Midtown Street Brawl is never affected.
/// </summary>
public sealed class HarborBalance : IDisposable
{
	private static readonly (string Name, float Value)[] HarborConVars =
	[
		("citadel_trooper_gold_reward", 120f),
		("citadel_trooper_gold_reward_bonus_per_minute", 2.4f),
		("citadel_trooper_spawn_interval_early", 30f),
		("citadel_trooper_spawn_interval_late", 20f),
		("citadel_trooper_spawn_interval_late_time", 6f),
		("citadel_trooper_spawn_interval_very_late", 15f),
		("citadel_trooper_spawn_interval_very_late_time", 25f),
	];

	// From harbor-balance.yaml: 1 minute before actual vault openings (10m and 18m).
	private static readonly int[] VaultAnnouncementMinutes = [9, 17];
	private const string VaultTitle = "A vault is opening soon...";
	private const string VaultSubtext = "The lighthouse shines upon it";

	private readonly Dictionary<string, float> _stockBaselines = [];
	private readonly List<IHandle> _timers = [];

	public void ApplyForHarbor()
	{
		int applied = HarborConVars.Count(c => TrySet(c.Name, c.Value, stock => _stockBaselines.TryAdd(c.Name, stock)));
		Console.WriteLine($"[HarborBalance] Applied {applied}/{HarborConVars.Length} Harbor ConVars");
	}

	private static bool TrySet(string name, float value, Action<float>? previous = null)
	{
		try
		{
			if (ConVar.Find(name) is not { IsValid: true } cvar)
				return false;
			previous?.Invoke(cvar.GetFloat());
			cvar.SetFloat(value);
			return true;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[HarborBalance] Failed to set {name}: {ex.Message}");
			return false;
		}
	}

	/// <summary>
	/// Schedules Harbor's 9m and 17m vault warnings using Deadworks' native timer
	/// (no frame polling; automatically cancelled on map change).
	/// </summary>
	/// <param name="elapsed">Match clock in seconds. Warnings already due are not repeated.</param>
	public void ScheduleVaultAnnouncements(ITimer timer, float elapsed = 0)
	{
		CancelTimers();
		foreach (int minute in VaultAnnouncementMinutes)
		{
			float remaining = minute * 60 - elapsed;
			if (remaining <= 0)
				continue;
			_timers.Add(timer.Once(((int)(remaining * 1000)).Milliseconds(), () =>
			{
				Chat.PrintToChatAll($"[Harbor] {VaultTitle} {VaultSubtext}");
				foreach (var controller in Players.GetAll())
				{
					if (!controller.IsBot)
						controller.HudAnnounce(VaultTitle, VaultSubtext);
				}
			}).CancelOnMapChange());
		}
	}

	public void Dispose()
	{
		CancelTimers();
		int restored = _stockBaselines.Count(stock => TrySet(stock.Key, stock.Value));
		if (_stockBaselines.Count > 0)
			Console.WriteLine($"[HarborBalance] Restored {restored} stock ConVar(s)");
		_stockBaselines.Clear();
	}

	private void CancelTimers()
	{
		foreach (var handle in _timers)
			handle.Cancel();
		_timers.Clear();
	}
}
