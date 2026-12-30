using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;
using Glutenic.Content;

public static class LootboxTests
{
	public static void RunAll()
	{
		TestItemData();
		TestMissingItemData();
		LootboxCatalog.Use(Synthetic);
		TestCatalogAndPools();
		TestTransactions();
		TestRerolls();
		TestLobbyConfiguration();
		TestShopLifecycle();
		TestNewOwner();
		TestPanoramaUiTrees();
		TestGameFiles();
		Console.WriteLine("Passed all Lootbox catalog, transaction, lobby and UI tests.");
	}

	/// <summary>Made-up items: two for every tier and type, and the special cases.</summary>
	internal static readonly LootItem[] Synthetic =
	[
		.. from tier in Enumerable.Range(1, 5)
		   from type in Enum.GetValues<LootItemType>()
		   from n in new[] { 1, 2 }
		   select Item($"upgrade_test_{type}_{tier}_{n}".ToLowerInvariant(), tier, type) with { RequiresStreetBrawl = tier == 5 },
		Item("upgrade_test_never_drafted", 1, LootItemType.Spirit) with { ExcludedFromStreetBrawlDraft = true },
		Item("upgrade_test_charged", 1, LootItemType.Spirit) with { RequiresChargedAbility = true },
		Item("upgrade_test_some_heroes", 4, LootItemType.Weapon) with { DisabledHeroes = [Heroes.Necro, Heroes.Deadpack] },
	];

	private static LootItem Item(string name, int tier, LootItemType type) =>
		new(name, "Test " + name[13..], "Made up for tests.", "+1% Test", "file://{images}/test_psd.vtex", tier, type, false, false, false, []);

	/// <summary>The generator, with made-up data in Valve's format.</summary>
	private static void TestItemData()
	{
		string Entry(string tier, string type, string upgrades, string extra = "") => $$"""
			{"m_eAbilityType":"EAbilityType_Item","m_iItemTier":"EModTier_{{tier}}","m_eItemSlotType":"EItemSlotType_{{type}}",
			"m_strShopIconLarge":"file://{images}/items/a.psd","m_vecAbilityUpgrades":[{"m_vecPropertyUpgrades":[{{upgrades}}]}]{{extra}}}
			""";
		string Bonus(string name, string value) => $$"""{"m_strPropertyName":"{{name}}","m_strBonus":{{value}}}""";
		Kv3Root("scripts/abilities.vdata_c", $$"""
			{"upgrade_a":{{Entry("2", "WeaponMod", string.Join(",", Bonus("TestDamage", "\"30\""), Bonus("TestSlow", "8"), Bonus("TestRange", "\"-2m\""), Bonus("NoLabelHere", "1.5"), Bonus("TestSlow", "8")),
				""","m_vecDisabledOnHeroes":["hero_necro","hero_unknown"],"m_mapAbilityProperties":{"TestLimit":{"m_strValue":"50"}}""")}},
			"upgrade_b_c":{{Entry("5", "Tech", Bonus("TestDamage", "\"3\""), ",\"m_eAbilityRequirements\":\"ERequirementStreetBrawl\"")}},
			"upgrade_charged":{{Entry("1", "Armor", "", ",\"m_eAbilityRequirements\":\"ERequirementChargedAbility\"")}},
			"upgrade_off":{{Entry("1", "Armor", "", ",\"m_bDisabled\":\"true\"")}},
			"upgrade_not_pickable":{{Entry("1", "Armor", "", ",\"_not_pickable\":true")}},
			"upgrade_seasonal":{{Entry("1", "Armor", "", ",\"m_eChristmasBrokerTier\":\"x\"")}}}
			""", out var abilities);
		Kv3Root("scripts/heroes.vdata_c", """{"hero_base":{"m_mapItemDraftBucketing":{"upgrade_charged":{"m_flWeight":0}}}}""", out var heroes);
		var text = LootboxItems.ParseText(["""
			"lang" { "Tokens" {
				// "upgrade_b_c" "Comment"
				"upgrade_a"		"First \"A\""
				"UPGRADE_A_desc"	"Below {s:testlimit}% <span class=\"x\">health</span>,<br>deal {g:citadel_inline_attribute:'Fire'}. Press {g:citadel_binding:'Reload'}."
				"InlineAttribute_Fire"	"fire damage"  // note
				"TestDamage_label"	"Damage"
				"TestDamage_postfix"	"%"
				"TestSlow_prefix"	"-"
				"TestSlow_label"	"Speed"
				"TestRange_label"	"Range"
				"TestRange_postfix"	"m"
			"""]);
		var items = LootboxItems.Build(abilities, heroes, text);
		Assert(items.Select(i => i.Name).SequenceEqual(["upgrade_charged", "upgrade_a", "upgrade_b_c"]), "Only usable items, sorted by tier");
		Assert(items[1] is { DisplayName: "First \"A\"", Tier: 2, Type: LootItemType.Weapon, IconSrc: "file://{images}/items/a_psd.vtex",
			RequiresStreetBrawl: false, RequiresChargedAbility: false, ExcludedFromStreetBrawlDraft: false, DisabledHeroes: [Heroes.Necro] }, "Item fields");
		Assert(items[1].Effects == "+30% Damage; -8 Speed; -2m Range; +1.5 No Label Here", $"Effects: {items[1].Effects}");
		Assert(items[1].Description == "Below 50% health, deal fire damage. Press Reload.", $"Description: {items[1].Description}");
		Assert(items[2] is { DisplayName: "b c", RequiresStreetBrawl: true, Description: "+3% Damage", Type: LootItemType.Spirit }, "Item without text");
		Assert(items[0] is { RequiresChargedAbility: true, ExcludedFromStreetBrawlDraft: true, Type: LootItemType.Vitality }, "Item requirements");
	}

