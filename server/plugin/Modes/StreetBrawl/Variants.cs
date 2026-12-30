using DeadworksManaged.Api;

public enum TeamItemVariant
{
	Vanilla = 0,
	Enhanced = 1,
	Corrupted = 2,
}

internal sealed class CorruptionRolls
{
	private readonly Dictionary<uint, bool> _results = [];
	public IReadOnlyDictionary<uint, bool> Results => _results;
	public void Restore(uint handle, bool won) => _results[handle] = won;
	public bool Won(uint handle, Random rng)
	{
		if (!_results.TryGetValue(handle, out bool won))
			_results[handle] = won = rng.Next(100) < 5;
		return won;
	}
}

public static class Variants
{
	private const int Enhanced = (int)UpgradeFlags.Enhanced;
	private const int Corrupted = (int)UpgradeFlags.Corrupted;

	private const int ChristmasBroker = 1 << 8;

	public static int Apply(TeamItemVariant variant, int bits) => (bits & ChristmasBroker) != 0 ? bits : variant switch
	{
		TeamItemVariant.Corrupted => (bits & ~Enhanced) | Corrupted,
		TeamItemVariant.Enhanced => (bits & ~Corrupted) | Enhanced,
		_ => bits,
	};

	public static TeamItemVariant Next(TeamItemVariant current) => current switch
	{
		TeamItemVariant.Corrupted => TeamItemVariant.Enhanced,
		TeamItemVariant.Enhanced => TeamItemVariant.Vanilla,
		_ => TeamItemVariant.Corrupted,
	};

	public static bool TryParse(string? raw, out TeamItemVariant variant)
	{
		TeamItemVariant? parsed = raw?.Trim().ToLowerInvariant() switch
		{
			"corrupted" or "corrupt" or "c" => TeamItemVariant.Corrupted,
			"enhanced" or "enhance" or "e" => TeamItemVariant.Enhanced,
			"vanilla" or "normal" or "none" or "stock" or "v" => TeamItemVariant.Vanilla,
			_ => null,
		};
		variant = parsed.GetValueOrDefault();
		return parsed != null;
	}

	public static string TagName(TeamItemVariant variant) => $"{variant} Items".ToUpperInvariant();
}
