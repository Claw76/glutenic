using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;

/// <summary>
/// Server-driven Panorama UI for the pre-match Custom Match lobby,
/// styled closely after Deadlock's native Custom Match screen.
/// </summary>
public sealed class LobbyUi
{
	public const string LobbyPanelId = "sb_custom_lobby";

	public const string EvJoinTeam = "team";
	public const string EvUnassign = "unassign";
	public const string EvSpectate = "spec";
	public const string EvOpenPicker = "open_picker";
	public const string EvSwapTeams = "swap";
	public const string EvRandomizeTeams = "randomize";
	public const string EvShuffleWithin = "shuffle";
	public const string EvStartMatch = "start";
	public const string EvReloadMap = "reload_map";
	public const string EvHideUi = "hide";
	public const string EvCycleVariant = "cycle_variant";
	public const string EvVariantPreset = "variant_preset";
	public const string EvSelectTarget = "select_target";
	public const string EvToggleHarborBalance = "toggle_harbor_balance";
	public const string EvMayhemToggle = "mayhem_toggle";
	public const string EvMayhemAdjust = "mayhem_adjust";
	public const string EvMayhemReset = "mayhem_reset";
	public const string EvMayhemTarget = "mayhem_target";
	public const string EvRule = "toggle_rule";
	public const string EvEnableLootboxes = "enable_lootboxes";
	public const string EvDisableLootboxes = "disable_lootboxes";
	public const string EvCycleLootboxPool = "cycle_lootbox_pool";
	public const string EvCycleLootboxLayout = "cycle_lootbox_layout";

	private readonly HashSet<int> _openLobby = [];

	// ─── Palette matching Deadlock's Custom Match screen ───────────────────
	private const string Cream = "#EFE7D6";
	private const string Muted = "#A7A295";
	private const string DimText = "#7E7B72";
	private const string AmberHeader = "#A68214";
	private const string AmberSlotEmpty = "#4A2C14";
	private const string AmberSlotEmptyHover = "#633B1B";
	private const string AmberSlotReady = "#8F6E10";
	private const string AmberSlotPicking = "#5E4612";
	private const string SapphireHeader = "#4F6EC7";
	private const string SapphireSlotEmpty = "#1C2846";
	private const string SapphireSlotEmptyHover = "#293B66";
	private const string SapphireSlotReady = "#334C94";
	private const string SapphireSlotPicking = "#243463";
	private const string LaneYellow = "#E6C62E";
	private const string LaneBlue = "#4E82E8";

	private const string ScrimStyle = "width: 100%; height: 100%; background-color: #08090BD4";
	private const string ModalStyle = "horizontal-align: center; vertical-align: center; width: 1120px; background-color: #141614F5; " +
		"border: 1px solid #FFFFFF1C; border-radius: 4px";
	private const string SidebarStyle = "width: 276px; height: 100%; background-color: #0D0F0DF8; padding: 22px 18px 20px 18px; " +
		"border-right: 1px solid #FFFFFF12";
	private const string MainPaneStyle = "width: fill-parent-flow(1.0); padding: 22px 24px 18px 24px";
	private const string SettingRowStyle = "width: 100%; height: 32px; margin-bottom: 6px; padding: 0px 10px; background-color: #1E2225; " +
		"border: 1px solid #FFFFFF1A; border-radius: 2px";
	private const string SettingTextStyle = $"vertical-align: center; font-size: 13px; color: {Cream}";
	private const string SectionHeaderBarStyle = "width: 100%; height: 24px; background-color: #050606; margin-top: 12px; margin-bottom: 8px";
	private const string SectionHeaderTextStyle = "width: 100%; vertical-align: center; text-align: center; font-size: 12px; font-weight: bold; " +
		$"color: {Cream}";
	private const string PillButtonStyle = "padding: 7px 16px; margin: 0px 5px; background-color: #151715E0; border: 1px solid #FFFFFF55; " +
		"border-radius: 16px";
	private const string PillButtonHover = "background-color: #FFFFFF22; border: 1px solid #FFFFFFAA";
	private const string PillButtonPress = "background-color: #FFFFFF3A";
	private const string PillButtonText = $"font-size: 12px; color: {Cream}; text-align: center; vertical-align: center";
	private const string SlotRowBase = "width: 100%; height: 56px; margin-bottom: 6px; border-radius: 2px";
	private const string EmptySlotLabelStyle = "vertical-align: center; margin-left: 14px; font-size: 15px; color: #C9C3B4AA";
	private const string AvatarBoxStyle = "width: 38px; height: 38px; vertical-align: center; margin-left: 10px; background-color: #0B0C0E; " +
		"border: 1px solid #FFFFFF2A; border-radius: 2px";
	private const string ReadyUpButtonStyle = "vertical-align: center; margin-right: 10px; padding: 5px 12px; background-color: #E7DFC8; " +
		"border: 1px solid #FFFFFF; border-radius: 2px";
	private const string ReadyUpButtonHover = "background-color: #FFF8E6";
	private const string ReadyUpButtonText = "font-size: 12px; font-weight: bold; color: #141412; text-align: center";

