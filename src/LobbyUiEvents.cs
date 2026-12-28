using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;

/// <summary>Routes lobby button clicks to the same actions as the chat commands.</summary>
internal static class LobbyUiEvents
{
	public static void Register(LobbyController lobby)
	{
		var panel = UI.Panel(LobbyUi.LobbyPanelId);
		var settings = lobby.Settings;

		void On(string name, Action<Caller> action) => panel.On(name, e => action(Caller.Of(e.Caller)));

		panel.On(LobbyUi.EvJoinTeam, e =>
		{
			if (int.TryParse(e.ArgAt(0), out int team))
				lobby.HandleJoinTeam(e.Caller, (LobbyTeam)team, int.TryParse(e.ArgAt(1), out int row) ? row : -1);
		});
		panel.On(LobbyUi.EvUnassign, e => lobby.HandleJoinTeam(e.Caller, LobbyTeam.Unassigned));
		panel.On(LobbyUi.EvSpectate, e => lobby.HandleJoinTeam(e.Caller, LobbyTeam.Spectator));
		panel.On(LobbyUi.EvOpenPicker, e =>
		{
			if (lobby.Phase == LobbyPhase.Lobby)
				lobby.HandleSelectHero(e.Caller, "");
		});
		panel.On(LobbyUi.EvHideUi, e => lobby.HideUi(e.Caller));
		On(LobbyUi.EvSwapTeams, lobby.HandleSwapTeams);
		On(LobbyUi.EvRandomizeTeams, lobby.HandleRandomizeTeams);
		On(LobbyUi.EvShuffleWithin, lobby.HandleShuffleWithinTeams);
		On(LobbyUi.EvStartMatch, lobby.HandleStartMatch);
		On(LobbyUi.EvReloadMap, lobby.HandleRematch);

		panel.On(LobbyUi.EvSelectTarget, e =>
		{
			if (e.ArgAt(0) == "royale")
			{
				settings.BattleRoyale(Caller.Of(e.Caller));
				return;
			}
			if (e.ArgAt(0) == "ffa")
			{
				settings.SelectFreeForAll(Caller.Of(e.Caller));
				return;
			}
			MatchTarget? target = e.ArgAt(0).Trim().ToLowerInvariant() switch
			{
				"brawl" => MatchTarget.Brawl,
				"midtown" => MatchTarget.Midtown,
				"harbor" => MatchTarget.Harbor,
				_ => null,
			};
			if (target != null)
				settings.Target(Caller.Of(e.Caller), target);
		});
		panel.On(LobbyUi.EvCycleVariant, e =>
		{
			if (int.TryParse(e.ArgAt(0), out int team))
				settings.CycleVariant(Caller.Of(e.Caller), (LobbyTeam)team);
		});
		panel.On(LobbyUi.EvVariantPreset, e =>
		{
			if (!string.IsNullOrWhiteSpace(e.ArgAt(0)))
				settings.ItemVariants(Caller.Of(e.Caller), [e.ArgAt(0)]);
		});
		panel.On(LobbyUi.EvRule, e => settings.Rule(Caller.Of(e.Caller), e.ArgAt(0)));
		On(LobbyUi.EvToggleHarborBalance, caller => settings.HarborBalance(caller));

		On(LobbyUi.EvMayhemToggle, settings.ToggleMayhem);
		On(LobbyUi.EvMayhemTarget, settings.CycleMayhemTarget);
		On(LobbyUi.EvMayhemReset, settings.ResetMayhem);
		panel.On(LobbyUi.EvMayhemAdjust, e =>
		{
			if (int.TryParse(e.ArgAt(1), out int direction))
				settings.AdjustMayhem(Caller.Of(e.Caller), e.ArgAt(0), direction);
		});

		On(LobbyUi.EvEnableLootboxes, settings.EnableLootboxes);
		On(LobbyUi.EvDisableLootboxes, settings.DisableLootboxes);
		On(LobbyUi.EvCycleLootboxPool, settings.CycleLootboxPool);
		On(LobbyUi.EvCycleLootboxLayout, settings.CycleLootboxLayout);
	}
}
