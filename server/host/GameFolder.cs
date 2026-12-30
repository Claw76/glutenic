using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Glutenic.Content;

namespace Glutenic.Host;

/// <summary>
/// Fills a server folder from the installed game. Valve's .vpk files, almost all of the 40 GB,
/// become hard links and need no space. The server only reads them. The rest is copied.
/// </summary>
public static partial class GameFolder
{
	/// <summary>What setup put into the server folder, so that it can update it and touch nothing else.</summary>
	private const string RecordName = "glutenic-game.json";
	private const string GameInfoPath = "game/citadel/gameinfo.gi";
	private const string Tracking = "https://raw.githubusercontent.com/SteamDatabase/GameTracking-Deadlock/master/game/citadel/";

	private sealed record Contents(string Game, List<string> Files);

	/// <summary>Mods, personal settings and what the game writes. All paths are relative and use '/'.</summary>
	[GeneratedRegex("""
		^game/(
			support-bundles/ | .*\.(mdmp|log|bak|soc|stats|tmp|glutenic-backup)$ | (.*/)?steam_appid\.txt$
			| bin/win64/(managed|configs|logs)/
			| citadel/(
				(addons|hyperline|deadworks_)[^/]*/ | (glutenic_mod|shadercache|replays|rpt|save)/ | hero_presence_cache[^/]*$
				| cfg/(autoexec\.cfg|boot\.vcfg|citadel_hero_settings\.lst|glutenic_[^/]*|hyperline_[^/]*
					|machine_convars\.vcfg[^/]*|user_convars_[^/]*|user_keys_\d[^/]*|video\.txt[^/]*)$
			)
		)
		""", RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.ExplicitCapture)]
	private static partial Regex Personal { get; }

	/// <param name="game">The player's Deadlock folder in Steam. It stays unchanged.</param>
	/// <param name="server">The server folder, which already contains Deadworks.</param>
	/// <param name="download">Reads a file of the public game build from the internet.</param>
	public static void Link(string game, string server, Func<string, byte[]> download)
	{
		if (!File.Exists(Path.Combine(game, "game", "citadel", "pak01_dir.vpk")))
			throw new ContentException($"{game} is not a Deadlock folder. In Steam, use Manage > Browse local files to find it");
		// Nothing below may reach the player's game through a linked folder.
		if (Inside(game, server) || Inside(server, game))
			throw new ContentException("The server folder and your game must be separate folders");
		if (new DirectoryInfo(server).EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
			.FirstOrDefault(folder => folder.LinkTarget != null) is { } linked)
			throw new ContentException($"{linked.FullName} leads to another folder. Use a server folder without linked folders");
		var old = ReadRecord(server);
		if (old == null && File.Exists(Path.Combine(server, "game", "citadel", "pak01_dir.vpk")))
			throw new ContentException($"{server} already contains a copy of the game. Use a new folder with only Deadworks and Glutenic in it");

		byte[] gameInfo = StockGameInfo(game, download);
		gameInfo = GameInfo.Patch(gameInfo) ?? gameInfo;
		var known = old?.Files.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
		// A file that was there before setup belongs to Deadworks and wins.
		var files = List(game).Where(file => known.Contains(file) || !File.Exists(Path.Combine(server, file))).ToList();
		// Before the first change, so that setup can continue after it was interrupted.
		WriteRecord(server, new(game, [.. known.Union(files, StringComparer.OrdinalIgnoreCase)]));

		foreach (string stale in known.Except(files, StringComparer.OrdinalIgnoreCase))
			File.Delete(Path.Combine(server, stale));
		int changed = 0;
		foreach (string file in files)
		{
			string source = Path.Combine(game, file), target = Path.Combine(server, file);
			if (file == GameInfoPath || IsSame(source, target))
				continue;
			Directory.CreateDirectory(Path.GetDirectoryName(target)!);
			// Never write into an existing file. It can be a link to the player's game.
			File.Delete(target);
			if (IsLinked(file))
				HardLink(source, target);
			else
				File.Copy(source, target);
			changed++;
		}
		string info = Path.Combine(server, GameInfoPath);
		File.Delete(info);
		File.WriteAllBytes(info, gameInfo);
		WriteRecord(server, new(game, files));
		Console.WriteLine($"[Setup] {files.Count} game files from {game}, {changed} of them new. The large ones are links and need no space");
	}