	public bool IsLobbyOpen(int slot) => _openLobby.Contains(slot);
	public IReadOnlyCollection<int> OpenSlots => _openLobby;

	public void OpenLobby(int slot, LobbyState state, bool viewerIsAdmin, bool viewerIsHost)
	{
		if (!Show(slot, state, viewerIsAdmin, viewerIsHost))
			return;
		_openLobby.Add(slot);
		UI.Panel(LobbyPanelId).RequestCursor(RecipientFilter.Single(slot));
	}

	private static bool Show(int slot, LobbyState state, bool viewerIsAdmin, bool viewerIsHost)
	{
		if (!UI.HasClientBootstrap(slot) || Players.FromSlot(slot) is not { IsBot: false } player)
			return false;
		UI.Panel(LobbyPanelId).BuildLayout(player.Recipients, BuildLobbyTree(state, slot, viewerIsAdmin, viewerIsHost));
		return true;
	}

	public void CloseForSlot(int slot)
	{
		if (_openLobby.Remove(slot))
			UI.Panel(LobbyPanelId).DestroyLayout(RecipientFilter.Single(slot));
	}

	public void ForgetSlot(int slot) => _openLobby.Remove(slot);

	public void CloseAll()
	{
		foreach (int slot in _openLobby.ToArray())
			CloseForSlot(slot);
	}

	public void RefreshAll(LobbyState state, Func<int, bool> isAdmin, Func<int, bool> isHost)
	{
		foreach (int slot in _openLobby.ToList())
		{
			if (Players.IsConnected(slot))
				Show(slot, state, isAdmin(slot), isHost(slot));
			else
				ForgetSlot(slot);
		}
	}

	/// <param name="viewerIsHost">Whether the viewer may start and rearrange matches.</param>
	public static UINode BuildLobbyTree(LobbyState state, int viewerSlot, bool viewerIsAdmin = false, bool viewerIsHost = false)
	{
		var viewer = state.GetMember(viewerSlot);
		return UI.Container("scrim").Css(ScrimStyle)
			.Add(UI.Horizontal("modal").Css(ModalStyle)
				.Add(BuildSidebar(state, viewer, viewerIsAdmin), BuildMainPane(state, viewer, viewerSlot, viewerIsAdmin, viewerIsHost)));
	}

