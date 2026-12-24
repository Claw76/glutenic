using System.Numerics;
using DeadworksManaged.Api;
using DeadworksManaged.Game;

/// <summary>What a hero owns and how much still fits.</summary>
internal static class ItemSlots
{
	/// <summary>The normal slots and the team's unlocked flex slots.</summary>
	public static int Total(CCitadelPlayerPawn pawn)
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

	public static List<string> Owned(CCitadelPlayerPawn pawn) =>
		[.. pawn.AbilityComponent.Abilities.Where(a => a.IsValid && a.IsItem).Select(a => a.AbilityName)
			.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase)];
}
