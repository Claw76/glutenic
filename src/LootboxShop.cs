using System.Numerics;
using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;
using DeadworksManaged.Game;

/// <summary>
/// In-match Lootboxes controller. It owns the pure transaction ledger, intercepts
/// native shop commands/currency changes, reconciles rogue native grants/sales,
/// and supplies native shop data plus chat fallbacks.
/// </summary>
public sealed class LootboxShop
{
	private const string Tag = "[Lootbox]";
	private const string Usage =
		"/lootbox [open|status|boxes|buy <tier> [weapon|vitality|spirit]|take [1-4]|decline|reroll|sell <item>|close]";

	private static readonly HashSet<string> BlockedPurchaseCommands = new(StringComparer.OrdinalIgnoreCase)
	{
		"buyitem", "buyabilityupgrade", "buyactiveitem", "buydependentitem", "quickbuy", "purchase", "autobuy",
	};

	private static bool _uiHandlersRegistered;
	private static LootboxShop? _active;

	private readonly LootboxUi _ui = new();
	private readonly HashSet<int> _nativeSlots = [];
	private readonly Dictionary<int, string> _statusBySlot = [];
	private readonly Dictionary<int, double> _blockedPurchaseUntil = [];
	private readonly HashSet<int> _pendingNativeSaleSlots = [];
	private readonly HashSet<int> _dirtySlots = [];
	private readonly Dictionary<ulong, HashSet<string>> _baselineItems = [];
	private bool _allowInternalCurrency;
	private double _nextHousekeeping;
	private double _nextUiFlush;

	public LootboxSettings Settings { get; }
	public LootboxLedger Ledger { get; }

	/// <summary>A connected player with a ready hero. Inventory and souls are read from the engine on every access.</summary>
	private readonly record struct Shopper(CCitadelPlayerController Controller, CCitadelPlayerPawn Pawn)
	{
		public int Slot => Controller.Slot;
		public ulong Id => PlayerId(Controller);
		public Heroes Hero => Pawn.HeroID;
		public List<string> Owned => OwnedItems(Pawn);
		public int TotalSlots => TotalItemSlots(Pawn);
		public int Souls => Pawn.GetCurrency(ECurrencyType.EGold);
	}

	public LootboxShop(LootboxSettings settings)
	{
		Settings = settings;
		Ledger = new LootboxLedger(settings);
		_active = this;
		RegisterUiHandlers();
	}

	private static void RegisterUiHandlers()
	{
		if (_uiHandlersRegistered)
			return;
		_uiHandlersRegistered = true;

		var panel = UI.Panel(LootboxUi.PanelId);
		void On(string name, Func<LootboxShop, UIEvent, LootboxActionResult?> action) => panel.On(name, e =>
		{
			if (_active is { } shop && action(shop, e) is { } result)
				shop.Report(Caller.Of(e.Caller), e.Caller.Slot, result);
		});
		panel.On("open", e => _active?.OpenForSlot(e.Caller.Slot));
		panel.On("close", e =>
		{
			_active?._ui.Close(e.Caller.Slot);
			_active?._statusBySlot.Remove(e.Caller.Slot);
		});
		On("buy", (shop, e) => int.TryParse(e.ArgAt(0), out int tier) ? shop.BuyBox(e.Caller, tier,
			int.TryParse(e.ArgAt(1), out int type) && Enum.IsDefined((LootItemType)type) ? (LootItemType)type : null) : null);
		On("take", (shop, e) => shop.TakeOffer(e.Caller, int.TryParse(e.ArgAt(0), out int target) ? target : null));
		On("decline", (shop, e) => shop.DeclineOffer(e.Caller));
		On("reroll", (shop, e) => shop.RerollOffer(e.Caller));
		On("sell", (shop, e) => string.IsNullOrWhiteSpace(e.ArgAt(0)) ? null : shop.SellItem(e.Caller, e.ArgAt(0)));
	}

	internal SavedShop Save() => new()
	{
		Players = Ledger.Save(),
		BaselineItems = _baselineItems.ToDictionary(b => b.Key, b => b.Value.ToList()),
		BlockedPurchases = new(_blockedPurchaseUntil),
		NativeSales = [.. _pendingNativeSaleSlots],
		Status = new(_statusBySlot),
		Open = [.. _ui.OpenSlots],
	};