	private static void Kv3Root(string file, string json, out KvNode root) =>
		root = new ContentBuilder(new GameFiles(1, _ => ContentTests.Compile(file, json))).Data(file).Root;

	private static void TestMissingItemData()
	{
		LootboxCatalog.Use([]);
		Assert(!Lobby().TryEnableLootboxes(LootPool.Random, BoxLayout.Tier, out string message) && message.Contains("not available"),
			"No Lootboxes without item data");
	}

	/// <summary>The same checks with the real game, on machines that have it. CI does not.</summary>
	private static void TestGameFiles()
	{
		string citadel = Path.Combine(ContentTests.FindRoot(), ".local/game/game/citadel");
		if (!Directory.Exists(citadel))
		{
			Console.WriteLine("Skipped the Lootbox items of the real game: it is not installed.");
			return;
		}
		LootboxCatalog.Use(LootboxItems.Read(citadel));
		var items = LootboxCatalog.Items;
		Assert(items.Count > 100 && items.All(i => i.DisplayName.Length > 0 && !i.DisplayName.Contains("upgrade")
			&& i.Effects.Length > 0 && i.IconSrc.StartsWith("file://{images}/") && i.IconSrc.EndsWith("_psd.vtex")), "Every item has a name, effects and an icon");
		Assert(items.All(i => (i.Description + i.Effects + i.DisplayName).IndexOfAny(['<', '{', '\\']) < 0), "Plain text");
		Assert(items.Where(i => i.Tier == 5).All(i => i.RequiresStreetBrawl)
			&& items.Any(i => i.RequiresChargedAbility) && items.Any(i => i.ExcludedFromStreetBrawlDraft) && items.Any(i => i.DisabledHeroes.Length > 0),
			"Item requirements");
		TestBoxes();
		TestShopFrames();
	}

	private static void TestNewOwner()
	{
		var ledger = new LootboxLedger();
		ledger.Get(1).AcceptedBoxPrices["upgrade_a"] = 800;
		ledger.Move(1, 2);
		ledger.Move(3, 2);
		Assert(ledger.ResaleRefund(2, "upgrade_a") == 400 && ledger.ResaleRefund(1, "upgrade_a") == 0, "Items follow the hero to its new player");
	}

	private static void TestShopLifecycle()
	{
		var options = new ServerOptions(MatchTarget.Midtown, true, true);
		var lobby = new LobbyState(new MatchSettings(MatchTarget.Midtown));
		var runtime = new MatchRuntime(lobby, options);
		Assert(lobby.TryEnableLootboxes(LootPool.StreetBrawl, BoxLayout.TypeAndTier, out _), "enable after map load");
		lobby.WarmupRunning = true;
		runtime.OnGameStateChanged(EGameState.GameInProgress);
		Assert(runtime.Shop == null, "the warmup keeps the normal shop");
		lobby.WarmupRunning = false;
		runtime.OnGameStateChanged(EGameState.GameInProgress);
		var shop = runtime.Shop;
		Assert(shop?.Settings == lobby.Settings.Lootboxes, "shop uses final lobby settings");
		runtime.OnGameStateChanged(EGameState.GameInProgress);
		Assert(ReferenceEquals(shop, runtime.Shop), "duplicate start retains ledger");
		runtime.Dispose();

		var next = new MatchRuntime(lobby, options);
		Assert(lobby.TryDisableLootboxes(out _), "disable after map load");
		next.OnGameStateChanged(EGameState.GameInProgress);
		Assert(next.Shop == null, "normal match keeps native shop");
	}

