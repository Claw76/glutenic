using DeadworksManaged.Api;

// Measure the union of control intervals in game time, including partial
// intervals at the left edge of the rolling window.
internal sealed class ControlWindow
{
	private readonly Queue<(float Start, float End)> _past = new();
	private float? _start;
	private float _immuneUntil;

	public SavedControl Save(uint pawn) => new()
	{
		Pawn = pawn,
		Past = _past.SelectMany(p => new[] { p.Start, p.End }).ToList(),
		Start = _start,
		ImmuneUntil = _immuneUntil,
	};

	public static ControlWindow Load(SavedControl saved)
	{
		var window = new ControlWindow { _start = saved.Start, _immuneUntil = saved.ImmuneUntil };
		foreach (float[] interval in saved.Past.Chunk(2))
			window._past.Enqueue((interval[0], interval[1]));
		return window;
	}

	public bool Sample(float now, bool controlled)
	{
		if (now < _immuneUntil)
			return false;
		if (controlled)
			_start ??= now;
		else if (_start is float start)
		{
			_past.Enqueue((start, now));
			_start = null;
		}
		float cutoff = now - 8;
		while (_past.TryPeek(out var oldest) && oldest.End <= cutoff)
			_past.Dequeue();
		float total = now - Math.Max(_start ?? now, cutoff);
		foreach (var interval in _past)
			total += interval.End - Math.Max(interval.Start, cutoff);
		if (total < 4)
			return false;
		_past.Clear();
		_start = null;
		_immuneUntil = now + CrowdControl.ImmunitySeconds;
		return true;
	}
}

internal sealed class CrowdControl
{
	public const float ImmunitySeconds = 2;
	private readonly Dictionary<int, (uint Handle, ControlWindow Window)> _players = [];

	public Dictionary<int, SavedControl> Save() =>
		_players.ToDictionary(p => p.Key, p => p.Value.Window.Save(p.Value.Handle));

	public void Restore(Dictionary<int, SavedControl> saved)
	{
		foreach (var (slot, control) in saved)
			_players[slot] = (control.Pawn, ControlWindow.Load(control));
	}

	public void Forget(int slot) => _players.Remove(slot);

	public void Tick()
	{
		foreach (var pawn in Players.GetAllPawns())
			if (pawn is { IsValid: true, Controller: { } controller })
				Sample(controller.Slot, pawn, GlobalVars.CurTime);
	}

	internal void Sample(int slot, CCitadelPlayerPawn pawn, float now)
	{
		if (!pawn.IsAlive || !SoloTeams.IsPlaying(pawn.TeamNum) || pawn.ModifierProp is not { } prop)
		{
			Forget(slot);
			return;
		}
		if (!_players.TryGetValue(slot, out var state) || state.Handle != pawn.EntityHandle)
			_players[slot] = state = (pawn.EntityHandle, new ControlWindow());
		bool controlled = prop.HasModifierState(EModifierState.Stunned)
			|| prop.HasModifierState(EModifierState.Feared)
			|| prop.HasModifierState(EModifierState.Immobilized);
		if (!state.Window.Sample(now, controlled))
			return;
		using var kv = new KeyValues3();
		kv.SetFloat("duration", ImmunitySeconds);
		var added = pawn.AddModifier("upgrade_unstoppable/modifier_unstoppable", new Dictionary<string, float>(), kv);
		if (added is not { IsValid: true })
			return;
		// Unstoppable blocks new applications but leaves an existing stun active.
		pawn.RemoveModifier("modifier_citadel_stunned");
		pawn.RemoveModifier("modifier_citadel_stunned_no_cc_diminish");
		pawn.RemoveModifier("modifier_citadel_knockdown");
		pawn.RemoveModifier("modifier_citadel_feared");
	}
}

internal sealed class SavedControl
{
	public uint Pawn { get; set; }
	/// <summary>Alternating start and end times.</summary>
	public List<float> Past { get; set; } = [];
	public float? Start { get; set; }
	public float ImmuneUntil { get; set; }
}
