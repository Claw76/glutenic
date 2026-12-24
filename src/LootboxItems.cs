using System.Globalization;
using System.Text.RegularExpressions;
using DeadworksManaged.Api;
using Glutenic.Content;

/// <summary>Reads the Lootbox items and their text from the host's own game files.</summary>
internal static partial class LootboxItems
{
	private static readonly string[] TextFiles = ["citadel_attributes", "citadel_mods", "citadel_gc_mod_names"];

	[GeneratedRegex("""^\s*"((?:[^"\\]|\\.)*)"\s*"((?:[^"\\]|\\.)*)"(?:\s*\[.*\])?\s*(?://.*)?$""", RegexOptions.Multiline)]
	private static partial Regex Token { get; }

	[GeneratedRegex(@"\{(\w):(\w+)(?::'([^']*)')?\}")]
	private static partial Regex Placeholder { get; }

	[GeneratedRegex(@"<[^>]*>")]
	private static partial Regex Tag { get; }

	[GeneratedRegex(@"\s+")]
	private static partial Regex Spaces { get; }

	[GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
	private static partial Regex WordStart { get; }

	/// <summary>Fill the catalog. If that fails, the server still works without Lootboxes.</summary>
	public static void Load()
	{
		try
		{
			LootboxCatalog.Use(Read(ServerFolders.Citadel));
			Console.WriteLine($"[Lootbox] {LootboxCatalog.Items.Count} items");
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[Lootbox] ERROR: Lootboxes are not available: {ex.Message}");
		}
	}

	/// <param name="citadel">The server's <c>game/citadel</c> folder.</param>
	public static LootItem[] Read(string citadel)
	{
		var content = new ContentBuilder(GameFiles.Open(citadel));
		var text = ParseText(TextFiles.Select(name =>
			File.ReadAllText(Path.Combine(citadel, "resource", "localization", name, $"{name}_english.txt"))));
		return Build(content.Data("scripts/abilities.vdata_c").Root, content.Data("scripts/heroes.vdata_c").Root, text);
	}

	/// <summary>Valve's localization tokens. Their names ignore case.</summary>
	internal static Dictionary<string, string> ParseText(IEnumerable<string> files)
	{
		var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string file in files)
			foreach (Match match in Token.Matches(file.Replace("\r", "")))
				tokens[match.Groups[1].Value] = match.Groups[2].Value.Replace("\\\"", "\"").Replace("\\n", " ");
		return tokens;
	}

	internal static LootItem[] Build(KvNode abilities, KvNode heroes, IReadOnlyDictionary<string, string> text)
	{
		var data = new ItemData(abilities, heroes);
		var items = new List<LootItem>();
		foreach (var (name, item) in data.Items())
		{
			string Text(string member) => item.GetValueOrDefault(member)?.Text ?? "";
			LootItemType? type = Text("m_eItemSlotType") switch
			{
				"EItemSlotType_WeaponMod" => LootItemType.Weapon,
				"EItemSlotType_Armor" => LootItemType.Vitality,
				"EItemSlotType_Tech" => LootItemType.Spirit,
				_ => null,
			};
			if (type == null || !int.TryParse(Text("m_iItemTier").Replace("EModTier_", ""), out int tier)
				|| tier is < LootboxCatalog.MinTier or > LootboxCatalog.MaxTier)
				continue;
			string effects = Effects(item, text);
			string description = Description(name, item, text);
			string requirements = Text("m_eAbilityRequirements");
			items.Add(new(name, text.GetValueOrDefault(name) ?? Words(name.Replace("upgrade_", "").Replace('_', ' ')),
				description.Length > 0 ? description : effects, effects,
				Text("m_strShopIconLarge").Replace(".psd", "_psd.vtex"), tier, type.Value,
				requirements.Contains("ERequirementStreetBrawl"), requirements.Contains("ERequirementChargedAbility"),
				data.IsNeverDrafted(name), DisabledHeroes(item)));
		}
		return [.. items.OrderBy(item => item.Tier).ThenBy(item => item.Name, StringComparer.Ordinal)];
	}

	private static Heroes[] DisabledHeroes(IReadOnlyDictionary<string, KvNode> item) =>
		[.. (item.GetValueOrDefault("m_vecDisabledOnHeroes")?.Items ?? [])
			.Select(hero => Enum.TryParse<Heroes>(hero.Text?.Replace("hero_", ""), ignoreCase: true, out var id) ? id : (Heroes?)null)
			.OfType<Heroes>()];

	/// <summary>The bonuses of the Enhanced version, such as "+30% Max Ammo".</summary>
	private static string Effects(IReadOnlyDictionary<string, KvNode> item, IReadOnlyDictionary<string, string> text)
	{
		var properties = item.GetValueOrDefault("m_vecAbilityUpgrades")?.Items.FirstOrDefault()?["m_vecPropertyUpgrades"]?.Items ?? [];
		return string.Join("; ", properties.Select(property =>
		{
			string name = property["m_strPropertyName"]?.Text ?? "";
			string label = Plain(text.GetValueOrDefault(name + "_label") ?? "");
			string value = Value(property["m_strBonus"]);
			// Valve shows a slow of 16 as "-16% Move Speed".
			string sign = value.Length == 0 || !char.IsDigit(value[0]) ? "" : text.GetValueOrDefault(name + "_prefix") == "-" ? "-" : "+";
			string unit = value.Length > 0 && char.IsDigit(value[^1]) ? Plain(text.GetValueOrDefault(name + "_postfix") ?? "") : "";
			return $"{sign}{value}{unit} {(label.Length > 0 ? label : Words(name))}";
		}).Distinct());
	}

	private static string Description(string name, IReadOnlyDictionary<string, KvNode> item, IReadOnlyDictionary<string, string> text) =>
		Plain(Placeholder.Replace(text.GetValueOrDefault(name + "_desc") ?? "", match => match.Groups[1].Value switch
		{
			"s" => Value(item.GetValueOrDefault("m_mapAbilityProperties")?.Members
				.FirstOrDefault(property => property.Key.Equals(match.Groups[2].Value, StringComparison.OrdinalIgnoreCase)).Value?["m_strValue"]),
			"g" when match.Groups[2].Value == "citadel_inline_attribute" =>
				text.GetValueOrDefault("InlineAttribute_" + match.Groups[3].Value) ?? Words(match.Groups[3].Value),
			_ => match.Groups[3].Value,
		}));

	/// <summary>Values are text or numbers, and some have a unit such as "2m".</summary>
	private static string Value(KvNode? node) => node?.Text
		?? node?.Number?.ToString("0.####", CultureInfo.InvariantCulture) ?? "";

	private static string Words(string name) => WordStart.Replace(name, " ");

	private static string Plain(string text) => Spaces.Replace(Tag.Replace(Placeholder.Replace(text, ""), " "), " ")
		.Replace(" .", ".").Replace(" ,", ",").Trim();
}
