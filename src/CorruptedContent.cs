using System.Globalization;
using System.Text.RegularExpressions;
using Glutenic.Content;

/// <summary>
/// Gives every active Street Brawl item a Corrupted version. Valve made them only for
/// tiers 3 and 4; the rest are derived from the item's Enhanced upgrade. The bonus scale,
/// excluded penalties and tier 5 penalties are our own choices and not final balance.
/// </summary>
public sealed partial class CorruptedContent : IContentDefinition
{
	private const double BonusScale = 1.25;
	private const string Info = "m_CorruptedItemInfo";
	private const string Properties = "m_vecPropertyUpgrades";

	[GeneratedRegex(@"^([+-]?[0-9]+(?:\.[0-9]+)?)(.*)$")]
	private static partial Regex LeadingNumber { get; }

	/// <summary>Item property to the penalty that would cancel it, matching Valve's tier 3 and 4 rules.</summary>
	private static readonly Dictionary<string, string> ExcludedPenalties = new()
	{
		["BonusHealth"] = "Health",
		["BonusBaseHealth"] = "Health",
		["BonusHealthRegen"] = "Health",
		["OutOfCombatHealthRegen"] = "Health",
		["BonusMoveSpeed"] = "MoveSpeed",
		["BonusSprintSpeed"] = "MoveSpeed",
		["BonusFireRate"] = "FireRate",
		["FireRateBonus"] = "FireRate",
		["TechPower"] = "TechPower",
		["ImbuedTechPower"] = "TechPower",
		["TechPowerPercent"] = "TechPower",
		["BonusBaseWeaponDamage"] = "WeaponDamage",
		["BaseAttackDamagePercent"] = "WeaponDamage",
		["WeaponPower"] = "WeaponDamage",
		["CooldownReduction"] = "TechCooldown",
		["ImbuedCooldownReduction"] = "TechCooldown",
		["TechRangeMultiplier"] = "TechRange",
		["TechRadiusMultiplier"] = "TechRange",
		["ImbuedTechRangeMultiplier"] = "TechRange",
		["BonusAbilityDurationPercent"] = "TechDuration",
		["ImbuedBonusDuration"] = "TechDuration",
		["BulletArmorDamageReduction"] = "BulletResist",
		["TechArmorDamageReduction"] = "TechResist",
		["Stamina"] = "Stamina",
		["StaminaRegenIncrease"] = "Stamina",
	};

	/// <summary>Tier 5 penalties. Valve's data has "0" for all of them.</summary>
	private static readonly Dictionary<(string Penalty, string Modifier), string> Tier5Penalties = new()
	{
		[("TechCooldown", "MODIFIER_VALUE_COOLDOWN_REDUCTION_PERCENTAGE")] = "-14",
		[("TechRange", "MODIFIER_VALUE_TECH_RANGE_PERCENT")] = "-20",
		[("TechRange", "MODIFIER_VALUE_TECH_RADIUS_PERCENT")] = "-20",
		[("Stamina", "MODIFIER_VALUE_STAMINA")] = "-2",
		[("Stamina", "MODIFIER_VALUE_STAMINA_REGEN_PER_SECOND_PERCENTAGE")] = "-20",
		[("MoveSpeed", "MODIFIER_VALUE_MOVEMENT_SPEED_MAX")] = "-2.2m",
		[("FireRate", "MODIFIER_VALUE_FIRE_RATE")] = "-25",
		[("TechDuration", "MODIFIER_VALUE_BONUS_ABILITY_DURATION_PERCENTAGE")] = "-16",
		[("TechPower", "MODIFIER_VALUE_TECH_POWER")] = "-38",
		[("WeaponDamage", "MODIFIER_VALUE_WEAPON_DAMAGE_INCREASE")] = "-46",
		[("Health", "MODIFIER_VALUE_HEALTH_MAX")] = "-480",
		[("BulletResist", "MODIFIER_VALUE_BULLET_AND_MELEE_RESIST_REDUCTION")] = "-15",
		[("TechResist", "MODIFIER_VALUE_TECH_RESIST_REDUCTION")] = "-15",
	};