	private static UINode BuildSidebar(LobbyState state, LobbyMember? viewer, bool viewerIsAdmin)
	{
		var unassigned = state.GetUnassigned();
		var sidebar = UI.Vertical("sidebar").Css(SidebarStyle)
			.Add(
				UI.Label("title", "Custom Match").Css($"font-size: 28px; font-weight: bold; color: {Cream}"),
				UI.Label("subtitle", state.Settings.Title.ToUpperInvariant())
					.Css("font-size: 11px; letter-spacing: 2px; color: #D9B44A; margin-top: 2px; margin-bottom: 14px"),
				SettingRow($"Game Mode - {state.Settings.Name}", Cream),
				SettingRow($"Map - {state.Settings.Target.MapName}", Cream));

		if (viewerIsAdmin)
		{
			var target = state.Settings.Target;
			bool royale = state.Settings.BattleRoyale != null, freeForAll = state.Settings.FreeForAll != null;
			string harborLabel = state.IsHarborAvailable ? "Harbor 4v4" : "Harbor (N/A)";
			string harborAccent = state.IsHarborAvailable ? "#A6E3A1" : DimText;
			sidebar.Add(
				UI.Horizontal("adminTargetRow").Css("width: 100%; margin-bottom: 6px")
					.Add(
						CompactToggleButton("btnTargetBrawl", "Brawl", EvSelectTarget, "brawl", target == MatchTarget.Brawl, "#E8C55A", false),
						CompactToggleButton("btnTargetMidtown", "Midtown 6v6", EvSelectTarget, "midtown", target == MatchTarget.Midtown && !state.Settings.EveryoneAlone, "#8BA8F8", true),
						CompactToggleButton("btnTargetHarbor", harborLabel, EvSelectTarget, "harbor", target == MatchTarget.Harbor, harborAccent, true)),
				UI.Horizontal("adminSoloRow").Css("width: 100%; margin-bottom: 6px")
					.Add(
						CompactToggleButton("btnBattleRoyale", "Battle Royale", EvSelectTarget, "royale", royale, "#E8C55A", false),
						CompactToggleButton("btnFreeForAll", "Free For All", EvSelectTarget, "ffa", freeForAll, "#E8C55A", true)));
		}

		if (state.Settings.BattleRoyale != null)
			sidebar.Add(
				SettingRow("Tough Crates - Random item", "#E8C55A"),
				SettingRow("Victory - Last survivor", "#A6E3A1"));

		if (state.Settings.FreeForAll is { } rules)
			sidebar.Add(SettingRow($"Victory - {FreeForAllPolicy.Goal(rules)}{(viewerIsAdmin ? " (/ffa <number>)" : "")}", "#A6E3A1"));

		if (state.Settings.Target == MatchTarget.Harbor)
			sidebar.Add(HarborBalanceRow(state.Settings.HarborBalance != null, viewerIsAdmin));

		if (state.Settings.UsesDraft)
			sidebar.Add(
				VariantSettingRow("btnAmberVariant", LobbyTeam.Amber, "Amber", state.AmberVariant, viewerIsAdmin),
				VariantSettingRow("btnSapphireVariant", LobbyTeam.Sapphire, "Sapphire", state.SapphireVariant, viewerIsAdmin));

		if (viewerIsAdmin && state.Settings.UsesDraft)
		{
			UINode Preset(string id, string label, string preset, TeamItemVariant amber, TeamItemVariant sapphire, string accent, bool gap) =>
				CompactToggleButton(id, label, EvVariantPreset, preset,
					state.AmberVariant == amber && state.SapphireVariant == sapphire, accent, gap);
			sidebar.Add(
				UI.Horizontal("adminVariantPresets").Css("width: 100%; margin-bottom: 6px")
					.Add(
						Preset("btnPresetDefault", "C vs E", "default", TeamItemVariant.Corrupted, TeamItemVariant.Enhanced, "#E8C55A", false),
						Preset("btnPresetCorrupted", "Both Corrupted", "corrupted", TeamItemVariant.Corrupted, TeamItemVariant.Corrupted, "#E8C55A", true),
						Preset("btnPresetEnhanced", "Both Enhanced", "enhanced", TeamItemVariant.Enhanced, TeamItemVariant.Enhanced, "#8BA8F8", true)));
		}

		AddLootboxSettings(sidebar, state, viewerIsAdmin);
		sidebar.Add(RuleRow("cc", "CC protection (4s / 8s)", state.CcProtection, viewerIsAdmin));
		sidebar.Add(RuleRow("christmas", "Christmas Broker", state.ChristmasBroker, viewerIsAdmin));
		if (state.Settings.UsesDraft && (state.AmberVariant == TeamItemVariant.Vanilla ||
			state.SapphireVariant == TeamItemVariant.Vanilla))
			sidebar.Add(RuleRow("rare", "Vanilla: 5% corrupted", state.RareCorruption, viewerIsAdmin));

		sidebar.Add(
			SettingRow("Duplicate Heroes Enabled", "#A6E3A1"),
			SettingRow(state.Settings.EveryoneAlone ? "Teams - Everyone alone" : $"Team Size - {state.MaxTeamSize} vs {state.MaxTeamSize}", Cream),
			SettingRow("Ready - Pick a Hero", Muted),
			SectionBar("Unassigned"));

		var unassignedList = UI.Vertical("unassignedList").Css("width: 100%; min-height: 64px; margin-bottom: 8px");

		if (unassigned.Count == 0)
			unassignedList.Add(UI.Label("unassignedEmpty", "None")
				.Css($"width: 100%; text-align: center; font-size: 12px; color: {DimText}; margin-top: 12px"));
		for (int i = 0; i < unassigned.Count && i < 2 * state.MaxTeamSize; i++)
		{
			var m = unassigned[i];
			string heroSuffix = m.Hero.HasValue ? $" ({m.Hero.Value.ToDisplayName()})" : "";
			unassignedList.Add(UI.Label("ua" + i, m.Name + heroSuffix)
				.Css("width: 100%; padding: 4px 8px; margin-bottom: 3px; background-color: #1A1C1A; border-radius: 2px")
				.Css($"font-size: 12px; color: {Cream}"));
		}

		sidebar.Add(unassignedList);

		if (viewer != null && viewer.Team != LobbyTeam.Unassigned)
			sidebar.Add(PillAction("btnUnassign", "UNASSIGN SELF", EvUnassign)
				.Css("horizontal-align: left; margin: 2px 0px 0px 0px"));

		return sidebar;
	}