	private static void Assert(bool condition, string message)
	{
		if (!condition)
			throw new Exception("LootboxTest failed: " + message);
	}

	/// <summary>One player's ledger, souls and inventory. Every action checks that failures change nothing.</summary>
	private sealed class Session(LootboxSettings settings, int souls = 20000)
	{
		private const ulong Id = 1000;
		public readonly LootboxLedger Ledger = new(settings);
		public readonly List<string> Owned = [];
		public int Souls = souls;
		public bool AllowSpend = true, AllowGrant = true;
		public int Slots = 9;
		private readonly Random _rng = new(1);

		public PendingOffer Offer => Ledger.Offer(Id);
		public int Refund(string item) => Ledger.ResaleRefund(Id, item);

		private bool Adjust(int delta)
		{
			if (!AllowSpend) return false;
			Souls += delta;
			return true;
		}

		private bool Grant(string item)
		{
			if (AllowGrant) Owned.Add(item);
			return AllowGrant;
		}

		public LootboxActionResult Buy(int tier, LootItemType? type = null) =>
			Ledger.TryBuy(Id, new LootBox(tier, type), Heroes.Haze, Owned, Souls, Adjust, Slots, _rng);
		public LootboxActionResult Reroll() => Ledger.TryReroll(Id, Heroes.Haze, Owned, Souls, Adjust, Slots, _rng);
		public LootboxActionResult Take() => Ledger.TryTake(Id, Owned, Grant, Slots);
		public LootboxActionResult Decline() => Ledger.TryDecline(Id, Adjust);
		public LootboxActionResult Sell(string item) => Ledger.TrySell(Id, item, Owned, Owned.Remove, Adjust);
		public LootboxActionResult NativeSale(string item) => Ledger.RefundNativeSale(Id, item, Adjust);

		public void Rejects(Func<LootboxActionResult> action, string reason)
		{
			var before = (Souls, Offer, Owned.Count, Ledger.AcceptedItems(Id).Count);
			var result = action();
			Assert(!result.Ok && result.Message.Contains(reason), $"Expected '{reason}', got '{result.Message}'");
			Assert(before == (Souls, Offer, Owned.Count, Ledger.AcceptedItems(Id).Count), $"'{reason}' must change nothing");
		}
	}

	private static readonly LootboxSettings RandomTier = new(LootPool.Random, BoxLayout.Tier);
	private static readonly LootboxSettings BrawlTyped = new(LootPool.StreetBrawl, BoxLayout.TypeAndTier);

	private static void TestCatalogAndPools()
	{
		foreach (var (name, pool, hero, eligible) in new[]
		{
			("upgrade_test_spirit_5_1", LootPool.StreetBrawl, Heroes.Haze, true),
			("upgrade_test_spirit_5_1", LootPool.Random, Heroes.Haze, false),
			("upgrade_test_never_drafted", LootPool.Random, Heroes.Haze, true),
			("upgrade_test_never_drafted", LootPool.StreetBrawl, Heroes.Haze, false),
			("upgrade_test_charged", LootPool.Random, Heroes.Wraith, true),
			("upgrade_test_charged", LootPool.Random, Heroes.Haze, false),
			("upgrade_test_charged", LootPool.StreetBrawl, Heroes.Haze, false),
			("upgrade_test_some_heroes", LootPool.Random, Heroes.Haze, true),
			("upgrade_test_some_heroes", LootPool.Random, Heroes.Necro, false),
			("upgrade_test_some_heroes", LootPool.StreetBrawl, Heroes.Deadpack, false),
		})
		{
			var item = LootboxCatalog.FindItem(name)!;
			Assert(LootboxCatalog.IsEligible(item, pool, item.Tier, item.Type, hero, []) == eligible,
				$"{name} for {hero} in {pool}: {eligible}");
		}
		TestBoxes();
	}

