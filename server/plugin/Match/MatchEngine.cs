using DeadworksManaged.Api;
using DeadworksManaged.Game;
using EngineMode = DeadworksManaged.Api.ECitadelGameMode;

/// Keep the engine's wave scheduler and intervals; only move its first deadline.
internal sealed class FirstWaveTiming
{
	private float? _original;

	public void SetImmediate(bool immediate)
	{
		if (!immediate && !_original.HasValue)
			return;
		if (ConVar.Find("citadel_trooper_spawn_initial") is not { IsValid: true } delay)
		{
			Console.WriteLine("[MatchEngine] Initial trooper spawn delay unavailable");
			return;
		}
		if (immediate)
		{
			_original ??= delay.GetFloat();
			delay.SetFloat(0f);
		}
		else
		{
			delay.SetFloat(_original.GetValueOrDefault());
			_original = null;
		}
	}
}

/// <summary>Process defaults. Explicit lobby options survive map changes.</summary>
public sealed record ServerOptions(MatchTarget InitialTarget, bool LobbyEnabled, bool VariantsEnabled)
{
	/// <summary>Path of opentunnel.exe. Players can join by invite when it is set.</summary>
	public string? Tunnel { get; init; }

	/// <summary>The optional maps the host enabled, as glutenic-host reads them for the recipe.</summary>
	public string? Maps { get; init; }

	public static ServerOptions Read(Func<string, string?> env)
	{
		bool brawl = env("STREET_BRAWL") == "1";
		bool lobby = env("BRAWL_LOBBY") switch { "1" => true, "0" => false, _ => brawl };
		return new(brawl ? MatchTarget.Brawl : MatchTarget.Midtown, lobby,
			env("BRAWL_VARIANTS") == "1") { Tunnel = env("GLUTENIC_TUNNEL"), Maps = env("GLUTENIC_MAPS") };
	}

	// With no custom lobby or explicit Brawl request, leave engine selection alone.
	public bool SelectRules => LobbyEnabled || InitialTarget == MatchTarget.Brawl;
}

/// <summary>Deadworks boundary for map-scoped engine rules.</summary>
internal static class MatchEngine
{
	private static readonly SchemaAccessor<bool> BrokerDisabled =
		new("CCitadelGameRules"u8, "m_bChristmasBrokerDisabledByLobby"u8);

	public static void SetChristmasBroker(bool enabled)
	{
		if (GameRules.IsValid)
			BrokerDisabled.Set(GameRules.Pointer, !enabled);
	}

	public static bool ChristmasBrokerEnabled => GameRules.IsValid && !BrokerDisabled.Get(GameRules.Pointer);

	private static readonly SchemaAccessor<uint> Mode = new("CCitadelGameRules"u8, "m_eGameMode"u8);

	public static MatchRules? CurrentRules => !GameRules.IsValid ? null : GameRules.GameMode switch
	{
		EngineMode.StreetBrawl => MatchRules.StreetBrawl,
		EngineMode.Normal => MatchRules.Normal,
		_ => null,
	};

	public static void Initialize(MatchTarget target)
	{
		if (GameRules.Pointer == 0)
		{
			Console.WriteLine("[MatchEngine] Game rules unavailable during mode selection");
			return;
		}
		var mode = target.Rules switch
		{
			MatchRules.StreetBrawl => Schema.ECitadelGameMode.k_ECitadelGameMode_StreetBrawl,
			MatchRules.Normal => Schema.ECitadelGameMode.k_ECitadelGameMode_Normal,
			_ => throw new ArgumentOutOfRangeException(nameof(target)),
		};
		StreetBrawlLeftovers.Prepare(target.Rules);
		Mode.Set(GameRules.Pointer, (uint)mode);
		Console.WriteLine($"[MatchEngine] mode={GameRules.GameMode} entering WaitingForPlayersToJoin (requested {target.Rules})");
	}
}