	internal void Restore(SavedShop saved)
	{
		Ledger.Restore(saved.Players);
		foreach (var (id, items) in saved.BaselineItems)
			EnsureBaseline(id, items);
		foreach (var (slot, until) in saved.BlockedPurchases)
			_blockedPurchaseUntil[slot] = until;
		_pendingNativeSaleSlots.UnionWith(saved.NativeSales);
		foreach (var (slot, status) in saved.Status)
			_statusBySlot[slot] = status;
	}

	/// <summary>Unloading switched the client shop off. Switch it on, then redraw the shops players had open.</summary>
	internal void Reopen(IEnumerable<int> slots)
	{
		if (!GameRules.IsValid)
			return;
		Housekeeping();
		foreach (int slot in slots)
			OpenForSlot(slot);
	}

	// ─── Native hooks ──────────────────────────────────────────────────────

	public HookResult OnModifyCurrency(ModifyCurrencyEvent e)
	{
		if (e.CurrencyType != ECurrencyType.EGold || _allowInternalCurrency || e.Pawn is not { IsValid: true } pawn)
			return HookResult.Continue;

		int slot = pawn.Controller?.Slot ?? -1;
		if (e.Source == ECurrencySource.EItemPurchase)
		{
			// Native BuyItem continues after ModifyCurrency is stopped, so mark the
			// slot and remove any item the engine grants without payment in Tick.
			// A first-frame grant must never become part of the starting inventory.
			if (pawn.Controller is { } controller)
				EnsureBaseline(PlayerId(controller), []);
			_blockedPurchaseUntil[slot] = GlobalVars.CurTime + 1.0;
			return HookResult.Stop;
		}
		if (e.Source == ECurrencySource.EItemSale)
		{
			// Native SellItem also removes the item even when this refund is blocked.
			// Only accepted items missing from the inventory qualify for a refund.
			_pendingNativeSaleSlots.Add(slot);
			return HookResult.Stop;
		}
		if (_ui.IsOpen(slot))
			_dirtySlots.Add(slot);
		return HookResult.Continue;
	}

	public static bool IsBlockedPurchaseCommand(string? command) =>
		!string.IsNullOrWhiteSpace(command) && BlockedPurchaseCommands.Contains(command.Trim());

	public HookResult OnClientConCommand(ClientConCommandEvent e)
	{
		if (!InGame || e.Controller is not { } controller)
			return HookResult.Continue;

		var caller = Caller.Of(controller);
		string command = (e.Command ?? "").Trim();
		if (IsBlockedPurchaseCommand(command))
			caller.Reply($"{Tag} Direct shop purchases and build/quickbuy shortcuts are disabled in Lootboxes. Use /lootbox to buy a box.");
		else if (!command.Equals("sellitem", StringComparison.OrdinalIgnoreCase))
			return HookResult.Continue;
		else if (e.Args.Length < 2 || string.IsNullOrWhiteSpace(e.Args[1]))
			caller.Reply($"{Tag} Missing item name. Use /lootbox sell <item>.");
		else
			Report(caller, controller.Slot, SellItem(controller, e.Args[1]));
		return HookResult.Stop;
	}

	private static bool InGame => GameRules.IsValid && GameRules.GameState == EGameState.GameInProgress;

	public void OnGameStateChanged(EGameState newState)
	{
		if (newState is EGameState.PostGame or EGameState.End or EGameState.Abandoned)
			ResetMatch();
	}

	public void ForgetSlot(int slot)
	{
		_nativeSlots.Remove(slot);
		_ui.Close(slot);
		_statusBySlot.Remove(slot);
		_blockedPurchaseUntil.Remove(slot);
		_pendingNativeSaleSlots.Remove(slot);
		_dirtySlots.Remove(slot);
	}

	public void OnUnload()
	{
		ResetMatch();
		if (ReferenceEquals(_active, this))
			_active = null;
	}

	public void ResetMatch()
	{
		_ui.CloseAll();
		foreach (int slot in _nativeSlots)
			if (Players.IsConnected(slot))
				UI.Panel(LootboxUi.PanelId).Set(RecipientFilter.Single(slot), "enabled", "0");
		_nativeSlots.Clear();
		Ledger.Reset();
		_statusBySlot.Clear();
		_blockedPurchaseUntil.Clear();
		_pendingNativeSaleSlots.Clear();
		_dirtySlots.Clear();
		_baselineItems.Clear();
	}