	/// <summary>Fails if Steam changed the game after setup. Folders with a full copy are left alone.</summary>
	public static void Check(string server)
	{
		if (ReadRecord(server) is not { } record || !Directory.Exists(record.Game))
			return;
		var expected = List(record.Game).Where(file => file != GameInfoPath).ToList();
		var known = record.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (expected.Any(file => known.Contains(file)
				? !IsSame(Path.Combine(record.Game, file), Path.Combine(server, file))
				: !File.Exists(Path.Combine(server, file)))
			|| known.Except(expected, StringComparer.OrdinalIgnoreCase).Any(file => file != GameInfoPath))
			throw new ContentException("Steam changed Deadlock after setup, or setup did not finish. "
				+ $"Run: glutenic-host setup --server \"{server}\" --game \"{record.Game}\"");
	}

	private static bool Inside(string outer, string inner) =>
		!Path.GetRelativePath(outer, inner).Split(Path.DirectorySeparatorChar)[0].Equals("..") && !Path.IsPathRooted(Path.GetRelativePath(outer, inner));

	private static bool IsLinked(string file) => file.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);

	private static List<string> List(string game) =>
		[.. new DirectoryInfo(Path.Combine(game, "game"))
			.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
			.Select(file => Path.GetRelativePath(game, file.FullName).Replace('\\', '/'))
			.Where(file => !Personal.IsMatch(file))
			.Order(StringComparer.Ordinal)];

	private static bool IsSame(string source, string target)
	{
		var (wanted, found) = (new FileInfo(source), new FileInfo(target));
		return found.Exists && found.Length == wanted.Length && found.LastWriteTimeUtc == wanted.LastWriteTimeUtc;
	}

	/// <summary>Valve's gameinfo.gi. Mod managers change the installed one, also in ways that would affect a server.</summary>
	private static byte[] StockGameInfo(string game, Func<string, byte[]> download)
	{
		string citadel = Path.Combine(game, "game", "citadel");
		byte[] installed = File.ReadAllBytes(Path.Combine(citadel, "gameinfo.gi"));
		string reason;
		try
		{
			if (Version(download("steam.inf")) == Version(File.ReadAllBytes(Path.Combine(citadel, "steam.inf"))))
				return download("gameinfo.gi");
			reason = "The public copy is for another game version. Update Deadlock, or try again later";
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
		{
			reason = $"The original could not be downloaded: {ex.Message}";
		}
		string text = System.Text.Encoding.UTF8.GetString(installed);
		if (!text.Contains("Mod Manager", StringComparison.OrdinalIgnoreCase) && !text.Contains("glutenic", StringComparison.OrdinalIgnoreCase)
			&& !text.Contains("addons", StringComparison.OrdinalIgnoreCase))
			return installed;
		throw new ContentException($"Mods changed gameinfo.gi in your game, and the server needs the original. {reason}");
	}

	private static string? Version(byte[] steamInf) =>
		System.Text.Encoding.UTF8.GetString(steamInf).Split('\n').FirstOrDefault(line => line.StartsWith("ServerVersion="))?.Trim();

	public static byte[] Download(string file)
	{
		using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
		return client.GetByteArrayAsync(Tracking + file).GetAwaiter().GetResult();
	}

	private static Contents? ReadRecord(string server)
	{
		string path = Path.Combine(server, RecordName);
		if (!File.Exists(path))
			return null;
		try
		{
			return JsonSerializer.Deserialize<Contents>(File.ReadAllBytes(path));
		}
		catch (JsonException ex)
		{
			throw new ContentException($"{path} is damaged. Set up a new server folder", ex);
		}
	}

	private static void WriteRecord(string server, Contents contents)
	{
		string path = Path.Combine(server, RecordName);
		File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(contents));
		File.Move(path + ".tmp", path, overwrite: true);
	}

	private static void HardLink(string source, string target)
	{
		if (OperatingSystem.IsWindows() ? CreateHardLink(target, source, 0) : LinkFile(source, target) == 0)
			return;
		throw new ContentException($"Cannot link {source}: {Marshal.GetLastPInvokeErrorMessage()}. "
			+ "The server folder must be on the same drive as your Steam game, and the drive must use NTFS");
	}

	[LibraryImport("kernel32", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool CreateHardLink(string link, string existing, nint security);

	[LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
	private static partial int LinkFile(string existing, string link);
}
