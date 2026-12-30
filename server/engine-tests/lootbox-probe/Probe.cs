using DeadworksManaged.Api;
using DeadworksManaged.Game;

/// <summary>First proves that native purchases and undo work here, then that the Lootbox shop blocks or caps them.</summary>
public sealed class Probe : DeadworksPluginBase
{
	public override string Name => "Offline lootbox probe";

	private bool _selected;
	private int _pollCount;
	private IHandle? _poll;
	private double _nextAction;
	private Action? _next;
	private LootboxShop? _shop;
	private List<CCitadelPlayerController> _bots = [];
	private int _purchaseEvents;
	private int _saleAmount;

	private static void Case(string line) => Console.WriteLine($"[LootboxProbe] CASE {line}");
	private static void Detail(string line) => Console.WriteLine($"[LootboxProof] {line}");

	private static void Require(bool ok, string message)
	{
		if (!ok)
			throw new InvalidOperationException(message);
	}

	/// <summary>Reports a passed case, or fails with the values that were seen.</summary>
	private static void Expect(string name, bool ok, string details)
	{
		Detail($"{name}: {details}");
		Require(ok, $"{name}: {details}");
		Case(name);
	}

	private static CCitadelPlayerPawn Pawn(CCitadelPlayerController bot) => bot.GetHeroPawn()!;
	private static int Gold(CCitadelPlayerController bot) => Pawn(bot).GetCurrency(ECurrencyType.EGold);

	private static List<string> Items(CCitadelPlayerController bot) => [.. Pawn(bot).AbilityComponent.Abilities
		.Where(a => a.IsValid && a.IsItem && !string.IsNullOrWhiteSpace(a.AbilityName)).Select(a => a.AbilityName).Distinct()];

	private static void Reset(CCitadelPlayerController bot, int gold = 5000)
	{
		foreach (string name in Items(bot))
			Pawn(bot).RemoveItem(name);
		Pawn(bot).SetCurrency(ECurrencyType.EGold, gold);
	}

	private static void SetBotShop(int value) => ConVar.Find("citadel_bot_shop")!.SetInt(value);

	private static bool SafeConVars() => ConVar.Find("citadel_gamemode_streetbrawl_enabled") is { IsValid: true } unsafeMode
		&& !unsafeMode.GetBool()
		&& new[] { "citadel_item_purchases_force_corrupted", "citadel_item_purchases_force_enhanced" }
			.All(name => ConVar.Find(name) is not { IsValid: true } forced || !forced.GetBool());

	public override void OnLoad(bool isReload)
	{
		LootboxItems.Load();
		Expect("item_data=ok", LootboxCatalog.Items.Count > 100, $"items={LootboxCatalog.Items.Count}");
		_poll = Timer.Every(200.Milliseconds(), Poll);
	}

	public override void OnUnload() => _poll?.Cancel();

	public override bool OnGameStateChanging(EGameState currentState, EGameState newState)
	{
		if (!_selected && newState == EGameState.WaitingForPlayersToJoin)
		{
			MatchEngine.Initialize(MatchTarget.Midtown);
			_selected = true;
		}
		return !_selected || _next != null || LobbyLifecycle.ShouldAllowGameStateChange(LobbyPhase.Lobby, currentState, newState);
	}

	public override void OnGameFrame(bool simulating, bool firstTick, bool lastTick)
	{
		// Exercise a native purchase before the first inventory scan.
		if (simulating && _purchaseEvents > 0 && !Server.IsChangingLevel)
			_shop?.Tick();
	}

	private void Next(double delay, Action step) => (_nextAction, _next) = (GlobalVars.CurTime + delay, step);

	private void Poll()
	{
		if (!_selected || !GameRules.IsValid || Server.IsChangingLevel)
			return;
		try
		{
			if (_next == null && GameRules.GameState == EGameState.PreGameWait && ++_pollCount == 2)
			{
				Require(SafeConVars(), "unsafe convar before start");
				Case("safe_pregame=true");
				Next(1, StartNativePurchases);
				GameRules.ChangeGameState(EGameState.GameInProgress);
			}
			else if (_next != null && GlobalVars.CurTime >= _nextAction)
				_next();
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[LootboxProbe] FAIL {ex.Message}");
			_selected = false;
		}
	}

	private void StartNativePurchases()
	{
		_bots = [.. Players.GetAll().Where(bot => bot.GetHeroPawn() is { IsValid: true })];
		if (_bots.Count < 2)
		{
			Next(1, StartNativePurchases);
			return;
		}
		foreach (var bot in _bots)
			Reset(bot, 10000);
		_purchaseEvents = 0;
		SetBotShop(1);
		Next(3, CheckNativePurchases);
	}

	private void CheckNativePurchases()
	{
		SetBotShop(0);
		int bought = _bots.Count(bot => Items(bot).Count > 0);
		Expect("native_purchase_control=ok", _purchaseEvents > 0 && bought > 0 && _bots.Any(bot => Gold(bot) < 10000),
			$"events={_purchaseEvents} botsWithItems={bought}");
		foreach (var bot in _bots)
			Reset(bot);
		Next(0.5, CheckNativeUndo);
	}

	private void CheckNativeUndo()
	{
		var bot = _bots[0];
		Reset(bot);
		Pawn(bot).AddItem("upgrade_health");
		_saleAmount = 0;
		bool sold = Pawn(bot).SellItem("upgrade_health");
		Expect("native_undo_control_refund=800", sold && Gold(bot) == 5800 && _saleAmount == 800,
			$"sold={sold} gold={Gold(bot)} event={_saleAmount}");
		foreach (var other in _bots)
			Reset(other);
		_shop = new LootboxShop(new LootboxSettings(LootPool.Random, BoxLayout.Tier));
		_purchaseEvents = 0;
		SetBotShop(1);
		Next(3, CheckShop);
	}