	private static void TestBoxes()
	{
		foreach (var pool in Enum.GetValues<LootPool>())
		foreach (var layout in Enum.GetValues<BoxLayout>())
		{
			var settings = new LootboxSettings(pool, layout);
			var boxes = LootboxCatalog.EvaluateBoxes(settings, Heroes.Haze, []);
			Assert(boxes.Count == (layout == BoxLayout.Tier ? 5 : 15), $"{pool}/{layout} box count");
			foreach (var option in boxes)
			{
				// Tier 5 exists only in Street Brawl. The Random pool must not widen it to other items.
				Assert(option.Enabled == (pool == LootPool.StreetBrawl || option.Box.Tier < 5), $"{pool}/{layout} {option.Box} availability");
				Assert(option.Enabled || option.DisabledReason!.Contains("No eligible shop items"), "Disabled boxes carry a reason");
				Assert(LootboxCatalog.EligibleItems(settings, option.Box, Heroes.Haze, []).All(i =>
					i.Tier == option.Box.Tier && (option.Box.Type ?? i.Type) == i.Type), "Box contents match its tier and type");
			}
		}

		var box = new LootBox(1, LootItemType.Weapon);
		var typed = RandomTier with { Layout = BoxLayout.TypeAndTier };
		var owned = LootboxCatalog.EligibleItems(typed, box, Heroes.Haze, []).Select(i => i.Name).ToList();
		foreach (var (slots, reason) in new[] { (owned.Count + 1, "already owned"), (owned.Count, "Inventory full") })
			Assert(LootboxCatalog.EvaluateBox(typed, box, Heroes.Haze, owned, slots) is { Enabled: false } option
				&& option.DisabledReason!.Contains(reason), $"Box disabled: {reason}");
	}

	private static void TestTransactions()
	{
		var shop = new Session(RandomTier);
		shop.Rejects(() => shop.Buy(5), "No eligible shop items");
		Assert(shop.Buy(1).Ok && shop.Souls == 19200 && shop.Owned.Count == 0, "Buying charges the box and grants nothing yet");
		shop.Rejects(() => shop.Buy(1), "pending offer");
		string item = shop.Offer.Item.Name;

		shop.AllowGrant = false;
		shop.Rejects(shop.Take, "Could not equip");
		shop.AllowGrant = true;
		shop.Owned.Add(item);
		shop.Rejects(shop.Take, "already own");
		shop.Owned[0] = "unrelated_item";
		shop.Slots = 1;
		shop.Rejects(shop.Take, "Inventory full");
		shop.Slots = 9;
		Assert(shop.Take().Ok && shop.Owned.Contains(item) && shop.Offer == null && shop.Souls == 19200, "Take equips without a refund");
		shop.Rejects(shop.Take, "no pending");

		Assert(shop.Refund(item) == 400 && shop.Sell(item).Ok && shop.Souls == 19600 && !shop.Owned.Contains(item),
			"Resale pays half the box price, never the undo price");
		Assert(shop.Refund(item) == 0, "A sold item loses its resale price");
		shop.Rejects(() => shop.Sell(item), "do not own");
		shop.Rejects(() => shop.Sell("unrelated_item"), "Only accepted lootbox items");

		Assert(shop.Buy(2).Ok && shop.Decline().Ok && shop.Souls == 18800 && shop.Offer == null, "Decline refunds half");
		shop.Rejects(shop.Decline, "no pending");

		// The engine already removed a natively sold item, so only the refund is left. It is paid once.
		Assert(shop.Buy(1).Ok && shop.Take().Ok, "Buy an item for a native sale");
		item = shop.Owned[^1];
		Assert(shop.NativeSale(item).Ok && shop.Souls == 18400, "Native sale refunds half");
		shop.Rejects(() => shop.NativeSale(item), "not a tracked");
	}