	private static UINode SettingRow(string label, string textColor) =>
		UI.Horizontal().Css(SettingRowStyle)
			.Add(
				UI.Label("", label).Css(SettingTextStyle).Css($"color: {textColor}"));

	private static void AddLootboxSettings(UINode sidebar, LobbyState state, bool viewerIsAdmin)
	{
		if (state.Settings.UsesDraft || state.Settings.BattleRoyale != null)
			return;
		if (state.Settings.Lootboxes is { } loot)
		{
			string poolLabel = $"Lootbox Pool - {LootboxCatalog.PoolLabel(loot.Pool)}";
			string layoutLabel = $"Lootbox Boxes - {LootboxCatalog.LayoutLabel(loot.Layout)}";
			if (viewerIsAdmin)
				sidebar.Add(
					SettingButton("btnLootboxPool", poolLabel, "#D9B44A", "CYCLE", EvCycleLootboxPool),
					SettingButton("btnLootboxLayout", layoutLabel, "#D9B44A", "CYCLE", EvCycleLootboxLayout),
					LootboxToggle("btnLootboxesDisable", "Lootboxes ON - Disable", EvDisableLootboxes, "#2C3029", "#3A3F38"));
			else
				sidebar.Add(SettingRow(poolLabel, "#D9B44A"), SettingRow(layoutLabel, "#D9B44A"));
		}
		else if (state.Settings.Target.Rules == MatchRules.Normal)
			sidebar.Add(viewerIsAdmin
				? LootboxToggle("btnLootboxesEnable", "Enable Lootboxes (Random / Tier only)", EvEnableLootboxes, "#1E2225", "#2B3034")
				: SettingRow("Lootboxes - Off", Muted));
	}

	private static UINode LootboxToggle(string id, string label, string clickEvent, string background, string hover) =>
		UI.Button(id, label, clickEvent).Css(SettingRowStyle)
			.Css($"background-color: {background}; border: 1px solid #EFE7D644").Hover($"background-color: {hover}")
			.Text("font-size: 12px; color: #D9B44A; vertical-align: center");

	private static UINode SettingButton(string id, string label, string color, string action, string clickEvent,
		string border = "1px solid #EFE7D644", params string[] args) =>
		UI.Button(id, "", clickEvent, args).Css(SettingRowStyle).Css($"flow-children: right; border: {border}")
			.Hover("background-color: #2B3034; border: 1px solid #EFE7D6AA").Press("background-color: #363C42")
			.Add(
				UI.Label("", label).Css(SettingTextStyle).Css($"color: {color}"),
				Spacer(),
				UI.Label("", action).Css($"vertical-align: center; font-size: 10px; letter-spacing: 1px; color: {Muted}"));

	private static string VariantColor(TeamItemVariant variant) => variant switch
	{
		TeamItemVariant.Corrupted => "#E8C55A",
		TeamItemVariant.Enhanced => "#8BA8F8",
		_ => Muted,
	};

