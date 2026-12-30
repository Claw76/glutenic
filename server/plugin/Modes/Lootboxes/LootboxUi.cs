using System.Text.Json;
using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;

public readonly record struct LootboxResaleView(string ItemName, string DisplayName, int BoxPrice, int Refund);

public sealed record LootboxShopView(
	LootboxSettings Settings, Heroes Hero, int Balance, int OwnedCount, int TotalSlots,
	IReadOnlyList<LootBoxOption> Boxes, PendingOffer? Offer, bool CanReroll,
	string? RerollBlockedReason, IReadOnlyList<LootboxResaleView> Accepted,
	string? StatusMessage, int[]? ImbueSlots = null);

/// <summary>Subscriptions only. The native shop owns visibility, input and cursor.</summary>
public sealed class LootboxUi
{
	public const string PanelId = "sb_lootbox_native";
	private readonly HashSet<int> _open = [];
	public bool IsOpen(int slot) => _open.Contains(slot);
	public IReadOnlyCollection<int> OpenSlots => _open;
	public void Close(int slot) => _open.Remove(slot);
	public void CloseAll() => _open.Clear();

	public void Open(int slot, LootboxShopView view)
	{
		_open.Add(slot);
		UI.Panel(PanelId).SendRaw(RecipientFilter.Single(slot), Encode(view));
	}

	// Send only the visible page. Null slots means ordinary take; [] means no legal target.
	internal static string Encode(LootboxShopView view) => JsonSerializer.Serialize(new
	{
		pool = LootboxCatalog.PoolLabel(view.Settings.Pool),
		souls = view.Balance, owned = view.OwnedCount, capacity = view.TotalSlots,
		status = view.StatusMessage,
		boxes = view.Offer == null ? view.Boxes.Select(b => new
		{
			tier = b.Box.Tier, type = (int?)b.Box.Type, cost = b.Price,
			count = b.EligibleCount, reason = b.Enabled ? null :
				view.OwnedCount >= view.TotalSlots ? "Full" : "Unavailable"
		}) : null,
		offer = view.Offer is { } o ? new
		{
			name = o.Item.DisplayName, icon = o.Item.IconSrc, tier = o.Item.Tier,
			type = LootboxCatalog.TypeLabel(o.Item.Type), description = o.Item.Description,
			effects = o.Item.Effects, spent = o.TotalSpent, refund = o.RefundAmount,
			net = o.NetCostAfterDecline, reroll = o.RerollCost, used = o.RerollUsed,
			canReroll = view.CanReroll, reason = view.RerollBlockedReason, slots = view.ImbueSlots
		} : null,
		items = view.Accepted.Select(i => new { id = i.ItemName, name = i.DisplayName, refund = i.Refund })
	});
}

public static class LootboxText
{
	public static string DescribeOffer(PendingOffer offer) =>
		$"Offer: {offer.Item.DisplayName} ({LootboxCatalog.TypeLabel(offer.Item.Type)} T{offer.Item.Tier}). " +
		$"Take equips it (total spent {offer.TotalSpent}). " +
		$"Decline refunds {offer.RefundAmount} (net cost {offer.NetCostAfterDecline}" +
		(offer.RerollUsed ? "; reroll fee is non-refundable)." : $"). Reroll costs {offer.RerollCost} more.");
}
