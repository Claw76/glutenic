namespace Glutenic.Content;

/// <summary>
/// The maps a host enabled. Every player must download them before joining, so there are none by default.
/// </summary>
public static class MapSetting
{
	/// <summary>Environment variable with map names, separated by commas.</summary>
	public const string Variable = "GLUTENIC_MAPS";

	public static IReadOnlySet<string> Parse(string? value) =>
		(value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
			.ToHashSet(StringComparer.Ordinal);
}
