using DeadworksManaged.Api;

/// <summary>One server-authoritative pending reveal offer for a player.</summary>
public sealed record PendingOffer(
	LootBox Box,
	LootItem Item,
	int BoxPrice,
	bool RerollUsed,
	string? FirstItem)
{
	public int RerollCost => LootboxCatalog.HalfPrice(BoxPrice);
	public int RefundAmount => LootboxCatalog.HalfPrice(BoxPrice);
	public int TotalSpent => BoxPrice + (RerollUsed ? RerollCost : 0);
	public int NetCostAfterDecline => TotalSpent - RefundAmount;
}

/// <summary>Outcome of a lootbox action. Buy and reroll carry the new offer.</summary>
public sealed record LootboxActionResult(bool Ok, string Message, PendingOffer? Offer = null);

/// <summary>An accepted lootbox item and the original box price that caps its resale.</summary>
public readonly record struct ResaleEntry(string ItemName, int BoxPrice)
{
	public int Refund => LootboxCatalog.HalfPrice(BoxPrice);
}

/// <summary>Per-player lootbox state: one pending offer plus accepted-item price tracking.</summary>
public sealed class LootboxPlayerState
{
	public PendingOffer? Offer { get; internal set; }

	public Dictionary<string, int> AcceptedBoxPrices { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Pure lootbox transaction state machine. The engine controller supplies callbacks
/// for currency changes and item grants, so failed engine operations preserve offers.
/// </summary>
public sealed class LootboxLedger(LootboxSettings? settings = null)
{
	private readonly Dictionary<ulong, LootboxPlayerState> _players = [];
	private readonly LootboxSettings _settings = settings ?? new();

	internal Dictionary<ulong, SavedLootboxPlayer> Save() => _players.ToDictionary(p => p.Key, p => new SavedLootboxPlayer
	{
		Offer = p.Value.Offer is { } offer ? new SavedOffer
		{
			Tier = offer.Box.Tier,
			Type = offer.Box.Type,
			Item = offer.Item,
			BoxPrice = offer.BoxPrice,
			RerollUsed = offer.RerollUsed,
			FirstItem = offer.FirstItem,
		} : null,
		BoxPrices = new(p.Value.AcceptedBoxPrices),
	});

	internal void Restore(Dictionary<ulong, SavedLootboxPlayer> saved)
	{
		foreach (var (id, player) in saved)
		{
			var state = Get(id);
			state.Offer = player.Offer is { } offer
				? new PendingOffer(new LootBox(offer.Tier, offer.Type), offer.Item, offer.BoxPrice, offer.RerollUsed, offer.FirstItem)
				: null;
			foreach (var (item, price) in player.BoxPrices)
				state.AcceptedBoxPrices[item] = price;
		}
	}

	public LootboxPlayerState Get(ulong playerId)
	{
		if (!_players.TryGetValue(playerId, out var state))
			_players[playerId] = state = new LootboxPlayerState();
		return state;
	}

	public void Move(ulong from, ulong to)
	{
		if (_players.Remove(from, out var state))
			_players[to] = state;
	}

	public PendingOffer? Offer(ulong playerId) => _players.GetValueOrDefault(playerId)?.Offer;

	public IReadOnlyList<ResaleEntry> AcceptedItems(ulong playerId) =>
		[.. (_players.GetValueOrDefault(playerId)?.AcceptedBoxPrices ?? [])
			.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => new ResaleEntry(kv.Key, kv.Value))];

	public void Reset() => _players.Clear();

	public LootboxActionResult TryBuy(ulong playerId, LootBox box, Heroes hero, IReadOnlyCollection<string> owned,
		int balance, Func<int, bool> trySpend, int totalSlots = LootboxCatalog.DefaultItemSlots, Random? rng = null)
	{
		var state = Get(playerId);
		if (state.Offer is { } pending)
			return Fail($"You already have a pending offer ({pending.Item.DisplayName}). Take, decline or reroll it first.");
		var option = LootboxCatalog.EvaluateBox(_settings, box, hero, owned, totalSlots);
		if (!option.Enabled)
			return Fail(option.DisabledReason ?? "This box is unavailable.");
		if (balance < option.Price)
			return Fail($"Tier {box.Tier} box costs {option.Price} souls (you have {balance}).");

		var item = Pick(LootboxCatalog.EligibleItems(_settings, box, hero, owned, totalSlots), rng);
		if (!trySpend(-option.Price))
			return Fail("Could not deduct souls for the box; no offer was created.");

		state.Offer = new PendingOffer(box, item, option.Price, RerollUsed: false, FirstItem: null);
		return new(true, $"Bought {box} box for {option.Price} souls. {LootboxText.DescribeOffer(state.Offer)}", state.Offer);
	}

	public LootboxActionResult TryTake(ulong playerId, IReadOnlyCollection<string> owned, Func<string, bool> tryGrant,
		int totalSlots = LootboxCatalog.DefaultItemSlots)
	{
		var state = Get(playerId);
		if (state.Offer is not { } offer)
			return Fail("You have no pending lootbox offer.");
		if (LootboxCatalog.OwnedContains(owned, offer.Item.Name))
			return Fail($"You already own {offer.Item.DisplayName}; the offer is still pending.");
		if (owned.Count >= totalSlots)
			return Fail($"Inventory full ({owned.Count}/{totalSlots} item slots); the offer is still pending.");
		if (!tryGrant(offer.Item.Name))
			return Fail($"Could not equip {offer.Item.DisplayName}; the offer is still pending.");

		state.Offer = null;
		state.AcceptedBoxPrices[offer.Item.Name] = offer.BoxPrice;
		return new(true, $"Took {offer.Item.DisplayName}. Total spent: {offer.TotalSpent} souls.");
	}

	public LootboxActionResult TryDecline(ulong playerId, Func<int, bool> tryRefund)
	{
		var state = Get(playerId);
		if (state.Offer is not { } offer)
			return Fail("You have no pending lootbox offer.");
		if (!tryRefund(offer.RefundAmount))
			return Fail("Could not refund souls; the offer is still pending.");

		state.Offer = null;
		return new(true, $"Declined {offer.Item.DisplayName}. Refunded {offer.RefundAmount} souls. " +
			$"Net cost: {offer.NetCostAfterDecline} souls.{(offer.RerollUsed ? " Reroll fee is non-refundable." : "")}");
	}

	public LootboxActionResult TryReroll(ulong playerId, Heroes hero, IReadOnlyCollection<string> owned,
		int balance, Func<int, bool> trySpend, int totalSlots = LootboxCatalog.DefaultItemSlots, Random? rng = null)
	{
		var state = Get(playerId);
		if (state.Offer is not { } offer)
			return Fail("You have no pending lootbox offer to reroll.");
		if (offer.RerollUsed)
			return Fail("You already used the one reroll for this box.");
		int cost = offer.RerollCost;
		if (balance < cost)
			return Fail($"Reroll costs {cost} souls (you have {balance}); the original offer is unchanged.");
		var eligible = LootboxCatalog.EligibleItems(_settings, offer.Box, hero, owned, totalSlots, excludeItem: offer.Item.Name);
		if (eligible.Count == 0)
			return Fail("No eligible alternative item is available; the original offer is unchanged.");
		var item = Pick(eligible, rng);
		if (!trySpend(-cost))
			return Fail("Could not deduct the reroll cost; the original offer is unchanged.");

		state.Offer = offer with { Item = item, RerollUsed = true, FirstItem = offer.Item.Name };
		return new(true, $"Rerolled {offer.Box} for {cost} more souls. {LootboxText.DescribeOffer(state.Offer)}", state.Offer);
	}

	/// <summary>Resale refund for an accepted item: half its original box price, even during immediate undo.</summary>
	public int ResaleRefund(ulong playerId, string itemName) =>
		LootboxCatalog.HalfPrice(_players.GetValueOrDefault(playerId)?.AcceptedBoxPrices.GetValueOrDefault(itemName) ?? 0);

	public LootboxActionResult TrySell(ulong playerId, string itemName, IReadOnlyCollection<string> owned,
		Func<string, bool> tryRemove, Func<int, bool> tryRefund)
	{
		if (!LootboxCatalog.OwnedContains(owned, itemName))
			return Fail($"You do not own {itemName}.");
		if (ResaleRefund(playerId, itemName) == 0)
			return Fail("Only accepted lootbox items can be sold.");
		return tryRemove(itemName) ? RefundNativeSale(playerId, itemName, tryRefund) : Fail($"Could not remove {itemName}.");
	}

	/// <summary>
	/// Refund a tracked accepted item that is already gone from the inventory. Native sales end here
	/// after the currency hook blocked their full-price or undo refund.
	/// </summary>
	public LootboxActionResult RefundNativeSale(ulong playerId, string itemName, Func<int, bool> tryRefund)
	{
		int refund = ResaleRefund(playerId, itemName);
		if (!Get(playerId).AcceptedBoxPrices.Remove(itemName))
			return Fail($"{itemName} is not a tracked accepted lootbox item.");
		return tryRefund(refund)
			? new(true, $"Sold {LootboxCatalog.DisplayName(itemName)} for {refund} souls (50% resale cap).")
			: Fail($"Removed {itemName}, but could not refund {refund} souls.");
	}

	private static LootItem Pick(List<LootItem> items, Random? rng) => items[(rng ?? Random.Shared).Next(items.Count)];

	private static LootboxActionResult Fail(string message) => new(false, message);
}

internal sealed class SavedShop
{
	public Dictionary<ulong, SavedLootboxPlayer> Players { get; set; } = [];
	public Dictionary<ulong, List<string>> BaselineItems { get; set; } = [];
	public Dictionary<int, double> BlockedPurchases { get; set; } = [];
	public List<int> NativeSales { get; set; } = [];
	public Dictionary<int, string> Status { get; set; } = [];
	public List<int> Open { get; set; } = [];
}

internal sealed class SavedLootboxPlayer
{
	public SavedOffer? Offer { get; set; }
	public Dictionary<string, int> BoxPrices { get; set; } = [];
}

internal sealed class SavedOffer
{
	public int Tier { get; set; }
	public LootItemType? Type { get; set; }
	public required LootItem Item { get; set; }
	public int BoxPrice { get; set; }
	public bool RerollUsed { get; set; }
	public string? FirstItem { get; set; }
}
