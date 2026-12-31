using DeadworksManaged.Api;

public sealed partial class Plugin
{
	public override void OnPrecacheResources() => _lobby.OnPrecacheResources();

	public override void OnGameStateChanged(EGameState newState)
	{
		if (_lobby.OnGameStateChanged(newState, Timer))
			_match?.OnMatchStarted(Timer);
		_match?.OnGameStateChanged(newState);
	}

	public override bool OnClientConnect(ClientConnectEvent args)
	{
		_lobby.OnClientConnect(args.SteamId);
		return true;
	}

	public override void OnClientFullConnect(ClientFullConnectEvent args)
	{
		if (args.Controller is { } controller)
			_match?.ForgetSlot(controller.Slot);
		_lobby.OnClientFullConnect(args);
	}

	public override void OnClientDisconnect(ClientDisconnectedEvent args)
	{
		_match?.ForgetSlot(args.Slot);
		_lobby.OnClientDisconnect(args);
	}

	public override HookResult OnClientConCommand(ClientConCommandEvent args)
	{
		if (_lobby.OnClientConCommand(args) == HookResult.Stop)
			return HookResult.Stop;
		return _match?.OnClientConCommand(args) ?? HookResult.Continue;
	}

	public override HookResult OnModifyCurrency(ModifyCurrencyEvent args) =>
		_match?.OnModifyCurrency(args) ?? HookResult.Continue;

	[GameEventHandler("player_death")]
	public HookResult OnPlayerDeath(GameEvent args)
	{
		_match?.OnPlayerDeath(args);
		return HookResult.Continue;
	}

	// Keep the dedicated server alive for /rematch.
	[GameEventHandler("gameover_msg")]
	public HookResult OnGameOver(GameEvent args) => _lobby.IsEnabled ? HookResult.Stop : HookResult.Continue;

	// ─── Pre-Match Custom Match Commands (Panorama UI + Vanilla Chat Fallback) ─

	[Command("lobby", "custom", Description = "Toggle the Custom Match UI, or print lobby status in chat")]
	public void CmdLobby(Caller caller) => _lobby.HandleToggleLobby(caller);

	[Command("amber", "king", "corrupted", Description = "Join The Hidden King (Amber)")]
	public void CmdAmber(CCitadelPlayerController caller, params string[] hero) =>
		_lobby.HandleJoinTeam(caller, LobbyTeam.Amber, heroQuery: string.Join(' ', hero));

	[Command("sapphire", "archmother", "enhanced", Description = "Join The Archmother (Sapphire)")]
	public void CmdSapphire(CCitadelPlayerController caller, params string[] hero) =>
		_lobby.HandleJoinTeam(caller, LobbyTeam.Sapphire, heroQuery: string.Join(' ', hero));

	[Command("spec", "spectate", "spectator", Description = "Move to Spectators")]
	public void CmdSpectate(CCitadelPlayerController caller) => _lobby.HandleJoinTeam(caller, LobbyTeam.Spectator);

	[Command("unassign", Description = "Move to Unassigned")]
	public void CmdUnassign(CCitadelPlayerController caller) => _lobby.HandleJoinTeam(caller, LobbyTeam.Unassigned);

	[Command("hero", "pick", "ready", Description = "Pick a hero to ready up (duplicate heroes enabled): /hero haze or /hero random")]
	public void CmdHero(CCitadelPlayerController caller, params string[] name) =>
		_lobby.HandleSelectHero(caller, string.Join(' ', name));

	[Command("unready", "clearhero", Description = "Clear your hero pick (mark yourself not ready)")]
	public void CmdUnready(CCitadelPlayerController caller) => _lobby.HandleClearHero(caller);

	[Command("heroes", Description = "List all playable heroes")]
	public void CmdHeroes(Caller caller) => _lobby.HandleListHeroes(caller);

	[Command("randomize", "randomteams", Description = "Randomize all players into Amber and Sapphire teams")]
	public void CmdRandomize(Caller caller) => _lobby.HandleRandomizeTeams(caller);

	[Command("swap", "swapteams", Description = "Swap Amber and Sapphire teams")]
	public void CmdSwap(Caller caller) => _lobby.HandleSwapTeams(caller);

	[Command("shuffle", Description = "Shuffle player slots within each team")]
	public void CmdShuffle(Caller caller) => _lobby.HandleShuffleWithinTeams(caller);

	[Command("start", "startmatch", Description = "Start the match once all assigned players have picked a hero")]
	public void CmdStart(Caller caller) => _lobby.HandleStartMatch(caller);

	[Command("rematch", "end", "endgame", "resetlobby", Description = "End the match and return everyone to the Custom Match lobby")]
	public void CmdRematch(Caller caller) => _lobby.HandleRematch(caller);

	[Command("ff", "forfeit", "surrender", Description = "Vote to give up the match. More than half of your team must agree")]
	public void CmdForfeit(CCitadelPlayerController caller) => _lobby.HandleForfeit(caller);

