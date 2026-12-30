using System.Globalization;
using System.Numerics;
using DeadworksManaged.Api;
using DeadworksManaged.Api.Utils;
using DeadworksManaged.Game;

public sealed class Probe : DeadworksPluginBase
{
	public override string Name => "Offline Mayhem probe";

	private const Heroes HeroAstro = (Heroes)14; // explosive barrel: 2 charges, 28s recharge, 7.5s cast delay
	private const Heroes HeroHaze = (Heroes)13; // smoke bomb: 33s cd, 8s duration; ult: 165s; weapon cycle 0.105s/reload 2.35s

	private static readonly EAbilitySlot[] Signatures =
		[EAbilitySlot.Signature1, EAbilitySlot.Signature2, EAbilitySlot.Signature3, EAbilitySlot.Signature4];

	private static readonly MayhemSettings Neutral = new(1, 1, 1, 1, 1, 1, 1);

	/// <summary>Null settings run without Mayhem.</summary>
	private static readonly (string Name, MayhemSettings? Settings)[] Profiles =
	[
		("baseline_off", null),
		("regular_only", Neutral with { AbilityCooldown = 0.5 }),
		("defaults", MayhemPolicy.Defaults),
		("reported", MayhemPolicy.Defaults with { ChargeSpeed = 3, ReloadSpeed = 1.1 }),
		("custom", new(0.5, 0.7, 0.5, 2.0, 2.0, 1.5, 0.5)),
		("baseline_after_off", null),
	];

	private readonly MatchTarget _target = MatchTarget.Midtown;
	private readonly List<(int At, Action Action)> _scheduled = [];
	private readonly Dictionary<string, float> _measured = [];
	private IHandle? _poll;
	private LobbyPhase _phase;
	private bool _selected;
	private int _pollCount;
	private int _profileIndex;
	private int _tick;
	private int _scriptStart;
	private CCitadelPlayerPawn? _astro;
	private CCitadelPlayerPawn? _haze;
	private int _astroSlot = -1;
	private int _hazeSlot = -1;
	private int _sevenSlot = -1;
	private int _forceSlot = -1;
	private InputButton _forceButtons;
	private TotalMayhem? _mayhem;
	private MayhemSettings? _replan;
	private bool _failed;
	private int _shots;
	private int _baseShots;
	private bool _smokeLasted5s;
	private bool _modifiersRemoved;

	private string Profile => Profiles[_profileIndex].Name;
	private MayhemSettings? Active => Profiles[_profileIndex].Settings;

	public override void OnLoad(bool isReload) => _poll = Timer.Every(100.Milliseconds(), Poll);

	public override void OnUnload()
	{
		_poll?.Cancel();
		_mayhem?.Deactivate();
	}

	public override void OnStartupServer()
	{
		_mayhem?.Deactivate();
		_mayhem = null;
	}

	public override bool OnGameStateChanging(EGameState currentState, EGameState newState)
	{
		if (newState == EGameState.WaitingForPlayersToJoin)
		{
			MatchEngine.Initialize(_target);
			_selected = true;
			_phase = LobbyPhase.Lobby;
			_pollCount = _tick = _scriptStart = _shots = 0;
			_scheduled.Clear();
			_measured.Clear();
			_astro = _haze = null;
			GameRules.SetWaitingForPlayersRoster(0, 0);
		}
		return LobbyLifecycle.ShouldAllowGameStateChange(_phase, currentState, newState);
	}

	private void Poll()
	{
		if (!GameRules.IsValid || !_selected || _failed)
			return;
		if (_phase == LobbyPhase.InMatch)
			TickTest();
		if (_phase != LobbyPhase.Lobby || GameRules.GameState != EGameState.PreGameWait || ++_pollCount < 2
			|| !CheckState(EGameState.PreGameWait))
			return;
		Log($"PROFILE {Profile} PreGameWait safe");
		var point = Nav.GetNearestPoint(Vector3.Zero, 100000f, 0) ?? Vector3.Zero;
		_astro = Bots.Add(HeroAstro, 2, point, BotDifficulty.Easy, false);
		_haze = Bots.Add(HeroHaze, 3, point, BotDifficulty.Easy, false);
		if (Profile is "baseline_off" or "reported")
			_sevenSlot = Bots.Add(Heroes.Gigawatt, 2, point, BotDifficulty.Easy, false)?.Controller?.Slot ?? -1;
		if (!Check(_astro != null && _haze != null, "Bots.Add failed"))
			return;
		_phase = LobbyPhase.Starting;
		GameRules.ChangeGameState(EGameState.GameInProgress);
	}

