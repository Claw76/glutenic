using DeadworksManaged.Api;

public readonly record struct HeroEntry(
	Heroes Hero,
	string DisplayName,
	string InternalName,
	string? PortraitSrc);

/// <summary>
/// Resolves released playable heroes from Deadlock VData (with a safe fallback list
/// for unit tests or pre-VData calls) and supports friendly chat-command lookup.
/// </summary>
public static class LobbyHeroes
{
	private static readonly Heroes[] FallbackPlayable =
	[
		Heroes.Atlas, Heroes.Fencer, Heroes.Baba, Heroes.Bebop, Heroes.PunkGoat, Heroes.Nano, Heroes.Unicorn,
		Heroes.Drifter, Heroes.Dynamo, Heroes.Necro, Heroes.Orion, Heroes.Haze, Heroes.Astro, Heroes.Inferno,
		Heroes.Tengu, Heroes.Kelvin, Heroes.Ghost, Heroes.Lash, Heroes.Forge, Heroes.VampireBat, Heroes.Mirage,
		Heroes.Krill, Heroes.Bookworm, Heroes.Chrono, Heroes.Synth, Heroes.Familiar, Heroes.Gigawatt, Heroes.Shiv,
		Heroes.Werewolf, Heroes.Magician, Heroes.Doorman, Heroes.Priest, Heroes.Frank, Heroes.Hornet, Heroes.Viscous,
		Heroes.Viper, Heroes.Warden, Heroes.Wraith, Heroes.Yamato,
	];

	private static List<HeroEntry>? _cached;

	public static void Reset() => _cached = null;

	public static IReadOnlyList<HeroEntry> All
	{
		get
		{
			if (_cached != null)
				return _cached;
			try
			{
				if (GameRules.IsValid)
				{
					var heroes = Sorted(Enum.GetValues<Heroes>().Select(hero => (hero, Data: hero.GetHeroData()))
						.Where(h => h.Data is { IsValid: true, AvailableInGame: true })
						.Select(h => Entry(h.hero, h.Data!.IconImageSmall)));
					if (heroes.Count > 0)
						return _cached = heroes;
				}
			}
			catch
			{
				// VData is not ready yet. The fallback list serves until it is.
			}
			return Sorted(FallbackPlayable.Select(hero => Entry(hero, null)));
		}
	}

	private static HeroEntry Entry(Heroes hero, string? portrait) => new(hero, hero.ToDisplayName(), hero.ToHeroName(),
		string.IsNullOrWhiteSpace(portrait) ? null : portrait.Trim());

	private static List<HeroEntry> Sorted(IEnumerable<HeroEntry> heroes) =>
		[.. heroes.OrderBy(hero => hero.DisplayName, StringComparer.OrdinalIgnoreCase)];

	public static bool IsPlayable(Heroes hero) => GetEntry(hero) != null;

	public static HeroEntry? GetEntry(Heroes hero) => First(entry => entry.Hero == hero);

	public static HeroEntry? FindNative(string name) =>
		First(entry => entry.InternalName.Equals(name, StringComparison.OrdinalIgnoreCase));

	private static HeroEntry? First(Func<HeroEntry, bool> matches) =>
		All.Where(matches).Select(entry => (HeroEntry?)entry).FirstOrDefault();

	public static HeroEntry RandomHero(Random rng)
	{
		var all = All;
		return all[rng.Next(all.Count)];
	}

	/// <summary>Exact name first, then a unique prefix, a unique substring, and last the first of several prefixes.</summary>
	public static HeroEntry? Find(string query)
	{
		string trimmed = query.Trim();
		string normalized = NormalizeSearch(trimmed);
		if (trimmed.Length == 0)
			return null;
		if (First(entry => entry.InternalName.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
			|| entry.Hero.ToString().Equals(trimmed, StringComparison.OrdinalIgnoreCase)
			|| entry.DisplayName.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
			|| NormalizeSearch(entry.DisplayName) == normalized) is { } exact)
			return exact;

		var prefixes = All.Where(entry => NormalizeSearch(entry.DisplayName).StartsWith(normalized, StringComparison.Ordinal)
			|| entry.Hero.ToString().StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
		var substrings = All.Where(entry => NormalizeSearch(entry.DisplayName).Contains(normalized, StringComparison.Ordinal)).ToList();
		return prefixes.Count == 1 ? prefixes[0] : substrings.Count == 1 ? substrings[0] : prefixes.Count > 0 ? prefixes[0] : null;
	}

	internal static string NormalizeSearch(string value) =>
		string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}