	// ─── Tick / reconciliation ─────────────────────────────────────────────

	public void Tick()
	{
		if (!GameRules.IsValid || Server.IsChangingLevel)
			return;

		if (_blockedPurchaseUntil.Count > 0)
			ReconcileBlockedPurchases();
		if (_pendingNativeSaleSlots.Count > 0)
			ReconcileNativeSales();

		if (GlobalVars.CurTime >= _nextHousekeeping)
		{
			_nextHousekeeping = GlobalVars.CurTime + 0.5;
			Housekeeping();
		}
		if (_dirtySlots.Count > 0 && GlobalVars.CurTime >= _nextUiFlush)
		{
			_nextUiFlush = GlobalVars.CurTime + 0.2;
			foreach (int slot in _dirtySlots.ToArray())
				RefreshPanel(slot);
			_dirtySlots.Clear();
		}
	}

	private void Housekeeping()
	{
		for (int slot = 0; slot < Players.MaxSlot; slot++)
		{
			bool connected = Players.IsConnected(slot);
			if (connected && (FindShopper(slot) is not { } shopper || shopper.Controller.IsBot || !InGame))
				continue;
			if (!connected || !UI.HasClientBootstrap(slot))
			{
				_nativeSlots.Remove(slot);
				_ui.Close(slot);
			}
			else if (_nativeSlots.Add(slot))
				UI.Panel(LootboxUi.PanelId).Set(RecipientFilter.Single(slot), "enabled", "1");
		}
	}

	private void ReconcileBlockedPurchases()
	{
		foreach (var (slot, until) in _blockedPurchaseUntil.ToArray())
		{
			bool removedAny = false;
			if (FindShopper(slot) is { } shopper)
			{
				var allowed = _baselineItems[shopper.Id];
				var accepted = Ledger.Get(shopper.Id).AcceptedBoxPrices;
				foreach (string item in shopper.Owned)
				{
					if (allowed.Contains(item) || accepted.ContainsKey(item) || !shopper.Pawn.RemoveItem(item))
						continue;
					removedAny = true;
					Console.WriteLine($"[Lootbox] Removed blocked native purchase item={item} slot={slot}");
				}
			}
			if (removedAny)
				_blockedPurchaseUntil[slot] = GlobalVars.CurTime + 0.5;
			else if (GlobalVars.CurTime >= until || !Players.IsConnected(slot))
				_blockedPurchaseUntil.Remove(slot);
		}
	}

	private void ReconcileNativeSales()
	{
		foreach (int slot in _pendingNativeSaleSlots.ToArray())
		{
			_pendingNativeSaleSlots.Remove(slot);
			if (FindShopper(slot) is not { } shopper)
				continue;
			var owned = shopper.Owned;
			foreach (var (item, _) in Ledger.AcceptedItems(shopper.Id))
			{
				if (LootboxCatalog.OwnedContains(owned, item))
					continue;
				var result = Ledger.RefundNativeSale(shopper.Id, item, Souls(shopper, ECurrencySource.EItemSale));
				if (!result.Ok)
				{
					Console.WriteLine($"[Lootbox] Native sale refund failed slot={slot} item={item}: {result.Message}");
					continue;
				}
				_statusBySlot[slot] = result.Message;
				Chat.PrintToChat(slot, $"{Tag} {result.Message}");
				_dirtySlots.Add(slot);
			}
		}
	}

	// ─── Server-authoritative actions ──────────────────────────────────────

	private LootboxActionResult Act(CCitadelPlayerController controller, Func<Shopper, LootboxActionResult> action)
	{
		if (!TryShopper(controller, out var shopper, out string error))
			return new(false, error);
		var result = action(shopper);
		if (result.Ok)
			_dirtySlots.Add(shopper.Slot);
		return result;
	}

	public LootboxActionResult BuyBox(CCitadelPlayerController controller, int tier, LootItemType? type) =>
		Act(controller, s => Ledger.TryBuy(s.Id, new LootBox(tier, type), s.Hero, s.Owned, s.Souls,
			Souls(s, ECurrencySource.EItemPurchase), s.TotalSlots));