	public void Define(ContentBuilder content)
	{
		int items = AddCorruptedItems(content);
		int penalties = SetTier5Penalties(content.Data("scripts/generic_data.vdata_c"));
		Console.WriteLine($"[Content] {items} Corrupted items, {penalties} tier 5 penalties");
	}

	private static int AddCorruptedItems(ContentBuilder content)
	{
		var abilities = content.Data("scripts/abilities.vdata_c");
		var data = new ItemData(abilities.Root, content.Data("scripts/heroes.vdata_c").Root);
		int count = 0;
		// Collect the names first, because adding members changes the data.
		foreach (string name in data.Items().Where(item => !data.IsNeverDrafted(item.Name)
			&& item.Members.GetValueOrDefault(Info) is null or { IsEmpty: true }).Select(item => item.Name).ToList())
		{
			AddCorrupted(abilities, name, abilities.Root[name]!);
			count++;
		}
		return count;
	}

	private static void AddCorrupted(DataFile abilities, string name, KvNode item)
	{
		var properties = item["m_vecAbilityUpgrades"]?.Items.FirstOrDefault()?[Properties]
			?? throw new ContentException($"{name} has no Enhanced upgrade");
		if (item[Info] != null)
			abilities.Remove([name, Info]);
		abilities.Set([name, Info], new { m_Upgrade = new { } });
		abilities.Copy([name, "m_vecAbilityUpgrades", 0, Properties], [name, Info, "m_Upgrade", Properties]);

		var excluded = new List<string>();
		for (int i = 0; i < properties.Items.Count; i++)
		{
			var property = properties.Items[i];
			if (ExcludedPenalties.TryGetValue(property["m_strPropertyName"]?.Text ?? "", out var penalty)
				&& !excluded.Contains(penalty))
				excluded.Add(penalty);
			foreach (string field in (string[])["m_strBonus", "m_strStreetBrawlBonus"])
				if (property[field]?.Text is { } bonus && ScaleBonus(bonus) is var scaled && scaled != bonus)
					abilities.Set([name, Info, "m_Upgrade", Properties, i, field], scaled);
		}
		if (excluded.Count > 0)
			abilities.Set([name, Info, "m_vecExcludedPenalties"], excluded);
	}

	private static int SetTier5Penalties(DataFile generic)
	{
		const string Penalties = "m_vecCorruptedPenaltyDefs", Effects = "m_vecEffects", Tiers = "m_strBonusPerTier";
		int count = 0;
		var penalties = generic.Root[Penalties]?.Items ?? throw new ContentException("Valve's data has no Corrupted penalties");
		for (int i = 0; i < penalties.Count; i++)
		{
			var effects = penalties[i][Effects]?.Items ?? [];
			for (int j = 0; j < effects.Count; j++)
				if (effects[j][Tiers]?.Items.Count >= 6 && Tier5Penalties.TryGetValue(
					(penalties[i]["m_strName"]?.Text ?? "", effects[j]["m_eModifierValue"]?.Text ?? ""), out var bonus))
				{
					generic.Set([Penalties, i, Effects, j, Tiers, 5], bonus);
					count++;
				}
		}
		return count;
	}

	/// <summary>Scale the number in text such as "+12%" or "1.5m". Other text stays as it is.</summary>
	public static string ScaleBonus(string text)
	{
		var match = LeadingNumber.Match(text.Trim());
		if (!match.Success)
			return text;
		string number = match.Groups[1].Value;
		double value = double.Parse(number, CultureInfo.InvariantCulture) * BonusScale;
		bool whole = !number.Contains('.') && Math.Abs(value) >= 2;
		// "F2" rounds the exact value. A "0.##" pattern would round to 15 digits first.
		string scaled = whole ? Math.Round(value).ToString("F0", CultureInfo.InvariantCulture)
			: value.ToString("F2", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
		return scaled + match.Groups[2].Value;
	}
}
