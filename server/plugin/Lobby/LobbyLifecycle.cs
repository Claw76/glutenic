using DeadworksManaged.Api;

public enum LobbyPhase
{
	Lobby = 0,
	Starting = 1,
	InMatch = 2,
	PostGame = 3,
}

/// <summary>
/// Pure rules for how the lobby intercepts engine game-state changes.
/// Kept separate from <see cref="LobbyController"/> so the flow is unit-testable.
/// </summary>
public static class LobbyLifecycle
{
	public const int PollIntervalMs = 500;
	public const int AutoReturnDelaySeconds = 3;
	public const float MatchStartCountdownSeconds = 5f;

	public static bool ShouldAllowGameStateChange(
		LobbyPhase phase, EGameState currentState, EGameState newState, bool warmup = false)
	{
		// Prevent clients from auto-disconnecting on End during a rematch reload.
		if (newState == EGameState.End)
			return false;

		if (phase != LobbyPhase.Lobby)
			return true;

		// The warmup is a round that nobody can finish. The map reloads after it.
		if (warmup)
			return currentState == EGameState.PreGameWait && newState == EGameState.GameInProgress;

		// Let WaitingForPlayersToJoin -> HeroSelection -> MatchIntro -> WaitForMapToLoad -> PreGameWait
		// advance so clients mount the live HUD, then hold in PreGameWait until Start Match.
		if (newState == EGameState.PreGameWait)
			return true;
		if (currentState == EGameState.PreGameWait && newState != EGameState.PreGameWait)
			return false;
		if (newState == EGameState.GameInProgress)
			return false;
		return true;
	}

	/// <summary>
	/// In Normal mode (dl_harbor and dl_midtown), the engine starts lane trooper
	/// waves during PreGameWait once GameClock passes citadel_trooper_spawn_initial,
	/// and resetting m_flGameStartTime on GameInProgress then stalls future waves by the
	/// lobby wait duration. Keep trooper spawning disabled while holding the pre-match lobby.
	/// </summary>
	public static bool ShouldEnableTrooperSpawning(LobbyPhase phase) =>
		phase is LobbyPhase.InMatch or LobbyPhase.PostGame;

	/// <summary>
	/// Pin m_flGameStartTime to CurTime while holding PreGameWait so GameClock stays
	/// at 0 and timed Normal-mode map spawns (neutrals, breakables, vaults) do not tick
	/// before Start Match.
	/// </summary>
	public static bool ShouldHoldPreGameClock(LobbyPhase phase, EGameState gameState, bool warmup = false) =>
		phase == LobbyPhase.Lobby && (gameState == EGameState.PreGameWait || warmup && gameState == EGameState.GameInProgress);

	/// <summary>
	/// Normal matches (Midtown and Harbor) start through MatchIntro + PreGameWait
	/// countdown so players stay locked in base and launch down their lane's zipline
	/// with boost. Street Brawl uses its own direct Round 1 draft transition.
	/// </summary>
	public static bool ShouldUseMatchIntroStart(MatchTarget target) =>
		target.Rules == MatchRules.Normal;
}