	public LootboxActionResult DeclineOffer(CCitadelPlayerController controller) =>
		Act(controller, s => Ledger.TryDecline(s.Id, Souls(s, ECurrencySource.EItemSale)));

	public LootboxActionResult RerollOffer(CCitadelPlayerController controller) =>
		Act(controller, s => Ledger.TryReroll(s.Id, s.Hero, s.Owned, s.Souls,
			Souls(s, ECurrencySource.EItemPurchase), s.TotalSlots));

	public LootboxActionResult SellItem(CCitadelPlayerController controller, string itemName) => Act(controller, s =>
	{
		var owned = s.Owned;
		return Ledger.TrySell(s.Id, ResolveOwnedItem(owned, itemName), owned, s.Pawn.RemoveItem,
			Souls(s, ECurrencySource.EItemSale));
	});

	public LootboxActionResult TakeOffer(CCitadelPlayerController controller, int? target = null) => Act(controller, s =>
	{
		var targets = Targets(s.Pawn, Ledger.Offer(s.Id));
		if (targets is { Length: 0 })
			return new(false, "No compatible ability. Reroll or decline this item.");
		if (targets != null && !targets.Contains(target ?? 0))
			return new(false, $"Choose an ability: /lootbox take <{string.Join("|", targets)}>.");
		if (targets == null && target != null)
			return new(false, "This offer does not take an ability. Use /lootbox take.");
		return Ledger.TryTake(s.Id, s.Owned, item => target is int number
			? s.Pawn.TryAddItem(item, Signatures[number - 1], out _, false, false) == ImbueResult.Success
			: s.Pawn.AddItem(item, enhanced: false, corrupted: false) is { IsValid: true, IsItem: true }, s.TotalSlots);
	});

	private static readonly EAbilitySlot[] Signatures =
		[EAbilitySlot.Signature1, EAbilitySlot.Signature2, EAbilitySlot.Signature3, EAbilitySlot.Signature4];

	private static int[]? Targets(CCitadelPlayerPawn pawn, PendingOffer? offer)
	{
		if (offer == null || !ItemInfo.CanBeImbued(offer.Item.Name))
			return null;
		return Enumerable.Range(1, Signatures.Length)
			.Where(i => pawn.AbilityComponent.GetAbilityBySlot(Signatures[i - 1]) is { IsValid: true }
				&& pawn.CanImbue(offer.Item.Name, Signatures[i - 1])).ToArray();
	}

	private void Report(Caller caller, int slot, LootboxActionResult result)
	{
		caller.Reply($"{Tag} {result.Message}");
		_statusBySlot[slot] = result.Message;
		RefreshPanel(slot);
	}

	// ─── Panel lifecycle ───────────────────────────────────────────────────

	private void OpenForSlot(int slot)
	{
		if (InGame)
			Draw(slot);
	}

	private void RefreshPanel(int slot)
	{
		if (!Players.IsConnected(slot))
			_ui.Close(slot);
		else if (_ui.IsOpen(slot))
			Draw(slot);
	}

	private void Draw(int slot)
	{
		if (FindShopper(slot) is { Controller.IsBot: false } shopper && UI.HasClientBootstrap(slot))
			_ui.Open(slot, BuildView(shopper.Controller, shopper.Pawn));
	}

	public LootboxShopView BuildView(CCitadelPlayerController controller, CCitadelPlayerPawn pawn)
	{
		var shopper = new Shopper(controller, pawn);
		var (owned, totalSlots, souls) = (shopper.Owned, shopper.TotalSlots, shopper.Souls);
		var offer = Ledger.Offer(shopper.Id);
		string? rerollBlocked = offer is not { RerollUsed: false } ? null
			: souls < offer.RerollCost ? $"Need {offer.RerollCost - souls} more souls to reroll."
			: LootboxCatalog.EligibleItems(Settings, offer.Box, shopper.Hero, owned, totalSlots, offer.Item.Name).Count == 0
				? "No eligible alternative item is available."
			: null;
		return new LootboxShopView(Settings, shopper.Hero, souls, owned.Count, totalSlots,
			offer == null ? LootboxCatalog.EvaluateBoxes(Settings, shopper.Hero, owned, totalSlots) : [],
			offer, offer is { RerollUsed: false } && rerollBlocked == null, rerollBlocked,
			[.. Ledger.AcceptedItems(shopper.Id).Select(entry => new LootboxResaleView(
				entry.ItemName, LootboxCatalog.DisplayName(entry.ItemName), entry.BoxPrice, entry.Refund))],
			_statusBySlot.GetValueOrDefault(shopper.Slot), Targets(pawn, offer));
	}