	private bool CheckState(EGameState expected)
	{
		var unsafeMode = ConVar.Find("citadel_gamemode_streetbrawl_enabled");
		return Check(GameRules.GameState == expected && !_target.RequiresReload(Server.MapName, MatchEngine.CurrentRules)
			&& unsafeMode is { IsValid: true } && !unsafeMode.GetBool(),
			$"map={Server.MapName} rules={GameRules.GameMode} state={GameRules.GameState}");
	}

	public override void OnGameStateChanged(EGameState newState)
	{
		if (newState != EGameState.GameInProgress || _phase != LobbyPhase.Starting)
			return;
		_phase = LobbyPhase.InMatch;
		Bots.SetAiEnabled(false);
		if (!CheckState(EGameState.GameInProgress))
			return;
		_replan = null;
		_mayhem = Active is { } settings ? new TotalMayhem(pawn => _replan
			?? (Profile == "custom" && pawn.TeamNum == 2 ? settings with { FireRate = 1 } : settings)) : null;
		Log($"PROFILE {Profile} GameInProgress safe mayhem={Active != null}");
	}

	public override void OnGameFrame(bool simulating, bool firstTick, bool lastTick)
	{
		if (simulating && !Server.IsChangingLevel)
			_mayhem?.Tick();
	}

	public override void OnModifierEvent(ModifierEvent evt)
	{
		_mayhem?.OnModifierEvent(evt);
		if (evt.Event == EModifierEvent.GunFired && _haze is { IsValid: true }
			&& evt.Caster?.As<CCitadelPlayerPawn>() is { IsValid: true } caster && caster.EntityHandle == _haze.EntityHandle)
			_shots++;
	}

	public override void OnPawnHeroInitialized(CCitadelPlayerPawn pawn) => _mayhem?.OnPawnHeroInitialized(pawn);

	public override void OnAbilityAttempt(AbilityAttemptEvent args)
	{
		if (args.PlayerSlot == _forceSlot)
			args.ForcedButtons |= _forceButtons;
	}

	private void TickTest()
	{
		_tick++;
		if (_scriptStart == 0)
		{
			_astro = FindPawn(HeroAstro);
			_haze = FindPawn(HeroHaze);
			if (_astro?.AbilityComponent?.Abilities.Count >= 5 && _haze?.AbilityComponent?.Abilities.Count >= 5)
				BeginProfile();
			return;
		}
		foreach (var item in _scheduled.Where(item => item.At <= _tick).OrderBy(item => item.At).ToList())
		{
			_scheduled.Remove(item);
			try
			{
				item.Action();
			}
			catch (Exception ex)
			{
				Check(false, $"action error {ex.GetType().Name}: {ex.Message}");
			}
			if (_failed)
				return;
		}
	}

	private static CCitadelPlayerPawn? FindPawn(Heroes hero) =>
		Players.GetAllPawns().FirstOrDefault(p => p.IsValid && p.HeroID == hero);

	private void BeginProfile()
	{
		_hazeSlot = _haze!.Controller?.Slot ?? -1;
		_astroSlot = _astro!.Controller?.Slot ?? -1;
		foreach (var pawn in new[] { _astro, _haze })
			foreach (var slot in Signatures)
				if (pawn.GetAbilityBySlot(slot) is CCitadelBaseAbility ability)
					ability.UpgradeBits = 1;
		if (!Check(_haze.AddItem("upgrade_rocket_booster", false, false) != null, "AddItem upgrade_rocket_booster returned null"))
			return;
		_scriptStart = _tick + 1;
		ScheduleScript();
	}

	private void At(int offset, Action action) => _scheduled.Add((_scriptStart + offset, action));

	/// <summary>Holds a button for some ticks.</summary>
	private void Press(int at, Func<int> slot, InputButton button, int ticks = 2)
	{
		At(at, () => (_forceSlot, _forceButtons) = (slot(), button));
		At(at + ticks, () => (_forceSlot, _forceButtons) = (-1, InputButton.None));
	}

