using DeadworksManaged.Api;
using DeadworksManaged.Game;

/// <summary>
/// Writes team variant flags onto <see cref="Schema.ItemDraftItem_t"/> elements inside
/// <c>ItemDraftRoundState_t.m_vecOptions</c> and notifies Source 2's network state tracker.
/// </summary>
public static class DraftVariants
{
	private static readonly SchemaAccessor<short> UpgradeBits =
		new("ItemDraftItem_t"u8, "m_nUpgradeBits"u8, networkStateChangedOffset: 1);

	public static void ApplyToItem(TeamItemVariant variant, Schema.ItemDraftItem_t item)
	{
		short bits = unchecked((short)item.m_nUpgradeBits);
		short target = unchecked((short)Variants.Apply(variant, (int)item.m_nUpgradeBits));
		// Empty slots have item ID 0.
		if (item.m_unItemID != 0 && target != bits && item.Handle != 0)
			UpgradeBits.Set(item.Handle, target);
	}
}
