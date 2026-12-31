using System.Numerics;
using DeadworksManaged.Api;

/// <summary>
/// Lets everyone hurt everyone by giving each player a combat team of their own.
/// Melee and abilities only compare team numbers. Bullets need <see cref="IgnoreShooter"/> too.
/// </summary>
internal static class SoloTeams
{
	/// <summary>The engine uses the teams up to 4 itself.</summary>
	public const int First = 5;
	public const int Count = 12;

	public static int For(int player) => player is >= 0 and < Count ? First + player
		: throw new ArgumentOutOfRangeException(nameof(player), player, $"There are {Count} solo teams.");

	/// <summary>Follows the player, because slot numbers are reused. Bots have no Steam ID.</summary>
	public static ulong PlayerKey(ulong steamId, int slot) =>
		steamId != 0 ? steamId : 0x8000000000000000UL | (uint)slot;

	/// <summary>True for a hero who plays in the match, on a side or alone.</summary>
	public static bool IsPlaying(int team) => team is 2 or 3 or >= First and < First + Count;

	public static void Apply(CCitadelPlayerController controller, int team)
	{
		if (controller.TeamNum != team || controller.GetHeroPawn() is { IsValid: true } current && current.TeamNum != team)
		{
			controller.ChangeTeam(team, keepHero: true);
			// ChangeTeam does not set the numbers above 4 that damage checks read.
			if (controller.TeamNum != team)
				controller.TeamNum = team;
			if (controller.GetHeroPawn() is { IsValid: true } changed && changed.TeamNum != team)
				changed.TeamNum = team;
		}
		if (controller.GetHeroPawn() is not { IsValid: true } pawn)
			return;
		if (team >= First)
			LeaveBase(pawn);
		foreach (var ability in pawn.AbilityComponent.Abilities)
			if (ability.IsValid && ability.TeamNum != team)
				ability.TeamNum = team;
	}

	/// <summary>
	/// The base does not notice when someone who changed teams inside it walks out, so
	/// its protection would make them invulnerable for the rest of the match.
	/// </summary>
	private static void LeaveBase(CCitadelPlayerPawn pawn)
	{
		foreach (string protection in new[] { "modifier_citadel_in_fountain", "modifier_citadel_in_friendly_base" })
			if (pawn.ModifierProp?.Modifiers.Any(m => m.IsValid && m.SubclassVData?.Name == protection) == true)
				pawn.RemoveModifier(protection);
		if (pawn.Schema.m_bInRegenerationZone)
			pawn.Schema.m_bInRegenerationZone = false;
	}

	/// <summary>Shops only serve their own side. Everyone can use the neutral ones.</summary>
	public static void OpenShops()
	{
		const int neutral = 4;
		foreach (var shop in Entities.ByDesignerName("trigger_item_shop"))
			if (shop.IsValid && shop.TeamNum != neutral)
				shop.TeamNum = neutral;
	}

	/// <summary>Where the shops outside the bases are. The ones in the bases are below their zones.</summary>
	public static List<Vector3> StreetShops() => [.. Entities.ByDesignerName("trigger_item_shop")
		.Where(shop => shop.IsValid && MathF.Abs(shop.Position.Y) < 5000).Select(shop => shop.Position)];

	private static readonly HashSet<string> Objectives = new(StringComparer.OrdinalIgnoreCase)
	{
		"npc_trooper", "npc_trooper_boss", "npc_boss_tier1", "npc_boss_tier2", "npc_boss_tier3", "npc_boss_tier3core",
		"npc_barrack_boss", "npc_base_defense_sentry", "npc_super_neutral",
	};

	public static bool IsObjective(string? designerName) => designerName != null && Objectives.Contains(designerName);

	/// <summary>
	/// Everything that fights for a side: it would attack everyone, and a destroyed Patron would end the match.
	/// Some appear later, so repeat this.
	/// </summary>
	public static void RemoveObjectives()
	{
		var removed = Entities.All.Where(e => e.IsValid && IsObjective(e.DesignerName)).ToList();
		foreach (var entity in removed)
			entity.Remove();
		if (removed.Count > 0)
			Console.WriteLine("[SoloTeams] Removed " + string.Join(", ", removed.GroupBy(e => e.DesignerName).Select(g => $"{g.Count()} {g.Key}")));
	}

	/// <summary>The end screen only knows the two sides. The winner takes one and everyone else the other.</summary>
	public static void EndMatch(IEnumerable<CCitadelPlayerController> players, Func<CCitadelPlayerController, bool> isWinner)
	{
		const int winners = 2, losers = 3;
		foreach (var controller in players.ToList())
			Apply(controller, isWinner(controller) ? winners : losers);
		GameRules.WinningTeam = winners;
	}

	private const int ShooterOffset = 0x04;
	private const int IgnoredEntityOffset = 0xC4;
	private const uint NoEntity = uint.MaxValue;

	/// <summary>
	/// A bullet passes through its shooter only because it passes through the shooter's team, and the
	/// engine knows no team above 4. Without this, players shoot themselves. The engine sends
	/// OverrideShotParams for each new bullet, with a pointer to the bullet's settings. One of them is
	/// an entity to ignore, which guns leave empty. The offsets are from build 6965;
	/// server/engine-tests/test_battle_royale.py and server/engine-tests/test_free_for_all.py check them.
	/// </summary>
	public static unsafe void IgnoreShooter(ModifierEvent evt)
	{
		if (evt.Event != EModifierEvent.OverrideShotParams || evt.Caster is not { } shooter
			|| shooter.TeamNum < First || evt.EventData == 0)
			return;
		byte* shot = *(byte**)evt.EventData;
		if (shot == null || *(uint*)(shot + ShooterOffset) != shooter.EntityHandle)
			return;
		uint* ignored = (uint*)(shot + IgnoredEntityOffset);
		if (*ignored == NoEntity)
			*ignored = shooter.EntityHandle;
	}
}