	private void CheckShop()
	{
		SetBotShop(0);
		var shop = _shop!;
		for (int i = 0; i < 3; i++)
			shop.Tick();
		int kept = _bots.Sum(b => Items(b).Count), minGold = _bots.Min(Gold);
		Expect("native_purchase_blocked=ok", _purchaseEvents > 0 && kept == 0 && minGold >= 4900,
			$"events={_purchaseEvents} items={kept} minGold={minGold}");

		var bot = _bots[0];
		Reset(bot);
		var buy = shop.BuyBox(bot, 1, null);
		Expect("lootbox_buy_charge=800", buy.Ok && Gold(bot) == 4200, $"gold={Gold(bot)} {buy.Message}");

		string item = buy.Offer!.Item.Name;
		var take = Take(shop, bot);
		var granted = Pawn(bot).AbilityComponent.Abilities.FirstOrDefault(a => a.IsValid && a.IsItem && a.AbilityName == item);
		Expect("lootbox_take_ordinary=ok", take.Ok && Gold(bot) == 4200 && granted is { IsValid: true } && (granted.UpgradeBits & 130) == 0,
			$"gold={Gold(bot)} bits={granted?.UpgradeBits} {take.Message}");

		var sell = shop.SellItem(bot, item);
		Expect("lootbox_resale_cap=400", sell.Ok && Gold(bot) == 4600 && !Items(bot).Contains(item), $"gold={Gold(bot)} {sell.Message}");

		// Pin the reveal so the native imbue path is exercised on every run.
		var echo = LootboxCatalog.FindItem("upgrade_ability_power_shard")!;
		var state = shop.Ledger.Get(bot.PlayerSteamId != 0 ? bot.PlayerSteamId : 0x8000000000000000UL | (uint)bot.Slot);
		state.Offer = new PendingOffer(new LootBox(echo.Tier, null), echo, 6400, false, null);
		var view = shop.BuildView(bot, Pawn(bot));
		int[] slots = view.ImbueSlots ?? [];
		Require(slots.Length > 0 && !slots.Contains(4) && LootboxUi.Encode(view).Contains("\"slots\":[")
			&& !shop.TakeOffer(bot).Ok && !shop.TakeOffer(bot, 4).Ok && state.Offer != null && !Items(bot).Contains(echo.Name),
			"Echo Shard must reject missing target and ultimate without consuming reveal");
		string ability = Pawn(bot).AbilityComponent.GetAbilityBySlot(
			new[] { EAbilitySlot.Signature1, EAbilitySlot.Signature2, EAbilitySlot.Signature3 }[slots[0] - 1])!.AbilityName;
		Expect("lootbox_imbue=ok", shop.TakeOffer(bot, slots[0]).Ok && state.Offer == null && Gold(bot) == 4600
			&& Pawn(bot).AbilityComponent.Abilities.Any(a => a.IsValid && a.IsItem && a.AbilityName == echo.Name
				&& a.ImbuedAbilities.Contains(ability)) && shop.SellItem(bot, echo.Name).Ok, $"target={ability} gold={Gold(bot)}");
		Next(0.6, CheckRefunds);
	}

	/// <summary>Boxes are random, and some items need an ability to imbue.</summary>
	private static LootboxActionResult Take(LootboxShop shop, CCitadelPlayerController bot) =>
		shop.BuildView(bot, Pawn(bot)).ImbueSlots is [var slot, ..] ? shop.TakeOffer(bot, slot) : shop.TakeOffer(bot);

	private void CheckRefunds()
	{
		var shop = _shop!;
		var bot = _bots[0];
		Reset(bot);
		var buy = shop.BuyBox(bot, 1, null);
		Require(buy.Ok && Take(shop, bot).Ok, $"native undo setup failed: {buy.Message}");
		string item = buy.Offer!.Item.Name;
		bool sold = Pawn(bot).SellItem(item); // native immediate undo path within 10s window
		for (int i = 0; i < 3; i++)
			shop.Tick();
		Expect("lootbox_native_undo_cap=400", sold && Gold(bot) == 4600 && !Items(bot).Contains(item), $"sold={sold} gold={Gold(bot)}");

		Reset(bot);
		bool declined = shop.BuyBox(bot, 1, null).Ok && shop.DeclineOffer(bot).Ok;
		Expect("lootbox_decline_net=400", declined && Gold(bot) == 4600, $"declined={declined} gold={Gold(bot)}");

		Reset(bot);
		var first = shop.BuyBox(bot, 2, null);
		var reroll = shop.RerollOffer(bot);
		int afterReroll = Gold(bot);
		Expect("lootbox_reroll_net=1600", first.Ok && reroll.Ok && reroll.Offer!.Item.Name != first.Offer!.Item.Name
			&& afterReroll == 2600 && shop.DeclineOffer(bot).Ok && Gold(bot) == 3400, $"afterReroll={afterReroll} gold={Gold(bot)}");
		Next(0.2, () =>
		{
			Require(SafeConVars(), "unsafe convar before done");
			Case("safe_final=true");
			Console.WriteLine("[LootboxProbe] === DONE ===");
			_selected = false;
		});
	}

	public override HookResult OnModifyCurrency(ModifyCurrencyEvent e)
	{
		var result = _shop?.OnModifyCurrency(e) ?? HookResult.Continue;
		if (e.CurrencyType != ECurrencyType.EGold)
			return result;
		if (e.Source == ECurrencySource.EItemPurchase && result == (_shop == null ? HookResult.Continue : HookResult.Stop))
			_purchaseEvents++;
		if (e.Source == ECurrencySource.EItemSale)
			_saleAmount = e.Amount;
		return result;
	}
}