	private static UINode RuleRow(string key, string name, bool enabled, bool editable)
	{
		string label = $"{name} - {(enabled ? "ON" : "OFF")}";
		return editable ? UI.Button("rule_" + key, label, EvRule, key)
			.Css(SettingRowStyle).Text($"color: {(enabled ? "#A6E3A1" : Cream)}; font-size: 13px").Hover("background-color: #343A40")
			: SettingRow(label, enabled ? "#A6E3A1" : Muted);
	}

	private static UINode HarborBalanceRow(bool enabled, bool editable)
	{
		string label = enabled ? "Harbor Balance - ON" : "Harbor Balance - OFF";
		string color = enabled ? "#A6E3A1" : Muted;
		if (!editable)
			return SettingRow(label, color);

		return SettingButton("btnHarborBalance", label, color, "TOGGLE", EvToggleHarborBalance,
			enabled ? "1px solid #A6E3A188" : "1px solid #EFE7D644");
	}

	private static UINode VariantSettingRow(string id, LobbyTeam team, string teamLabel, TeamItemVariant variant, bool editable)
	{
		string label = $"{teamLabel} - {variant} Items";
		string color = VariantColor(variant);
		if (!editable)
			return SettingRow(label, color);

		return SettingButton(id, label, color, "CYCLE", EvCycleVariant, args: ((int)team).ToString());
	}

	private static UINode CompactToggleButton(string id, string label, string clickEvent, string arg, bool active, string accent, bool leftGap)
	{
		var btn = UI.Button(id, label, clickEvent, arg).Css("width: fill-parent-flow(1.0); height: 26px; padding: 0px 4px")
			.Css($"background-color: {(active ? "#2C3029" : "#181B1D")}")
			.Css($"border: {(active ? $"1px solid {accent}" : "1px solid #FFFFFF22")}; border-radius: 2px")
			.Hover($"background-color: #2B3034; border: 1px solid {accent}")
			.Text($"font-size: 10px; font-weight: {(active ? "bold" : "normal")}; color: {(active ? accent : Muted)}")
			.Text("text-align: center; vertical-align: center");

		if (leftGap)
			btn.Css("margin-left: 4px");

		return btn;
	}

	private static UINode SectionBar(string title) =>
		UI.Container().Css(SectionHeaderBarStyle)
			.Add(UI.Label("", title).Css(SectionHeaderTextStyle));

	private static UINode BuildMainPane(LobbyState state, LobbyMember? viewer, int viewerSlot, bool viewerIsAdmin, bool viewerIsHost)
	{
		var controlsRow = UI.Horizontal("controlsRow").Css("horizontal-align: center; margin-top: 14px; margin-bottom: 6px");
		if (viewerIsHost)
			controlsRow.Add(
				PillAction("btnSwap", "Swap Teams", EvSwapTeams),
				PillAction("btnRandomize", "Randomize all Players", EvRandomizeTeams),
				PillAction("btnShuffle", "Shuffle within Team", EvShuffleWithin));

		if (viewer is { IsAssigned: true })
			controlsRow.Add(viewer.Hero is { } hero
				? PillAction("btnPickHeroBar", $"Hero: {hero.ToDisplayName()}", EvOpenPicker)
					.Css("background-color: #2B4A2EE0; border: 1px solid #7BD88F")
				: PillAction("btnPickHeroBar", "Select Hero", EvOpenPicker)
					.Css("background-color: #8F6E10E0; border: 1px solid #F2D06B"));

		return UI.Vertical("mainPane").Css(MainPaneStyle)
			.Add(
				UI.Horizontal("teamsRow").Css("width: 100%")
					.Add(
						BuildTeamColumn(state, LobbyTeam.Amber, "The Hidden King", AmberHeader, viewerSlot),
						UI.Label("vsLabel", "VS")
							.Css("width: 54px; vertical-align: center; text-align: center; font-size: 22px; font-weight: bold")
							.Css($"color: {Cream}"),
						BuildTeamColumn(state, LobbyTeam.Sapphire, "The Archmother", SapphireHeader, viewerSlot)),
				BuildMayhemSection(state, viewer, viewerIsAdmin),
				controlsRow,
				BuildSpectatorsSection(state.GetSpectators()),
				BuildFooter(state, viewerIsHost));
	}

	private static UINode BuildTeamColumn(LobbyState state, LobbyTeam team, string title, string headerBg, int viewerSlot)
	{
		string tag = state.Settings.UsesDraft ? Variants.TagName(state.GetTeamVariant(team))
			: team.ToString().ToUpperInvariant();
		var column = UI.Vertical("teamCol_" + (int)team).Css("width: 370px")
			.Add(UI.Horizontal()
				.Css($"width: 100%; height: 32px; background-color: {headerBg}; padding: 0px 12px; margin-bottom: 6px")
				.Add(
					UI.Label("", title).Css($"vertical-align: center; font-size: 14px; font-weight: bold; color: {Cream}"),
					Spacer(),
					UI.Label("", tag).Css("vertical-align: center; font-size: 10px; letter-spacing: 1px; color: #EFE7D6CC")));

		var slots = state.GetTeamSlots(team);
		for (int row = 0; row < slots.Length; row++)
		{
			var laneStrip = UI.Container().Css("width: 5px; height: 44px; vertical-align: center; margin-left: 6px")
				.Css($"background-color: {row switch { < 2 => LaneYellow, < 4 => LaneBlue, _ => "#BD86DB" }}");
			var slot = slots[row] is { } member
				? BuildFilledSlot(team, row, laneStrip, member, member.Slot == viewerSlot)
				: BuildEmptySlot(team, row, laneStrip);
			if (row > 0 && row % 2 == 0)
				slot.Css("margin-top: 10px");
			column.Add(slot);
		}
		return column;
	}

	private static UINode BuildEmptySlot(LobbyTeam team, int row, UINode laneStrip)
	{
		var (background, hover) = team == LobbyTeam.Amber
			? (AmberSlotEmpty, AmberSlotEmptyHover) : (SapphireSlotEmpty, SapphireSlotEmptyHover);
		return UI.Button($"slot_{(int)team}_{row}", "", EvJoinTeam, ((int)team).ToString(), row.ToString())
			.Css(SlotRowBase).Css($"flow-children: right; background-color: {background}")
			.Hover($"background-color: {hover}; border: 1px solid #EFE7D666").Press("background-color: #FFFFFF22")
			.Add(laneStrip, UI.Label("", "Empty").Css(EmptySlotLabelStyle));
	}

	private static UINode BuildFilledSlot(LobbyTeam team, int row, UINode laneStrip, LobbyMember member, bool isViewer)
	{
		string background = team == LobbyTeam.Amber
			? member.IsReady ? AmberSlotReady : AmberSlotPicking
			: member.IsReady ? SapphireSlotReady : SapphireSlotPicking;
		var (badge, badgeBg, badgeColor) = member.IsReady
			? ("READY", "#24542E", "#C8F7C5") : ("PICKING", "#00000044", "#D6D1C4AA");

		return UI.Horizontal($"occ_{(int)team}_{row}").Css(SlotRowBase)
			.Css($"background-color: {background}; border: 1px solid {(isViewer ? "#EFE7D6AA" : "#FFFFFF18")}")
			.Add(
				laneStrip,
				BuildSlotAvatar(member.Hero),
				UI.Vertical().Css("vertical-align: center; margin-left: 10px; width: fill-parent-flow(1.0)")
					.Add(
						UI.Label("", member.Name).Css($"font-size: 15px; font-weight: bold; color: {Cream}"),
						UI.Label("", member.Hero?.ToDisplayName() ?? "Select a hero to ready up")
							.Css($"font-size: 11px; color: {(member.Hero.HasValue ? "#FFF3CC" : "#D6D1C499")}")),
				isViewer
					? UI.Button("btnSelfPick", member.Hero.HasValue ? "Change Hero" : "Ready Up", EvOpenPicker)
						.Css(ReadyUpButtonStyle).Hover(ReadyUpButtonHover).Text(ReadyUpButtonText)
					: UI.Label("", badge)
						.Css($"vertical-align: center; margin-right: 10px; padding: 4px 9px; background-color: {badgeBg}")
						.Css($"border-radius: 2px; font-size: 10px; font-weight: bold; letter-spacing: 1px; color: {badgeColor}"));
	}

	private static UINode BuildSlotAvatar(Heroes? hero)
	{
		const string label = "width: 100%; vertical-align: center; text-align: center; ";
		return UI.Container().Css(AvatarBoxStyle).Add(
			hero is not { } picked ? UI.Label("", "?").Css(label + $"font-size: 18px; color: {DimText}")
			: LobbyHeroes.GetEntry(picked)?.PortraitSrc is { Length: > 0 } portrait
				? UI.Image("", portrait).Css("width: 100%; height: 100%")
			: UI.Label("", HeroMonogram(picked.ToDisplayName())).Css(label + $"font-size: 14px; font-weight: bold; color: {Cream}"));
	}

	private static UINode BuildMayhemSection(LobbyState state, LobbyMember? viewer, bool viewerIsAdmin)
	{
		var settings = state.Settings.Mayhem;
		var section = UI.Vertical("mayhemSection").Css("width: 100%; margin-top: 8px")
			.Add(SectionBar(settings == null ? "Total Mayhem - OFF" : "Total Mayhem - ON"));

		if (settings == null)
			return section.Add(!viewerIsAdmin ? MayhemReadRow("off", "Base rules (disabled)", Muted)
				: UI.Horizontal("mayhemToggleRow").Css("width: 100%; margin-bottom: 4px")
					.Add(
						UI.Label("mayhemOffNote", "Base rules restored. Enable to reveal host controls.")
							.Css($"vertical-align: center; font-size: 12px; color: {Muted}"),
						Spacer(),
						MayhemButton("btnMayhemToggle", "Enable", EvMayhemToggle)));

		string target = viewerIsAdmin ? viewer?.MayhemTarget ?? "all" : "all";
		settings = viewerIsAdmin ? state.TargetSettings(target)
			: state.ResolveMayhem(viewer?.Team ?? LobbyTeam.Unassigned, viewer);
		foreach (var control in MayhemPolicy.Controls)
		{
			double value = MayhemPolicy.GetValue(settings, control.Key);
			section.Add(viewerIsAdmin ? MayhemAdminRow(control, value, state.HasOverride(target, control.Key))
				: MayhemReadRow(control.Key, $"{control.Label}: {MayhemPolicy.FormatValue(control.Key, value)}", Cream));
		}

		if (viewerIsAdmin)
			section.Add(UI.Horizontal("mayhemActions").Css("width: 100%; margin-top: 2px")
				.Add(
					MayhemButton("btnMayhemTarget", $"Edit: {state.TargetLabel(target)}  ›", EvMayhemTarget),
					Spacer(),
					MayhemButton("btnMayhemReset", target == "all" ? "Reset to defaults" : "Inherit all", EvMayhemReset),
					MayhemButton("btnMayhemToggle", "Turn Off All", EvMayhemToggle)));
		return section;
	}

	private static UINode MayhemReadRow(string id, string text, string color) =>
		UI.Horizontal("mayhemRow_" + id)
			.Css("width: 100%; height: 26px; margin-bottom: 4px; padding: 0px 10px; background-color: #1A1D1F")
			.Css("border: 1px solid #FFFFFF12; border-radius: 2px")
			.Add(UI.Label("mayhemValue_" + id, text).Css($"vertical-align: center; font-size: 12px; color: {color}"));

	private static UINode MayhemAdminRow(MayhemControlInfo control, double value, bool overridden) =>
		UI.Horizontal("mayhemRow_" + control.Key).Css(SettingRowStyle).Css("height: 30px; margin-bottom: 4px")
			.Add(
				UI.Label("mayhemLabel_" + control.Key, control.Label + (overridden ? " • override" : ""))
					.Css(SettingTextStyle).Css("font-size: 12px"),
				Spacer(),
				MayhemStep("btnMayhemMinus_", "-", control.Key, "-1"),
				(overridden ? UI.Button("inherit_" + control.Key, "Inherit", EvMayhemAdjust, control.Key, "0")
					.Text("color: #A6E3A1; font-size: 12px").Hover("background-color: #343A40") : UI.Container()),
				UI.Label("mayhemValue_" + control.Key, MayhemPolicy.FormatValue(control.Key, value))
					.Css("width: 132px; vertical-align: center; text-align: right; margin: 0px 4px; font-size: 12px")
					.Css($"color: {Cream}"),
				MayhemStep("btnMayhemPlus_", "+", control.Key, "1"));

	private static UINode MayhemStep(string id, string label, string key, string step) =>
		UI.Button(id + key, label, EvMayhemAdjust, key, step)
			.Css("width: 24px; height: 22px; padding: 0px; background-color: #24282B; border: 1px solid #FFFFFF33")
			.Css("border-radius: 2px").Hover("background-color: #343A40; border: 1px solid #EFE7D688")
			.Press("background-color: #454C54")
			.Text($"font-size: 14px; font-weight: bold; color: {Cream}; text-align: center; vertical-align: center");

	private static UINode MayhemButton(string id, string label, string clickEvent) =>
		UI.Button(id, label, clickEvent)
			.Css("padding: 5px 12px; background-color: #151715E0; border: 1px solid #FFFFFF55; border-radius: 14px")
			.Hover("background-color: #FFFFFF22; border: 1px solid #FFFFFFAA").Press("background-color: #FFFFFF3A")
			.Text($"font-size: 11px; color: {Cream}; text-align: center; vertical-align: center");

	private static UINode BuildSpectatorsSection(IReadOnlyList<LobbyMember> spectators)
	{
		var row = UI.Horizontal("specRow").Css("width: 100%");
		for (int i = 0; i < LobbyState.DisplaySpectatorSlots; i++)
		{
			bool occupied = i < spectators.Count;
			// The last box lists everyone who has no box of their own.
			var names = spectators.Skip(i).Take(i == LobbyState.DisplaySpectatorSlots - 1 ? spectators.Count : 1);
			row.Add(UI.Button("spec_" + i, occupied ? string.Join(", ", names.Select(s => s.Name)) : "Empty", EvSpectate)
				.Css($"width: fill-parent-flow(1.0); height: 44px; margin: {(i == 0 ? "0px 5px 0px 0px" : "0px 0px 0px 5px")}")
				.Css($"padding: 0px 14px; background-color: {(occupied ? "#33363A" : "#242628")}; border: 1px solid #FFFFFF14")
				.Css("border-radius: 2px").Hover("background-color: #3B3F45; border: 1px solid #EFE7D655")
				.Text($"vertical-align: center; font-size: 14px; color: {(occupied ? Cream : "#A09D94AA")}"));
		}
		return UI.Vertical("specSection").Css("width: 100%").Add(SectionBar("Spectators"), row);
	}

	private static UINode BuildFooter(LobbyState state, bool viewerIsHost)
	{
		bool canStart = state.CanStartMatch(out string status);
		string statusColor = canStart ? "#A6E3A1" : Cream;
		UIButton Primary(string id, string label, string clickEvent, string background, string border, string color) =>
			UI.Button(id, label, clickEvent)
				.Css($"padding: 10px 28px; border-radius: 3px; background-color: {background}; border: 1px solid {border}")
				.Text($"font-size: 14px; font-weight: bold; letter-spacing: 1px; color: {color}");
		UINode primary;
		if (state.NeedsReload)
		{
			status = $"Map/rules changed — click Reload Map to load {state.Settings.Title} on {state.Settings.Target.MapName}.";
			statusColor = "#88BDFF";
			primary = Primary("btnReloadMap", "RELOAD MAP", EvReloadMap, "#2E5B9A", "#88BDFF", Cream)
				.Hover("background-color: #3B70BA").Press("background-color: #4B84D4");
		}
		else
			primary = canStart
				? Primary("btnStartMatch", "START MATCH", EvStartMatch, "#B88E1A", "#FFE28A", "#100F0C")
					.Hover("background-color: #D9AC26").Press("background-color: #F2C94C")
				: Primary("btnStartMatch", "START MATCH", EvStartMatch, "#2A2B29", "#FFFFFF22", "#807E77");

		if (!viewerIsHost)
			primary = UI.Label("hostText", "Waiting for the lobby host")
				.Css($"vertical-align: center; font-size: 14px; color: {Muted}");

		return UI.Horizontal("footer").Css("width: 100%; margin-top: 18px")
			.Add(
				UI.Button("btnHideUi", "HIDE UI (/lobby)", EvHideUi)
					.Css("padding: 8px 14px; background-color: #141614; border: 1px solid #FFFFFF2A; border-radius: 3px")
					.Hover("background-color: #262926").Text($"font-size: 11px; letter-spacing: 1px; color: {Muted}"),
				UI.Label("sourceText", "Source code: /source")
					.Css($"vertical-align: center; margin-left: 12px; font-size: 11px; color: {DimText}"),
				Spacer(),
				UI.Label("statusText", status)
					.Css($"vertical-align: center; margin-right: 18px; font-size: 14px; color: {statusColor}"),
				primary);
	}

	private static UIButton PillAction(string id, string label, string clickEvent) =>
		UI.Button(id, label, clickEvent).Css(PillButtonStyle).Hover(PillButtonHover).Press(PillButtonPress)
			.Text(PillButtonText);

	private static UINode Spacer() =>
		UI.Container().Css("width: fill-parent-flow(1.0)");

	private static string HeroMonogram(string displayName)
	{
		var parts = displayName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		return (parts.Length >= 2 ? $"{parts[0][0]}{parts[1][0]}" : displayName[..Math.Min(2, displayName.Length)]).ToUpperInvariant();
	}
}

/// <summary>Panorama styles written as CSS declarations: <c>"width: 100%; color: #FFF"</c>.</summary>
internal static class CssExtensions
{
	public static T Css<T>(this T node, string css) where T : UINode => node.WithStyles(Parse(css));
	public static T Hover<T>(this T node, string css) where T : UINode => node.WithHoverStyles(Parse(css));
	public static T Press<T>(this T node, string css) where T : UINode => node.WithPressStyles(Parse(css));
	public static UIButton Text(this UIButton button, string css) => button.WithTextStyles(Parse(css));

	private static (string, string)[] Parse(string css) => [.. css.Split(';').Select(declaration =>
		declaration.Split(':', 2, StringSplitOptions.TrimEntries)).Select(pair => (pair[0], pair[1]))];
}