	private static void TestRerolls()
	{
		var poor = new Session(RandomTier, souls: 1000);
		Assert(poor.Buy(1).Ok, "Buy with the last souls");
		poor.Rejects(poor.Reroll, "costs 400");

		// The odd Tier 5 price rounds the reroll fee and the refund the same way.
		var shop = new Session(BrawlTyped);
		Assert(shop.Buy(5, LootItemType.Weapon).Ok && shop.Souls == 10001, "Tier 5 price");
		string first = shop.Offer.Item.Name;
		shop.AllowSpend = false;
		shop.Rejects(shop.Reroll, "Could not deduct");
		shop.AllowSpend = true;
		Assert(shop.Reroll().Ok && shop.Souls == 5002 && shop.Offer is { RerollUsed: true, TotalSpent: 14998, Item.Type: LootItemType.Weapon }
			&& shop.Offer.FirstItem == first && shop.Offer.Item.Name != first, "Reroll replaces the item for half the price");
		shop.Rejects(shop.Reroll, "already used");
		var decline = shop.Decline();
		Assert(decline.Ok && decline.Message.Contains("non-refundable") && shop.Souls == 10001,
			"The reroll fee is not refunded");

		var single = new Session(BrawlTyped);
		var pool = LootboxCatalog.EligibleItems(BrawlTyped, new LootBox(5, LootItemType.Weapon), Heroes.Haze, []);
		single.Owned.AddRange(pool.Skip(1).Select(i => i.Name));
		Assert(single.Buy(5, LootItemType.Weapon).Ok && single.Offer.Item.Name == pool[0].Name, "Only the unowned item is offered");
		single.Rejects(single.Reroll, "No eligible alternative");
	}

	private static LobbyState Lobby(LootboxSettings loot = null)
	{
		var state = new LobbyState(new MatchSettings(MatchTarget.Midtown, loot));
		state.AddOrUpdateMember(0, 7, "Admin", false, 0);
		state.AddOrUpdateMember(1, 8, "Guest", false, 0);
		return state;
	}

	private static void TestLobbyConfiguration()
	{
		var state = Lobby();
		void Saved(bool ok, LootPool pool, BoxLayout layout) =>
			Assert(ok && state.Settings.Lootboxes == new LootboxSettings(pool, layout), $"Settings are {pool}/{layout}");
		Saved(state.TryEnableLootboxes(LootPool.StreetBrawl, BoxLayout.TypeAndTier, out string message), LootPool.StreetBrawl, BoxLayout.TypeAndTier);
		Assert(state.Settings is { Name: "Lootboxes", Title: "Lootboxes 6v6" }
			&& message.Contains("Street Brawl") && message.Contains("Type and tier"), "Names and enable message");
		Saved(state.TrySetLootboxPool(LootPool.Random, out _), LootPool.Random, BoxLayout.TypeAndTier);
		Saved(state.TrySetLootboxLayout(BoxLayout.Tier, out _), LootPool.Random, BoxLayout.Tier);
		Saved(state.CycleLootboxPool(out _), LootPool.StreetBrawl, BoxLayout.Tier);
		Saved(state.CycleLootboxLayout(out _), LootPool.StreetBrawl, BoxLayout.TypeAndTier);
		Assert(state.TryDisableLootboxes(out _) && state.Settings.Lootboxes == null && !state.TryDisableLootboxes(out _), "Disable once");

		var brawl = new LobbyState();
		Assert(!brawl.TryConfigure(new MatchSettings(MatchTarget.Brawl, new()), out _), "Reject Brawl with Lootboxes");
		Assert(brawl.TryEnableLootboxes(LootPool.Random, BoxLayout.Tier, out _)
			&& brawl.Settings is { Target: var target, Lootboxes: not null } && target == MatchTarget.Midtown,
			"Enabling Lootboxes switches a Brawl lobby to Normal Midtown");

		var ready = Lobby(RandomTier);
		ready.TryJoinTeam(0, LobbyTeam.Amber, 0, out _);
		ready.TrySelectHero(0, Heroes.Haze, out _);
		Assert(ready.CanStartMatch(out string status), $"Lootboxes match can start ({status})");
		ready.TryTransition(LobbyEvent.BeginStarting, out _);
		Assert(!ready.TryEnableLootboxes(LootPool.StreetBrawl, BoxLayout.Tier, out string locked) && locked.Contains("locked")
			&& !ready.TrySetLootboxPool(LootPool.StreetBrawl, out _)
			&& !ready.TrySetLootboxLayout(BoxLayout.TypeAndTier, out _)
			&& !ready.TryDisableLootboxes(out _) && ready.Settings.Lootboxes == RandomTier, "Start Match locks every setting");
	}