	private void ScheduleScript()
	{
		bool custom = Profile == "custom";
		Press(0, () => _hazeSlot, InputButton.Ability2);
		At(4, () =>
		{
			Measure("smoke_cd", Cooldown(_haze!, EAbilitySlot.Signature2));
			Measure("smoke_duration", Smoke()?.Schema.m_flDuration ?? 0);
		});
		Press(4, () => _astroSlot, InputButton.Ability1);
		At(8, () =>
		{
			_mayhem?.OnPawnHeroInitialized(_astro!);
			_mayhem?.OnPawnHeroInitialized(_haze!);
			Measure("barrel_cd", Cooldown(_astro!, EAbilitySlot.Signature1));
			Measure("barrel_recharge", Recharge(_astro!, EAbilitySlot.Signature1));
		});
		// In the custom profile, keep Haze idle after smoke bomb so the ability-duration
		// expiry is not cancelled by an attack or the ultimate channel.
		int ult = custom ? 54 : 8, item = custom ? 50 : 46, fire = custom ? 90 : 51;
		Press(ult, () => _hazeSlot, InputButton.Ability4);
		At(ult + 4, () => Measure("ult_cd", Cooldown(_haze!, EAbilitySlot.Signature4)));
		Press(item, () => _hazeSlot, InputButton.Item1);
		At(item + 4, () => Measure("item_cd", Cooldown(_haze!, EAbilitySlot.ActiveItem1)));
		At(fire - 1, () =>
		{
			PrepWeapon(clip: 25);
			_shots = 0;
		});
		Press(fire, () => _hazeSlot, InputButton.Attack, 12);
		At(fire + 13, () => Log($"{Profile} MEASURE shots={_shots}"));
		At(fire + 15, () => PrepWeapon(clip: 10));
		Press(fire + 16, () => _hazeSlot, InputButton.Reload);
		At(fire + 18, () => Measure("reload_interval",
			Weapon.m_flNextAttackDelayEndTime.Value - Weapon.m_flNextAttackDelayStartTime.Value));
		At(fire + 19, PollReload);

		if (Profile is "baseline_off" or "reported")
			ScheduleSeven();
		if (custom)
			ScheduleRespawn();
		if (Profile == "defaults")
			ScheduleReplan();
		if (Profile == "baseline_off")
			ScheduleCrowdControlAndLateJoin();
		At(custom ? 122 : 100, () => _mayhem?.Deactivate());
		// A removed modifier leaves the list on the following game frame.
		At(custom ? 124 : 102, () => _modifiersRemoved = !HasMayhem(_haze!) && (_astro == null || !HasMayhem(_astro)));
		At(Profile == "baseline_off" ? 206 : custom ? 133 : 112, FinishProfile);
	}

	private void ScheduleSeven()
	{
		CCitadelPlayerPawn Seven() => Players.FromSlot(_sevenSlot)!.GetHeroPawn()!;
		At(15, () => ((CCitadelBaseAbility)Seven().GetAbilityBySlot(EAbilitySlot.Signature1)!).UpgradeBits = 1);
		Press(15, () => _sevenSlot, InputButton.Ability1);
		At(22, () =>
		{
			Measure("seven_cd", Cooldown(Seven(), EAbilitySlot.Signature1));
			Measure("seven_recharge", Recharge(Seven(), EAbilitySlot.Signature1));
		});
	}

	private void ScheduleRespawn()
	{
		At(50, () => _smokeLasted5s = Smoke() != null);
		At(108, () => Check(!_astro!.ModifierProp!.HasModifier(MayhemPolicy.ModFireRate)
			&& _haze!.ModifierProp!.HasModifier(MayhemPolicy.ModFireRate), "Scoped fire rate leaked between teams", "SCOPED_MAYHEM_OK"));
		At(114, () => _haze!.Kill(respawnImmediately: false));
		At(116, () => Check(!_haze!.IsAlive, "Haze survived kill", "DEAD_BEGIN"));
		At(119, () =>
		{
			if (Check(!_haze!.IsAlive, "Haze respawned early", "DEAD_END"))
				_haze.ForceRespawn(true);
		});
		At(122, () =>
		{
			_haze = FindPawn(HeroHaze)!;
			var mods = _haze.ModifierProp!.Modifiers;
			Check(_haze.IsAlive && MayhemPolicy.BuildNativePlan(Active!).Modifiers.All(
				spec => mods.Count(m => m.IsValid && m.SubclassVData?.Name == spec.VData) == 1),
				"Expected one of each Mayhem modifier after respawn", "RESPAWN_OK");
		});
	}