	[Command("warmup", Permission = LobbyController.VariantConfigPermission, Description = "Admin: toggle the warmup before the match")]
	public void CmdWarmup(Caller caller) => _lobby.Settings.Rule(caller, "warmup");

	[Command("host", Description = "Show the lobby host, or hand the role over (/host <player name or #slot>)")]
	public void CmdHost(Caller caller, params string[] player) => _lobby.HandleHost(caller, string.Join(' ', player));

	[Command("variants", "brawlmode", Permission = LobbyController.VariantConfigPermission, Description = "Admin: set team item variants (/variants <default|corrupted|enhanced|vanilla> or <amber|sapphire> <variant>)")]
	public void CmdVariants(Caller caller, params string[] args) => _lobby.Settings.ItemVariants(caller, args);

	[Command("ccguard", Permission = LobbyController.VariantConfigPermission, Description = "Toggle CC protection in lobby")]
	public void CmdCcGuard(Caller caller) => _lobby.Settings.Rule(caller, "cc");

	[Command("rarecorruption", Permission = LobbyController.VariantConfigPermission, Description = "Toggle 5% corrupted awards on Vanilla teams")]
	public void CmdRareCorruption(Caller caller) => _lobby.Settings.Rule(caller, "rare");

	[Command("christmas", Permission = LobbyController.VariantConfigPermission, Description = "Toggle the Christmas Broker in the lobby")]
	public void CmdChristmas(Caller caller) => _lobby.Settings.Rule(caller, "christmas");

	[Command("mode", "matchmode", Permission = LobbyController.VariantConfigPermission, Description = "Admin: set match mode (/mode <brawl|normal|royale|ffa>)")]
	public void CmdMode(Caller caller, params string[] args) => _lobby.Settings.Mode(caller, args);

	[Command("ffa", "freeforall", Description = "Show Free For All scores or settings (admin in the lobby: /ffa <kill limit>)")]
	public void CmdFreeForAll(Caller caller, params string[] args)
	{
		if (_lobby.IsEnabled && _lobby.Phase != LobbyPhase.Lobby && args.Length == 0)
			_match?.ReplyFreeForAllScores(caller);
		else
			_lobby.Settings.FreeForAll(caller, args);
	}

	[Command("matchmap", "setmap", Permission = LobbyController.VariantConfigPermission, Description = "Admin: set match map (/matchmap <midtown|harbor>)")]
	public void CmdMatchMap(Caller caller, params string[] args) => _lobby.Settings.Map(caller, args);

	[Command("harborbalance", "hbalance", Permission = LobbyController.VariantConfigPermission, Description = "Admin: toggle optional Harbor trooper/vault balance (/harborbalance [on|off])")]
	public void CmdHarborBalance(Caller caller, params string[] args) => _lobby.Settings.HarborBalance(caller, args);

	[Command("preset", "presets", Permission = LobbyController.VariantConfigPermission, Description = "Admin: keep match settings across server restarts (/preset <save|load|delete> <name> or /preset list)")]
	public void CmdPreset(Caller caller, params string[] args) => _lobby.Settings.Preset(caller, args);

	[Command("mayhem", Description = "Show Total Mayhem settings (admin: /mayhem <on|off|reset> or /mayhem set <control> <value>)")]
	public void CmdMayhem(Caller caller, params string[] args) => _lobby.Settings.Mayhem(caller, args);

	[Command("lootboxes", Description = "Admin: configure Lootboxes lobby mode (on|off|random|brawl|tier|typeandtier)")]
	public void CmdLootboxes(Caller caller, params string[] args) => _lobby.Settings.Lootboxes(caller, args);

	[Command("lootbox", "lb", Description = "In-match Lootbox shop and reveal commands (/lootbox help)")]
	public void CmdLootbox(Caller caller, params string[] args) => _match?.HandleLootboxCommand(caller, args);

	[Command("source", "license", Description = "Show the license and where to get the source code of this server")]
	public void CmdSource(Caller caller) => caller.Reply(SourceCode.Describe());

	[Command("reloadstatus", ServerOnly = true, ConsoleOnly = true, Description = "Say whether the plugin can be hot-reloaded now without losing state")]
	public void CmdReloadStatus(Caller caller) => caller.Reply(HotReload.Describe(_lobby.Phase, _lobby.State.Pending != null));

	[Command("invite", ServerOnly = true, ConsoleOnly = true, Description = "Show the invite code, or why there is none yet")]
	public void CmdInvite(Caller caller)
	{
		_join?.RefreshInfo();
		caller.Reply(_join?.Describe() ?? "[Join] off: OpenTunnel is not set up");
	}

	[Command("lobbyhelp", Description = "Show Custom Match lobby commands")]
	public void CmdLobbyHelp(Caller caller) => _lobby.HandleHelp(caller);
}
