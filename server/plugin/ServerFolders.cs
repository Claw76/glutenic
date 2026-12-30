using DeadworksManaged.Api;

internal static class ServerFolders
{
	/// <summary><c>game/bin/win64</c>, which holds deadworks.exe.</summary>
	public static string Binaries { get; } =
		Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(DeadworksPluginBase).Assembly.Location)!, ".."));

	/// <summary><c>game/citadel</c>.</summary>
	public static string Citadel { get; } = Path.GetFullPath(Path.Combine(Binaries, "..", "..", "citadel"));
}