	private static void TestPanoramaUiTrees()
	{
		foreach (var (state, buttons, texts) in new[]
		{
			(Lobby(BrawlTyped), new[] { "btnLootboxPool", "btnLootboxLayout", "btnLootboxesDisable" },
				new[] { "Lootbox Pool - Street Brawl", "Lootbox Boxes - Type and tier" }),
			(Lobby(), ["btnLootboxesEnable"], ["Lootboxes - Off"]),
		})
		foreach (bool admin in new[] { true, false })
		{
			var tree = LobbyUi.BuildLobbyTree(state, admin ? 0 : 1, admin);
			Assert(buttons.All(id => UiTree.HasButton(tree, id) == admin), "Only admins get Lootbox controls");
			Assert(admin && buttons.Length == 1 || texts.All(text => UiTree.HasText(tree, text)), "Everyone sees the settings");
			UiTree.CheckWireBudget(tree, $"lobby {texts[0]} admin={admin}");
		}
		var brawlTree = LobbyUi.BuildLobbyTree(new LobbyState(), 0, viewerIsAdmin: true);
		Assert(!UiTree.HasButton(brawlTree, "btnLootboxesEnable") && !UiTree.HasText(brawlTree, "Lootbox Pool"),
			"Brawl lobby does not show Lootboxes controls");

		// The shop receives only data; no layout or cursor claim.
		var item = LootboxCatalog.FindItem("upgrade_test_vitality_1_1")!;
		var boxes = LootboxCatalog.EvaluateBoxes(RandomTier, Heroes.Haze, []);
		var offer = new PendingOffer(new LootBox(1, null), item, 800, RerollUsed: false, FirstItem: null);
		var view = new LootboxShopView(RandomTier, Heroes.Haze, 1500, 0, 9, boxes, offer,
			CanReroll: true, RerollBlockedReason: null,
			Accepted: [new LootboxResaleView(item.Name, item.DisplayName, 800, 400)], StatusMessage: "Offer ready.");
		var data = JsonSerializer.Deserialize<JsonElement>(LootboxUi.Encode(view));
		var reveal = data.GetProperty("offer");
		Assert(reveal.GetProperty("name").GetString() == item.DisplayName
			&& reveal.GetProperty("slots").ValueKind == JsonValueKind.Null
			&& reveal.GetProperty("spent").GetInt32() == 800 && reveal.GetProperty("net").GetInt32() == 400
			&& reveal.GetProperty("refund").GetInt32() == 400 && reveal.GetProperty("reroll").GetInt32() == 400
			&& data.GetProperty("items")[0].GetProperty("refund").GetInt32() == 400,
			"Ordinary take and exact resale and offer costs");

		var tier2Item = LootboxCatalog.FindItem("upgrade_test_weapon_2_1")!;
		var rerolled = new PendingOffer(new LootBox(2, null), tier2Item, 1600, RerollUsed: true, FirstItem: item.Name);
		var rerolledView = view with { Offer = rerolled, CanReroll = false };
		var reroll = JsonSerializer.Deserialize<JsonElement>(LootboxUi.Encode(rerolledView)).GetProperty("offer");
		Assert(reroll.GetProperty("used").GetBoolean() && !reroll.GetProperty("canReroll").GetBoolean()
			&& reroll.GetProperty("spent").GetInt32() == 2400 && reroll.GetProperty("net").GetInt32() == 1600,
			"Rerolled reveal exact costs and disabled reroll");

		TestShopFrames();

		Assert(LootboxShop.IsBlockedPurchaseCommand("buyitem") && !LootboxShop.IsBlockedPurchaseCommand("sellitem"),
			"Block native purchases but not sales");
	}

	private static void TestShopFrames()
	{
		var item = LootboxCatalog.Items.First();
		var offer = new PendingOffer(new LootBox(1, null), item, 800, RerollUsed: false, FirstItem: null);
		var inventory = LootboxCatalog.Items.OrderByDescending(i => i.Name.Length + i.DisplayName.Length)
			.Take(12).Select(i => new LootboxResaleView(i.Name, i.DisplayName, 9999, 4999)).ToArray();
		var bigView = new LootboxShopView(BrawlTyped, Heroes.Haze, 10000, 0, 9,
			LootboxCatalog.EvaluateBoxes(BrawlTyped, Heroes.Haze, []), null, false, null, inventory, new string('s', 200));
		var shop = JsonSerializer.Deserialize<JsonElement>(LootboxUi.Encode(bigView));
		Assert(shop.GetProperty("boxes").GetArrayLength() == 15
			&& shop.GetProperty("offer").ValueKind == JsonValueKind.Null, "Full shop without offer");
		foreach (var page in LootboxCatalog.Items.Select(i => bigView with
			{ Offer = offer with { Item = i }, ImbueSlots = [1, 2, 3, 4] }).Append(bigView))
			Assert(Encoding.UTF8.GetByteCount(LootboxUi.Encode(page)) + 64 < 3800, "One raw shop frame");
	}
}
