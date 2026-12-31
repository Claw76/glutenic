using DeadworksManaged.Api;
using ITimer = DeadworksManaged.Api.ITimer;

/// <summary>
/// Owns gameplay state for one map load. Editing the lobby's next target cannot
/// install new handlers on an already initialized engine controller.
/// </summary>
internal sealed class MatchRuntime : IDisposable
{
	private readonly LobbyState _lobby;
	private readonly MatchTarget _target;
	private readonly bool _selectRules;
	private readonly StreetBrawlDraft? _draft;
	private HarborBalance? _harborBalance;
	private TotalMayhem? _mayhem;
	private CrowdControl? _guard;
	private MayhemSettings? _mayhemSettings;
	private LootboxShop? _lootboxes;
	private BattleRoyaleRuntime? _battleRoyale;
	private FreeForAllRuntime? _freeForAll;
	internal LootboxShop? Shop => _lootboxes;
	internal BattleRoyaleRuntime? BattleRoyale => _battleRoyale;
	internal FreeForAllRuntime? FreeForAll => _freeForAll;

	public MatchRuntime(LobbyState lobby, ServerOptions options, SavedMatch? saved = null)
	{
		_lobby = lobby;
		_target = saved == null ? lobby.LoadTarget : MatchTarget.Find(saved.Map, saved.Rules);
		_selectRules = options.SelectRules;
		if (_target.Rules == MatchRules.StreetBrawl)
			_draft = new StreetBrawlDraft(lobby, options.VariantsEnabled);
		SyncMayhem();
		if (lobby.Phase == LobbyPhase.InMatch)
		{
			BindShop();
			BindBattleRoyale(saved?.BattleRoyale);
			BindFreeForAll(saved?.FreeForAll);
		}
		if (saved?.Draft is { } draft)
			_draft?.Restore(draft);
		if (saved?.CrowdControl is { } control)
			(_guard = new CrowdControl()).Restore(control);
		if (saved?.Shop is { } shop)
			_lootboxes?.Restore(shop);
	}

	public SavedMatch Save() => new()
	{
		Map = _target.Map,
		Rules = _target.Rules,
		Draft = _draft?.Save(),
		CrowdControl = _guard?.Save(),
		Shop = _lootboxes?.Save(),
		BattleRoyale = _battleRoyale?.Save(),
		FreeForAll = _freeForAll?.Save(),
	};

	/// <summary>Restarts the effects that unloading the old plugin switched off.</summary>
	public void Resume(SavedMatch saved, ITimer timer)
	{
		if (_lobby.Phase == LobbyPhase.InMatch)
			StartHarborBalance(timer, GameRules.GameClock);
		if (saved.Shop is { } shop)
			_lootboxes?.Reopen(shop.Open);
	}

	// Normal and Lootboxes share a map. Shop settings can change until Start.
	private void BindShop()
	{
		if (_lootboxes == null && _target.Rules == MatchRules.Normal
			&& _lobby.Settings.Target == _target && _lobby.Settings.Lootboxes is { } settings)
			_lootboxes = new LootboxShop(settings);
	}

	private void BindBattleRoyale(SavedBattleRoyale? saved = null)
	{
		if (_battleRoyale == null && _target == MatchTarget.Midtown
			&& _lobby.Settings.Target == _target && _lobby.Settings.BattleRoyale != null)
			_battleRoyale = new BattleRoyaleRuntime(_lobby, saved);
	}

	private void BindFreeForAll(SavedFreeForAll? saved = null)
	{
		if (_freeForAll == null && _target == MatchTarget.Midtown
			&& _lobby.Settings.Target == _target && _lobby.Settings.FreeForAll is { } settings)
			_freeForAll = new FreeForAllRuntime(_lobby, settings, saved);
	}

	public void InitializeRules()
	{
		if (_selectRules)
		{
			MatchEngine.Initialize(_target);
			MatchEngine.SetChristmasBroker(_lobby.ChristmasBroker);
		}
	}

	public void OnMatchStarted(ITimer timer) => StartHarborBalance(timer, elapsed: 0);

	private void StartHarborBalance(ITimer timer, float elapsed)
	{
		if (_target != MatchTarget.Harbor || _lobby.Settings.HarborBalance == null)
			return;
		_harborBalance ??= new HarborBalance();
		_harborBalance.ApplyForHarbor();
		_harborBalance.ScheduleVaultAnnouncements(timer, elapsed);
	}