	/// <summary>A living pawn's settings change when a player reconnects and gets their overrides back.</summary>
	private void ScheduleReplan()
	{
		At(94, () => _replan = MayhemPolicy.Defaults with { FireRate = 1, ReloadSpeed = 2 });
		At(98, () =>
		{
			var mods = _haze!.ModifierProp!.Modifiers;
			Check(!_haze.ModifierProp.HasModifier(MayhemPolicy.ModFireRate) && MayhemPolicy.BuildNativePlan(_replan!).Modifiers.All(
				spec => mods.Count(m => m.IsValid && m.SubclassVData?.Name == spec.VData) == 1),
				"Changed settings were not applied to a living pawn", "REPLAN_OK");
		});
	}

	private void ScheduleCrowdControlAndLateJoin()
	{
		bool Has(EModifierState state) => _haze!.ModifierProp!.HasModifierState(state);
		var guard = new CrowdControl();
		At(102, () =>
		{
			using var kv = new KeyValues3();
			kv.SetFloat("duration", 6f);
			_haze!.AddModifier("modifier_citadel_stunned", new Dictionary<string, float>(), kv);
		});
		for (int tick = 103; tick <= 150; tick++)
			At(tick, () => guard.Sample(_hazeSlot, _haze!, GlobalVars.CurTime));
		At(110, () => Check(Has(EModifierState.Stunned), "Missing initial stun"));
		At(150, () => Check(Has(EModifierState.StatusImmune) && !Has(EModifierState.Stunned), "CC guard did not replace the stun"));
		At(174, () => Check(!Has(EModifierState.StatusImmune), "CC protection failed to expire", "CC_GUARD_OK"));

		At(175, () =>
		{
			var player = Players.FromSlot(_astroSlot)!;
			_astro = null;
			player.ChangeTeam(1, keepHero: false);
			player.MakeObserver();
		});
		At(180, () =>
		{
			var player = Players.FromSlot(_astroSlot)!;
			Check(player.TeamNum == 1, "Observer team mismatch");
			player.ChangeTeam(2, keepHero: true);
			player.SelectHero(HeroAstro);
		});
		At(205, () => Check(Players.FromSlot(_astroSlot) is { TeamNum: 2 } player
			&& player.GetHeroPawn() is { IsValid: true, IsAlive: true, TeamNum: 2, HeroID: HeroAstro } pawn
			&& Signatures.Append(EAbilitySlot.Ability_ZipLine).All(slot => pawn.GetAbilityBySlot(slot) is { IsValid: true }),
			"Late join missing team, hero or abilities", "LATE_JOIN_OK"));
	}

	private void PollReload()
	{
		float elapsed = GlobalVars.CurTime - Weapon.m_flNextAttackDelayStartTime.Value;
		if (!Weapon.m_bInReload)
			Measure("reload_elapsed", elapsed);
		else if (Check(elapsed <= 3.5f, "reload did not finish"))
			_scheduled.Add((_tick + 1, PollReload));
	}

