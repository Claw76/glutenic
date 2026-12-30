using System.Reflection;

/// <summary>Tells players where the source of this exact version is. Our license requires the offer.</summary>
internal static class SourceCode
{
	/// <param name="url">Set at build time with GLUTENIC_SOURCE_URL. The release workflow does this.</param>
	/// <param name="version">Ends with the commit after a "+", if the build knew it.</param>
	internal static string Describe(string? url, string? version)
	{
		const string license = "[Source] Glutenic is free software under the AGPL-3.0.";
		if (Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps)
			return $"{license} Source of this version: {link}";
		string commit = version?.Split('+') is [_, { Length: > 0 } hash] ? $" (commit {hash[..Math.Min(hash.Length, 12)]})" : "";
		return $"{license} This server runs its own build{commit}. Ask its host for the source.";
	}

	public static string Describe()
	{
		var assembly = typeof(SourceCode).Assembly;
		return Describe(
			assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(data => data.Key == "SourceUrl")?.Value,
			assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
	}
}