	public void OnGameStateChanged(EGameState newState)
	{
		SyncMayhem();
		// The warmup also enters this state, but has no match.
		if (newState == EGameState.GameInProgress && !_lobby.WarmupRunning)
		{
			BindShop();
			BindBattleRoyale();
			BindFreeForAll();
		}
		_lootboxes?.OnGameStateChanged(newState);
	}

	public void OnModifierEvent(ModifierEvent evt)
	{
		_mayhem?.OnModifierEvent(evt);
		_battleRoyale?.OnModifierEvent(evt);
		_freeForAll?.OnModifierEvent(evt);
	}

	public void OnPawnHeroInitialized(CCitadelPlayerPawn pawn) => _mayhem?.OnPawnHeroInitialized(pawn);

	public void Tick()
	{
		if (_draft != null && MatchEngine.CurrentRules == _target.Rules)
			_draft.Tick();
		_mayhem?.Tick();
		_lootboxes?.Tick();
		_battleRoyale?.Tick();
		_freeForAll?.Tick();
		if (_lobby.CcProtection && _lobby.Phase == LobbyPhase.InMatch && GameRules.IsValid
			&& GameRules.GameState == EGameState.GameInProgress)
			(_guard ??= new CrowdControl()).Tick();
		else
			_guard = null;
	}

	public void ForgetSlot(int slot)
	{
		_draft?.ForgetSlot(slot);
		_lootboxes?.ForgetSlot(slot);
		_guard?.Forget(slot);
		_freeForAll?.ForgetSlot(slot);
	}

	public HookResult OnModifyCurrency(ModifyCurrencyEvent args) =>
		_lootboxes?.OnModifyCurrency(args) ?? HookResult.Continue;

	public HookResult OnClientConCommand(ClientConCommandEvent args) =>
		_lootboxes?.OnClientConCommand(args) ?? HookResult.Continue;

	public void HandleLootboxCommand(Caller caller, string[] args)
	{
		if (_lootboxes == null)
			caller.Reply("[Lootbox] Lootboxes mode is not active in this match.");
		else
			_lootboxes.HandleCommand(caller, args);
	}

	/// <summary>Someone took over a leaver's hero, along with everything they own.</summary>
	public void MoveOwner(ulong from, ulong to) => _lootboxes?.MoveOwner(from, to);

	public void OnPlayerDeath(GameEvent evt) => _freeForAll?.OnPlayerDeath(evt);

	public void ReplyFreeForAllScores(Caller caller)
	{
		if (_freeForAll == null)
			caller.Reply("[FreeForAll] This match is not Free For All.");
		else
			_freeForAll.ReplyScores(caller);
	}

	public void Dispose()
	{
		_harborBalance?.Dispose();
		_harborBalance = null;
		ClearMayhem();
		_lootboxes?.OnUnload();
		_lootboxes = null;
	}

	private void SyncMayhem()
	{
		var desired = _lobby.Phase == LobbyPhase.InMatch ? _lobby.Settings.Mayhem : null;
		if (_mayhemSettings == desired)
			return;
		ClearMayhem();
		if (desired == null)
			return;
		_mayhemSettings = desired;
		_mayhem = new TotalMayhem(pawn =>
		{
			var member = pawn.Controller is { } controller ? _lobby.GetMember(controller.Slot) : null;
			// Someone who fights alone still has the settings of their lobby side.
			return _lobby.ResolveMayhem(pawn.TeamNum < SoloTeams.First ? (LobbyTeam)pawn.TeamNum : member?.Team ?? default, member);
		});
		_mayhem.Tick();
		Console.WriteLine($"[Mayhem] Active: {MayhemPolicy.DescribeSummary(desired)}");
	}

	private void ClearMayhem()
	{
		if (_mayhem == null)
			return;
		_mayhem.Deactivate();
		_mayhem = null;
		_mayhemSettings = null;
		Console.WriteLine("[Mayhem] Inactive; base timers restored");
	}
}

/// <summary>State the current map's gameplay handlers cannot read back from the engine.</summary>
internal sealed class SavedMatch
{
	/// <summary>The loaded target. The lobby may already have selected a different one.</summary>
	public string Map { get; set; } = "";
	public MatchRules Rules { get; set; }
	public SavedDraft? Draft { get; set; }
	public Dictionary<int, SavedControl>? CrowdControl { get; set; }
	public SavedShop? Shop { get; set; }
	public SavedBattleRoyale? BattleRoyale { get; set; }
	public SavedFreeForAll? FreeForAll { get; set; }
}
