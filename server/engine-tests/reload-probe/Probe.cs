using System.Text;
using DeadworksManaged.Api;

/// <summary>Console commands that put bots into states a reload must keep, and print those states.</summary>
public sealed partial class Plugin
{
#if NEW_BUILD
	private const string Build = "new";
#else
	private const string Build = "old";
#endif

	[Command("probe_seat", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeSeat(Caller caller)
	{
		int row = 0;
		foreach (var member in _lobby.State.Members.OrderBy(m => m.Slot).Take(2))
		{
			var team = row++ == 0 ? LobbyTeam.Amber : LobbyTeam.Sapphire;
			_lobby.State.TryJoinTeam(member.Slot, team, 1, out _);
			_lobby.State.TrySelectHero(member.Slot, team == LobbyTeam.Amber ? Heroes.Haze : (Heroes)14, out _);
			_lobby.State.EditOverride($"#{member.Slot}", "fire", "2", out _);
		}
		caller.Reply($"[ReloadProbe] seated {row}");
	}

	/// <summary>One bot owns an accepted item, the other has an undecided offer after a reroll.</summary>
	[Command("probe_shop", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeShop(Caller caller)
	{
		var bots = Bots();
		foreach (var bot in bots)
			bot.GetHeroPawn()!.ModifyCurrency(ECurrencyType.EGold, 20000, ECurrencySource.ECheats, false, true, false);
		var shop = _match!.Shop!;
		var steps = new List<LootboxActionResult> { shop.BuyBox(bots[0], 1, null) };
		for (int target = 0; target <= 4; target++)
			if (shop.TakeOffer(bots[0], target == 0 ? null : target) is { Ok: true } taken)
			{
				steps.Add(taken);
				break;
			}
		steps.Add(shop.BuyBox(bots[1], 2, null));
		steps.Add(shop.RerollOffer(bots[1]));
		caller.Reply($"[ReloadProbe] shop ok={steps.Count == 4 && steps.All(s => s.Ok)} " + string.Join(" / ", steps.Select(s => s.Message)));
	}

	[Command("probe_items", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeItems(Caller caller) => caller.Reply("[ReloadProbe] items ok="
		+ Bots().All(bot => bot.GetHeroPawn()!.AddItem(LootboxCatalog.Items.First().Name, enhanced: false, corrupted: false) is { IsValid: true }));

	[Command("probe_decline", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeDecline(Caller caller) =>
		caller.Reply($"[ReloadProbe] decline {_match!.Shop!.DeclineOffer(Bots()[1])}");

	[Command("probe_state", ServerOnly = true, ConsoleOnly = true)]
	public void ProbeState(Caller caller)
	{
		var session = new SavedSession { Match = _match!.Save() };
		session.Match.CrowdControl = null; // Moves with the fight. Unit tests cover it.
		_lobby.Save(session);
		var pawns = Bots().Select(bot =>
		{
			var pawn = bot.GetHeroPawn();
			var mods = pawn?.ModifierProp?.Modifiers.Where(m => m.IsValid).Select(m => m.SubclassVData?.Name).ToList() ?? [];
			var plan = MayhemPolicy.BuildNativePlan(_lobby.State.ResolveMayhem((LobbyTeam)bot.TeamNum, _lobby.State.GetMember(bot.Slot)));
			var items = pawn?.AbilityComponent.Abilities.Where(a => a.IsValid && a.IsItem).Select(a => a.AbilityName).Order().ToList() ?? [];
			return $"slot={bot.Slot} team={bot.TeamNum} hero={pawn?.HeroID} pawn={pawn?.EntityHandle} items={string.Join('+', items)}"
				+ (pawn is { IsAlive: true } && _lobby.Phase == LobbyPhase.InMatch
					? $" mayhem={string.Join('+', plan.Modifiers.Select(p => mods.Count(m => m == p.VData)))}" : " mayhem=none");
		});
		caller.Reply($"[ReloadProbe] build={Build} clock={GameRules.GameClock:0.0} state={GameRules.GameState}"
			+ $" troopers={ConVar.Find("citadel_trooper_spawn_enabled")!.GetBool()} first={ConVar.Find("citadel_trooper_spawn_initial")!.GetFloat()}"
			+ $"\n[ReloadProbe] pawns {string.Join(" | ", pawns)}");
		// The console cuts long lines, so send the snapshot in pieces.
		foreach (char[] part in Convert.ToBase64String(Encoding.UTF8.GetBytes(HotReload.Encode(session))).Chunk(400))
			caller.Reply($"[ReloadProbe] saved {new string(part)}");
		caller.Reply("[ReloadProbe] end");
	}

	private static List<CCitadelPlayerController> Bots() => Players.GetAll().Where(p => p.IsBot).OrderBy(p => p.Slot).ToList();
}
