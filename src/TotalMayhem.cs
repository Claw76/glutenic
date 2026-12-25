using DeadworksManaged.Api;

/// <summary>
/// Applies stock modifiers and corrects individual charge timers. Re-applies any
/// modifier stripped by respawn or Street Brawl round transitions, and removes
/// all modifiers cleanly on deactivation.
/// </summary>
internal sealed class TotalMayhem
{
	private readonly Func<CCitadelPlayerPawn, MayhemSettings> _resolve;
	private readonly Dictionary<uint, PawnState> _pawns = [];
	private bool _active = true;
	private bool _reportedError;

	public TotalMayhem(Func<CCitadelPlayerPawn, MayhemSettings> resolve) => _resolve = resolve;

	public void Deactivate()
	{
		Guard(() =>
		{
			foreach (var pawn in Players.GetAllPawns())
				if (pawn is { IsValid: true } && _pawns.Remove(pawn.EntityHandle, out var state))
					RestorePawn(pawn, state);
		});
		_pawns.Clear();
		_active = false;
	}

	public void OnPawnHeroInitialized(CCitadelPlayerPawn pawn) => Guard(() => ProcessPawn(pawn));

	public void OnModifierEvent(ModifierEvent evt)
	{
		if (evt.Event is EModifierEvent.AbilityPreExecuted or EModifierEvent.AbilityCastStarted
			or EModifierEvent.AbilityExecuted or EModifierEvent.AbilityTriggerActivated)
			Guard(() =>
			{
				if (evt.Caster?.As<CCitadelPlayerPawn>() is { IsValid: true, IsAlive: true } caster && SoloTeams.IsPlaying(caster.TeamNum))
					ProcessCharges(caster, GetOrCreatePawn(caster));
			});
	}

	public void Tick() => Guard(() =>
	{
		HashSet<uint> seen = [];
		foreach (var pawn in Players.GetAllPawns())
			if (ProcessPawn(pawn))
				seen.Add(pawn.EntityHandle);
		foreach (uint handle in _pawns.Keys.Where(handle => !seen.Contains(handle)).ToList())
			_pawns.Remove(handle);
	});

	private void Guard(Action action)
	{
		if (!_active)
			return;
		try
		{
			action();
		}
		catch (Exception ex)
		{
			if (!_reportedError)
				Console.WriteLine($"[Mayhem] Error: {ex.GetType().Name}: {ex.Message}");
			_reportedError = true;
		}
	}

	/// <summary>False for anything but a playing hero.</summary>
	private bool ProcessPawn(CCitadelPlayerPawn pawn)
	{
		if (!pawn.IsValid || !SoloTeams.IsPlaying(pawn.TeamNum))
			return false;
		// Death strips some modifiers. Keep surviving handles for cleanup, but
		// wait for respawn before reconciling the active list.
		if (pawn.IsAlive)
		{
			var state = GetOrCreatePawn(pawn);
			EnsureNativeModifiers(pawn, state);
			ProcessCharges(pawn, state);
		}
		return true;
	}

	private PawnState GetOrCreatePawn(CCitadelPlayerPawn pawn)
	{
		uint key = pawn.EntityHandle;
		int slot = pawn.Controller?.Slot ?? -1;
		// A returning player's overrides arrive on full connect, which can be after the pawn.
		var settings = _resolve(pawn);
		if (!_pawns.TryGetValue(key, out var state) || state.Team != pawn.TeamNum || state.Slot != slot
			|| state.Settings != settings)
		{
			if (state != null)
				RestorePawn(pawn, state);
			state = new PawnState(pawn.TeamNum, slot, settings);
			_pawns[key] = state;
		}
		return state;
	}

	private void EnsureNativeModifiers(CCitadelPlayerPawn pawn, PawnState state)
	{
		for (int i = 0; i < state.Plan.Modifiers.Count; i++)
		{
			var spec = state.Plan.Modifiers[i];
			if (state.Modifiers.TryGetValue(i, out var handle))
			{
				if (FindActiveModifier(pawn, handle, spec.VData) != null)
					continue;
				state.Modifiers.Remove(i);
			}
			using var kv = new KeyValues3();
			kv.SetFloat("duration", -1f);
			var values = new Dictionary<string, float>(spec.Values);
			var added = pawn.AddModifier(spec.VData, values, kv);
			if (added is { IsValid: true })
				state.Modifiers[i] = added.Handle;
		}
	}

	private static void ProcessCharges(CCitadelPlayerPawn pawn, PawnState state)
	{
		double scale = state.Plan.ChargeFallbackScale;
		if (Math.Abs(scale - 1.0) <= MayhemPolicy.Epsilon)
			return;
		foreach (var ability in pawn.AbilityComponent?.Abilities ?? [])
		{
			if (ability is not { IsValid: true, MaxCharges: > 0 })
				continue;
			var schema = ability.Schema;
			float start = schema.m_flChargeRechargeStart.Value;
			float end = schema.m_flChargeRechargeEnd.Value;
			if (!(start > 0f) || !(end > start + MayhemPolicy.Epsilon)
				|| (state.Charges.TryGetValue(ability.EntityHandle, out var known) && Math.Abs(known.Start - start) <= 0.0005f))
				continue;
			float scaled = MayhemPolicy.ScaleCooldown(start, end, scale);
			if (Math.Abs(scaled - end) <= MayhemPolicy.Epsilon)
				continue;
			schema.m_flChargeRechargeEnd = scaled;
			state.Charges[ability.EntityHandle] = new(start, end, scaled);
		}
	}

	private static void RestorePawn(CCitadelPlayerPawn pawn, PawnState state)
	{
		foreach (var (index, modifierHandle) in state.Modifiers)
		{
			if (FindActiveModifier(pawn, modifierHandle, state.Plan.Modifiers[index].VData) is { } current)
				pawn.RemoveModifier(current);
		}
		foreach (var ability in pawn.AbilityComponent?.Abilities ?? [])
		{
			if (!ability.IsValid || !state.Charges.TryGetValue(ability.EntityHandle, out var charge))
				continue;
			var schema = ability.Schema;
			if (Math.Abs(schema.m_flChargeRechargeStart.Value - charge.Start) <= 0.0005f
				&& Math.Abs(schema.m_flChargeRechargeEnd.Value - charge.ScaledEnd) <= 0.0005f)
				schema.m_flChargeRechargeEnd = charge.OriginalEnd;
		}
	}

	// IsValid only checks for a non-null pointer. Read VData only through
	// a fresh active entry, and check its name in case the address was reused.
	private static CBaseModifier? FindActiveModifier(CCitadelPlayerPawn pawn, nint handle, string name) =>
		pawn.ModifierProp?.Modifiers.FirstOrDefault(m => m.IsValid && m.Handle == handle && m.SubclassVData?.Name == name);

	private sealed class PawnState(int team, int slot, MayhemSettings settings)
	{
		public readonly int Team = team;
		public readonly int Slot = slot;
		public readonly MayhemSettings Settings = settings;
		public readonly MayhemNativePlan Plan = MayhemPolicy.BuildNativePlan(settings);
		public readonly Dictionary<int, nint> Modifiers = [];
		public readonly Dictionary<uint, (float Start, float OriginalEnd, float ScaledEnd)> Charges = [];
	}
}