	// ─── Chat command fallback ─────────────────────────────────────────────

	public void HandleCommand(Caller caller, string[] args)
	{
		void Reply(string text) => caller.Reply($"{Tag} {text}");
		if (caller.Player is not { } controller)
		{
			Reply($"Lootbox commands are for in-match players. Usage: {Usage}");
			return;
		}
		if (!TryShopper(controller, out var shopper, out string error))
		{
			Reply(error);
			return;
		}

		int slot = controller.Slot;
		string sub = args.Length == 0 ? "" : args[0].Trim().ToLowerInvariant();
		switch (sub)
		{
			case "" or "open" or "shop" when _nativeSlots.Contains(slot):
				UI.Panel(LootboxUi.PanelId).SendRaw(controller.Recipients, "open");
				return;
			case "" or "open" or "shop":
				SendStatus(Reply, shopper);
				Reply($"Usage: {Usage}");
				return;
			case "status":
				SendStatus(Reply, shopper);
				return;
			case "boxes":
				SendBoxes(Reply, shopper);
				return;
			case "close":
				if (_nativeSlots.Contains(slot))
					UI.Panel(LootboxUi.PanelId).SendRaw(controller.Recipients, "close");
				_ui.Close(slot);
				return;
			case "buy" when args.Length > 1 && int.TryParse(args[1], out int tier):
				LootItemType? type = Settings.Layout == BoxLayout.TypeAndTier && args.Length > 2 ? ParseType(args[2]) : null;
				Report(caller, slot, BuyBox(controller, tier, type));
				return;
			case "take" when args.Length == 1:
				Report(caller, slot, TakeOffer(controller));
				return;
			case "take" when args.Length == 2 && int.TryParse(args[1], out int target):
				Report(caller, slot, TakeOffer(controller, target));
				return;
			case "decline":
				Report(caller, slot, DeclineOffer(controller));
				return;
			case "reroll":
				Report(caller, slot, RerollOffer(controller));
				return;
			case "sell" when args.Length > 1:
				Report(caller, slot, SellItem(controller, string.Join(' ', args.Skip(1))));
				return;
			default:
				Reply($"Usage: {Usage}");
				return;
		}
	}

	private void SendStatus(Action<string> reply, Shopper shopper)
	{
		reply($"{LootboxCatalog.PoolLabel(Settings.Pool)} pool / {LootboxCatalog.LayoutLabel(Settings.Layout)} boxes. " +
			$"Souls: {shopper.Souls}. Items: {shopper.Owned.Count}/{shopper.TotalSlots}.");
		if (Ledger.Offer(shopper.Id) is { } offer)
		{
			reply(LootboxText.DescribeOffer(offer));
			string take = Targets(shopper.Pawn, offer) switch
			{
				null => "/lootbox take",
				[] => "No compatible ability",
				var targets => $"/lootbox take <{string.Join("|", targets)}>",
			};
			reply($"Commands: {take} | /lootbox decline | /lootbox reroll");
		}
		else
			reply("No pending offer. Buy a box: /lootbox buy <tier>" +
				(Settings.Layout == BoxLayout.TypeAndTier ? " [weapon|vitality|spirit]" : ""));
		var accepted = Ledger.AcceptedItems(shopper.Id);
		if (accepted.Count > 0)
			reply("Accepted items (50% resale cap): " + string.Join(", ",
				accepted.Select(entry => $"{LootboxCatalog.DisplayName(entry.ItemName)} (+{entry.Refund} sell)")));
	}

