using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Glutenic.Host;

/// <summary>
/// Deadworks runs its plugins on an installed .NET 10, unlike this program, which brings its own.
/// </summary>
public static class DotNetRuntime
{
	public const string Download = "https://dotnet.microsoft.com/download/dotnet/10.0";

	/// <summary>The folder where deadworks.exe looks for .NET, in the order of Microsoft's nethost.</summary>
	/// <param name="environment">Reads an environment variable.</param>
	/// <param name="registered">The install location in the registry.</param>
	public static string Root(Func<string, string?> environment, string? registered, string programFiles) =>
		new[] { environment("DOTNET_ROOT_X64"), environment("DOTNET_ROOT"), registered }
			.FirstOrDefault(folder => !string.IsNullOrEmpty(folder)) ?? Path.Combine(programFiles, "dotnet");

	/// <summary>Any release of .NET 10 will do, but no preview and no other major version.</summary>
	public static bool IsInstalled(string root)
	{
		string shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
		return Directory.Exists(shared) && Directory.EnumerateDirectories(shared, "10.*")
			.Any(folder => Version.TryParse(Path.GetFileName(folder), out _));
	}

	[SupportedOSPlatform("windows")]
	public static string Root()
	{
		// The installer writes to the 32-bit view, also for x64.
		using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
		using var key = hive.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64");
		return Root(Environment.GetEnvironmentVariable, key?.GetValue("InstallLocation") as string,
			Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
	}
}
