using DeadworksManaged.Api;

/// <summary>Gives heroes the souls that fit the moment they join.</summary>
internal static class Wallet
{
	private const int DefaultStart = 600;

	/// <summary>The starting souls of the game itself, so a Valve change also applies here.</summary>
	public static int StartingSouls => ConVar.Find("citadel_player_starting_gold") is { IsValid: true } gold ? gold.GetInt() : DefaultStart;

	public static void Set(CCitadelPlayerPawn pawn, int souls)
	{
		int change = souls - pawn.GetCurrency(ECurrencyType.EGold);
		if (change != 0)
			pawn.ModifyCurrency(ECurrencyType.EGold, change, ECurrencySource.EStartingAmount, silent: true);
	}

	/// <summary>Everyone starts equal, whatever they had or bought before the match.</summary>
	public static void ResetForStart(CCitadelPlayerPawn pawn, string name)
	{
		var items = ItemSlots.Owned(pawn);
		foreach (string item in items)
			pawn.RemoveItem(item);
		int before = pawn.GetCurrency(ECurrencyType.EGold);
		Set(pawn, StartingSouls);
		Console.WriteLine($"[BrawlLobby] Start souls {name}: {before} -> {pawn.GetCurrency(ECurrencyType.EGold)}, removed {items.Count} item(s)");
	}

	/// <summary>What a late joiner gets to reach the average of the others.</summary>
	internal static int CatchUp(IReadOnlyCollection<int> others, int own) =>
		others.Count == 0 ? 0 : Math.Max(0, (int)others.Average() - own);
}