	private void SendBoxes(Action<string> reply, Shopper shopper)
	{
		int souls = shopper.Souls;
		reply($"Boxes ({LootboxCatalog.PoolLabel(Settings.Pool)} / {LootboxCatalog.LayoutLabel(Settings.Layout)}), souls {souls}:");
		foreach (var option in LootboxCatalog.EvaluateBoxes(Settings, shopper.Hero, shopper.Owned, shopper.TotalSlots))
		{
			string state = !option.Enabled ? $"DISABLED — {option.DisabledReason}"
				: souls < option.Price ? $"NEED {option.Price - souls} MORE SOULS"
				: $"{option.EligibleCount} eligible";
			reply($"{option.Box} — {option.Price} souls — {state}");
		}
	}

	// ─── Helpers ───────────────────────────────────────────────────────────

	private bool TryShopper(CCitadelPlayerController? controller, out Shopper shopper, out string error)
	{
		error = controller == null || !Players.IsConnected(controller.Slot) ? "Player is not connected."
			: !InGame ? "The Lootbox shop is only available during the match."
			: "Your hero is not ready yet.";
		shopper = default;
		if (controller == null || !InGame || FindShopper(controller.Slot) is not { } found)
			return false;
		shopper = found;
		return true;
	}

	/// <summary>The items a player holds when first seen are theirs. Native purchases after that are removed.</summary>
	private Shopper? FindShopper(int slot)
	{
		if (!Players.IsConnected(slot) || Players.FromSlot(slot) is not { } controller
			|| controller.GetHeroPawn() is not { IsValid: true } pawn)
			return null;
		var shopper = new Shopper(controller, pawn);
		if (!_baselineItems.ContainsKey(shopper.Id))
			EnsureBaseline(shopper.Id, shopper.Owned);
		return shopper;
	}

	private static ulong PlayerId(CCitadelPlayerController controller) =>
		controller.PlayerSteamId != 0 ? controller.PlayerSteamId : 0x8000000000000000UL | (uint)controller.Slot;

	private static List<string> OwnedItems(CCitadelPlayerPawn pawn) =>
		[.. pawn.AbilityComponent.Abilities.Where(a => a.IsValid && a.IsItem).Select(a => a.AbilityName)
			.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase)];

	private void EnsureBaseline(ulong playerId, IEnumerable<string> owned) =>
		_baselineItems.TryAdd(playerId, new HashSet<string>(owned, StringComparer.OrdinalIgnoreCase));

	private Func<int, bool> Souls(Shopper shopper, ECurrencySource source) =>
		delta => TryAdjustSouls(shopper.Pawn, delta, source);

	private bool TryAdjustSouls(CCitadelPlayerPawn pawn, int delta, ECurrencySource source)
	{
		if (pawn == null || !pawn.IsValid)
			return false;
		_allowInternalCurrency = true;
		try
		{
			pawn.ModifyCurrency(ECurrencyType.EGold, delta, source,
				silent: false, forceGain: delta > 0, spendOnly: delta < 0);
			return true;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[Lootbox] ModifyCurrency failed delta={delta} source={source}: {ex.Message}");
			return false;
		}
		finally
		{
			_allowInternalCurrency = false;
		}
	}

	private static int TotalItemSlots(CCitadelPlayerPawn pawn)
	{
		int flex = 0;
		try
		{
			foreach (var team in GameEntities.OfType<Schema.CCitadelTeam>())
				if (team.m_iTeamNum == pawn.TeamNum)
					flex = Math.Max(flex, BitOperations.PopCount((uint)team.m_nFlexSlotsUnlocked));
		}
		catch
		{
			flex = 0;
		}
		return Math.Min(LootboxCatalog.DefaultItemSlots + flex, LootboxCatalog.MaxItemSlots);
	}

	private static string ResolveOwnedItem(IReadOnlyCollection<string> owned, string query)
	{
		string wanted = LobbyHeroes.NormalizeSearch(query);
		return owned.FirstOrDefault(name => name.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase))
			?? owned.FirstOrDefault(name => LobbyHeroes.NormalizeSearch(name) == wanted
				|| LobbyHeroes.NormalizeSearch(LootboxCatalog.DisplayName(name)) == wanted)
			?? query.Trim();
	}

	private static LootItemType? ParseType(string raw) => raw.Trim().ToLowerInvariant() switch
	{
		"weapon" or "w" => LootItemType.Weapon,
		"vitality" or "v" or "armor" => LootItemType.Vitality,
		"spirit" or "s" or "tech" => LootItemType.Spirit,
		_ => null,
	};
}
