using DeadworksManaged.Api;
using Glutenic.Content;

/// <summary>Content that only works if the game loaded what glutenic-host built.</summary>
public sealed class ProbeContent : IContentDefinition
{
	public const string Item = "upgrade_glutenic_probe";
	public const string Ability = "ability_glutenic_probe";

	public void Define(ContentBuilder content)
	{
		content.Item(Item, from: "upgrade_health").Set("BonusHealth", 1234);
		content.Ability(Ability, from: "ability_sleep_dagger").Set("AbilityCooldown", 77);
		content.Data("scripts/heroes.vdata_c")
			.Set(["hero_haze", "m_mapBoundAbilities", "ESlot_Signature_2"], Ability);
	}
}

public sealed class Probe : DeadworksPluginBase
{
	public override string Name => "Offline content probe";
	private static readonly (string Name, bool Corrupted, string Label)[] Items =
	[
		("upgrade_health", false, "stock item"),
		("upgrade_health", true, "corrupted item"),
		(ProbeContent.Item, false, "new item"),
	];

	private bool _selected;
	private int _step;
	private int _polls;
	private double _next;
	private int _before;
	private int _with;
	private CCitadelPlayerController? _bot;

	private static void Out(string text) => Console.WriteLine($"[ContentProbe] {text}");

	public override void OnLoad(bool isReload) => Timer.Every(200.Milliseconds(), Poll);

	public override bool OnGameStateChanging(EGameState currentState, EGameState newState)
	{
		if (!_selected && newState == EGameState.WaitingForPlayersToJoin)
		{
			MatchEngine.Initialize(MatchTarget.Midtown);
			_selected = true;
		}
		return !_selected || _step > 0 || LobbyLifecycle.ShouldAllowGameStateChange(LobbyPhase.Lobby, currentState, newState);
	}

	private void Poll()
	{
		if (!_selected || !GameRules.IsValid || Server.IsChangingLevel || GlobalVars.CurTime < _next)
			return;
		_next = GlobalVars.CurTime + 1.5;
		try
		{
			if (Step())
				_step++;
		}
		catch (Exception ex)
		{
			Out($"FAIL step {_step}: {ex.Message}");
			_selected = false;
		}
	}

	private bool Step()
	{
		if (_step == 0)
		{
			if (GameRules.GameState != EGameState.PreGameWait || ++_polls < 2)
				return false;
			_step = 1;
			GameRules.ChangeGameState(EGameState.GameInProgress);
			return false;
		}
		if (_step == 1)
		{
			// Bots pick random heroes. If one already plays Haze, no other bot can select her.
			var bots = Players.GetAll().Where(player => player.GetHeroPawn() is { IsValid: true }).ToList();
			_bot = bots.Find(player => player.GetHeroPawn()!.HeroID == Heroes.Haze);
			if (_bot == null)
			{
				_bot = bots.FirstOrDefault();
				_bot?.SelectHero(Heroes.Haze);
			}
			_next += 2;
			return _bot != null;
		}
		// The hero change takes a moment, longer on a busy machine.
		if (_bot?.GetHeroPawn() is not { IsValid: true } pawn || pawn.HeroID != Heroes.Haze)
			return false;
		if (_step == 2)
		{
			Out($"haze ability 2 {pawn.AbilityComponent.GetAbilityBySlot(EAbilitySlot.Signature2)?.AbilityName}");
			return true;
		}
		// Each item takes three polls: add, remove, compare.
		var (item, corrupted, label) = Items[(_step - 3) / 3];
		int health = pawn.GetMaxHealth();
		switch ((_step - 3) % 3)
		{
			case 0:
				_before = health;
				if (pawn.AddItem(item, enhanced: false, corrupted: corrupted) is not { IsValid: true })
					throw new InvalidOperationException($"could not add {item}");
				break;
			case 1:
				_with = health;
				pawn.RemoveItem(item);
				break;
			default:
				Out($"{label} before={_before} with={_with} after={health}");
				if (_step == 2 + 3 * Items.Length)
				{
					Out("=== DONE ===");
					_selected = false;
				}
				break;
		}
		return true;
	}
}