	private void FinishProfile()
	{
		// Mayhem multiplies the stock values. Charges must follow their own setting:
		// 28s for regular_only (no cooldown carry-over) and 14s for defaults (no double scaling).
		var s = Active ?? Neutral;
		foreach (var (label, expected, tolerance) in new (string, double, float)[]
		{
			("smoke_cd", 33 * s.AbilityCooldown, 0.2f),
			("smoke_duration", 8 * s.AbilityDuration, 0.15f),
			("ult_cd", 165 * s.UltimateCooldown, 0.3f),
			("item_cd", 45 * s.ItemCooldown, 0.25f),
			("barrel_cd", 7.5, 0.15f),
			("barrel_recharge", 28 / s.ChargeSpeed, 0.3f),
			("reload_interval", 2.35 / s.ReloadSpeed, 0.08f),
			("reload_elapsed", 2.35 / s.ReloadSpeed, 0.45f),
			("seven_cd", 6, 0.1f),
			("seven_recharge", 26 / s.ChargeSpeed, 0.1f),
		})
		{
			bool optional = label.StartsWith("seven") && Profile is not ("baseline_off" or "reported");
			if (!optional && !Check(_measured.TryGetValue(label, out float actual) && Math.Abs(actual - expected) <= tolerance,
				$"{Profile} {label}={F(actual)} expected {expected:0.###}"))
				return;
		}
		if (_profileIndex == 0)
			_baseShots = _shots;
		if (!Check(_shots >= 8 && (s.FireRate > 1 ? _shots >= _baseShots + 3 : Math.Abs(_shots - _baseShots) <= 3),
				$"shots={_shots} baseline={_baseShots}")
			|| !Check(!_smokeLasted5s, "Smoke outlasted its shortened duration")
			|| !Check(_modifiersRemoved, "Mayhem modifiers remained after deactivation"))
			return;
		Log($"PROFILE {Profile} PASS shots={_shots} {string.Join(" ", _measured.Select(m => $"{m.Key}={F(m.Value)}"))}");

		_selected = false;
		_scheduled.Clear();
		if (_profileIndex + 1 == Profiles.Length)
		{
			Log("=== DONE ===");
			return;
		}
		_profileIndex++;
		foreach (var controller in Players.GetAll().ToList())
			Server.Kick(controller.Slot, ENetworkDisconnectionReason.NetworkDisconnectKicked);
		Timer.Once(400.Milliseconds(), () => Server.ChangeLevel(_target.Map)).CancelOnMapChange();
	}

	private Schema.CCitadel_Ability_PrimaryWeapon Weapon =>
		((CCitadelBaseAbility)_haze!.GetAbilityBySlot(EAbilitySlot.WeaponPrimary)!).AsSchema<Schema.CCitadel_Ability_PrimaryWeapon>();

	private void PrepWeapon(int clip)
	{
		var weapon = Weapon;
		weapon.m_iClip = clip;
		weapon.m_flNextPrimaryAttack = 0;
		weapon.m_flNextAttackDelayEndTime = 0;
		weapon.m_flLastAttackTime = 0;
		weapon.m_flLastReloadStartTime = 0;
		weapon.m_bInReload = false;
	}

	private static float Cooldown(CCitadelPlayerPawn pawn, EAbilitySlot slot) =>
		pawn.GetAbilityBySlot(slot) is CCitadelBaseAbility { Schema: var ability }
			? ability.m_flCooldownEnd.Value - ability.m_flCooldownStart.Value : -1f;

	private static float Recharge(CCitadelPlayerPawn pawn, EAbilitySlot slot) =>
		pawn.GetAbilityBySlot(slot) is CCitadelBaseAbility { Schema: var ability }
			? ability.m_flChargeRechargeEnd.Value - ability.m_flChargeRechargeStart.Value : -1f;

	private CBaseModifier? Smoke() =>
		_haze!.ModifierProp?.Modifiers.FirstOrDefault(m => m.IsValid && m.SubclassVData?.Name?.Contains("smoke") == true);

	private static bool HasMayhem(CCitadelPlayerPawn pawn) => pawn.ModifierProp?.Modifiers.Any(m => m.IsValid && m.SubclassVData?.Name is
		MayhemPolicy.ModCooldown or MayhemPolicy.ModUltAndDuration or MayhemPolicy.ModItemCooldown
		or MayhemPolicy.ModFireRate or MayhemPolicy.ModReloadSpeed) == true;

	private void Measure(string label, float value)
	{
		_measured[label] = value;
		Log($"{Profile} MEASURE {label}={F(value)}");
	}

	private bool Check(bool ok, string failure, string? success = null)
	{
		if (ok && success != null)
			Log(success);
		if (!ok && !_failed)
			Log($"FAIL {failure}");
		_failed |= !ok;
		return ok;
	}

	private static string F(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
	private static void Log(string message) => Console.WriteLine($"[MayhemProbe] {message}");
}
