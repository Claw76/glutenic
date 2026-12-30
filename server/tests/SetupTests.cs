using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Glutenic.Host;

/// <summary>Runs glutenic-host on invented server folders, because Valve's gameinfo.gi must not be in the repository.</summary>
static class SetupTests
{
	private const string Backup = ".glutenic-backup";

	// Only the parts that setup looks for. The tab and space after the ConVars brace are one of them.
	private static readonly string Stock = string.Join("\r\n",
		"\"Invented\"",
		"{",
		"\t// Not from Valve. Prüfung.",
		"\tFileSystem",
		"\t{",
		"\t\tSearchPaths",
		"\t\t{",
		"\t\t\tGame\t\t\t\tcitadel",
		"\t\t\tGame\t\t\t\tcore",
		"\t\t}",
		"\t}",
		"\tNetworkSystem",
		"\t{",
		"\t\tExampleSetting\t1",
		"\t}",
		"\tConVars",
		"\t{\t ",
		"\t\t\"example_convar\"\t\"0\"",
		"\t}",
		"}",
		"");

	private static readonly string[] Added =
	[
		"\t\t\tGame\t\t\t\tcitadel/deadworks_mods\r\n",
		"\t\t\tMod\t\t\t\tcitadel\r\n",
		"\t\t\tWrite\t\t\t\tcitadel\r\n",
		"\t\t\taddonroot\t\t\tcitadel/deadworks_addons\r\n",
		"\t\tCreateListenSocketP2P\t2\r\n",
		"\t\t\"net_p2p_listen_dedicated\"\t\"1\"\r\n",
	];

	private static readonly string Ready = Stock
		.Replace("\t\t\tGame\t\t\t\tcitadel\r\n", string.Concat(Added[..4]) + "\t\t\tGame\t\t\t\tcitadel\r\n")
		.Replace("\tNetworkSystem\r\n\t{\r\n", "\tNetworkSystem\r\n\t{\r\n" + Added[4])
		.Replace("\tConVars\r\n\t{\t \r\n", "\tConVars\r\n\t{\t \r\n" + Added[5]);

	public static void Run()
	{
		ChangesOnce();
		LineEndings();
		KeepsBackup();
		RefusesPartlyChanged();
		RefusesOtherLayouts();
		RefusesOtherFolders();
		RefusesSteamLibraries();
		LinksTheGame();
		RefusesToLink();
		SameBytesAsPython();
		RunOnlyChecks();
		Usage();
		FindsDotNet();
		Console.WriteLine("Setup tests passed.");
	}

	private static void Check(bool ok, string message)
	{
		if (!ok)
			throw new Exception($"Setup: {message}");
	}

	private static (int Code, string Output) Start(string program, params string[] args)
	{
		var start = new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true };
		using var process = Process.Start(start)!;
		var error = process.StandardError.ReadToEndAsync();
		string output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();
		return (process.ExitCode, output + error.Result);
	}

	private static (int Code, string Output) Host(params string[] args) =>
		Start("dotnet", [Path.Combine(AppContext.BaseDirectory, "glutenic-host.dll"), .. args]);

	private static void InTemporaryFolder(Action<string> test)
	{
		string folder = Directory.CreateTempSubdirectory("glutenic-setup-").FullName;
		try
		{
			test(folder);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	/// <summary>A server folder with gameinfo.gi and Deadworks. Returns the path of gameinfo.gi.</summary>
	private static string Server(string folder, string gameinfo, bool deadworks = true)
	{
		string citadel = Directory.CreateDirectory(Path.Combine(folder, "game", "citadel")).FullName;
		string binaries = Directory.CreateDirectory(Path.Combine(folder, "game", "bin", "win64")).FullName;
		if (deadworks)
			File.WriteAllBytes(Path.Combine(binaries, "deadworks.exe"), []);
		string path = Path.Combine(citadel, "gameinfo.gi");
		File.WriteAllText(path, gameinfo, new UTF8Encoding(false));
		return path;
	}

	private static bool Holds(string path, string text) => File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetBytes(text));

	private static string[] Siblings(string path) =>
		[.. Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!).Select(Path.GetFileName).Order()!];

	/// <summary>Setup must fail with the message and leave the file alone, without a backup.</summary>
	private static void Refuses(string gameinfo, params string[] messages) => InTemporaryFolder(folder =>
	{
		string path = Server(folder, gameinfo);
		var (code, output) = Host("setup", "--server", folder);
		Check(code == 1 && messages.All(output.Contains), $"expected '{string.Join("', '", messages)}', got {code}: {output}");
		Check(Holds(path, gameinfo) && Siblings(path).SequenceEqual(["gameinfo.gi"]), $"changed a refused file: {output}");
	});

	private static void ChangesOnce() => InTemporaryFolder(folder =>
	{
		string path = Server(folder, Stock);
		var (code, output) = Host("setup", "--server", folder);
		Check(code == 0, $"first run gave {code}: {output}");
		Check(Holds(path, Ready), "changes");
		Check(Holds(path + Backup, Stock), "backup of the original");
		Check(Siblings(path).SequenceEqual(["gameinfo.gi", "gameinfo.gi" + Backup]), "no temporary files");

		File.Delete(path + Backup);
		var written = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
		File.SetLastWriteTimeUtc(path, written);
		(code, output) = Host("setup", "--server", folder);
		Check(code == 0 && output.Contains("Nothing to change"), $"second run gave {code}: {output}");
		Check(Holds(path, Ready) && File.GetLastWriteTimeUtc(path) == written && !File.Exists(path + Backup), "second run writes nothing");

		// Changed by hand, as the README once described it.
		string hand = Ready.Replace("\t\t", "    ").Replace("\"net_p2p_listen_dedicated\"\t\"1\"", "net_p2p_listen_dedicated 1");
		File.WriteAllText(path, hand);
		(code, output) = Host("setup", "--server", folder);
		Check(code == 0 && Holds(path, hand) && !File.Exists(path + Backup), $"changed by hand gave {code}: {output}");
	});

	private static void LineEndings()
	{
		foreach (string input in (string[])[Stock, Stock.Replace("\r\n", "\n"), "\uFEFF" + Stock])
			InTemporaryFolder(folder =>
			{
				string path = Server(folder, input);
				var (code, output) = Host("setup", "--server", folder);
				Check(code == 0, $"line endings gave {code}: {output}");
				Check(Holds(path, (input.StartsWith('\uFEFF') ? "\uFEFF" : "") + Ready), "CRLF and encoding");
				Check(Holds(path + Backup, input), "backup keeps the bytes");
			});

		InTemporaryFolder(folder =>
		{
			string path = Server(folder, Stock);
			File.WriteAllText(path, Stock, Encoding.Unicode);
			byte[] before = File.ReadAllBytes(path);
			var (code, output) = Host("setup", "--server", folder);
			Check(code == 1 && output.Contains("not UTF-8") && File.ReadAllBytes(path).SequenceEqual(before),
				$"UTF-16 gave {code}: {output}");
		});
	}

	private static void KeepsBackup() => InTemporaryFolder(folder =>
	{
		string path = Server(folder, Stock);
		File.WriteAllText(path + Backup, "older");
		var (code, output) = Host("setup", "--server", folder);
		Check(code == 0 && output.Contains("Kept the older backup"), $"existing backup gave {code}: {output}");
		Check(Holds(path, Ready) && Holds(path + Backup, "older"), "backup overwritten");
	});

	private static void RefusesPartlyChanged()
	{
		foreach (string line in Added)
		{
			// All lines but this one, and only this one.
			Refuses(Ready.Replace(line, ""), "partly changed");
			Refuses(Stock.Replace("\t\t\tGame\t\t\t\tcore\r\n", "\t\t\tGame\t\t\t\tcore\r\n" + line), "partly changed");
		}
		Refuses(Stock.Replace("\t{\t \r\n", "\t{\t \r\n\t\t\"net_p2p_listen_dedicated\"\t\"0\"\r\n"),
			"partly changed", "net_p2p_listen_dedicated");
		Refuses(Ready.Replace("CreateListenSocketP2P\t2", "CreateListenSocketP2P\t0"), "lacks CreateListenSocketP2P 2");
		Refuses(Ready.Replace("\t\t\tWrite", "\t\t\t// Write"), "lacks the Deadworks search paths");
		// Mod managers load their own folder and add the same Mod and Write lines.
		Refuses(Stock.Replace("\t\t\tGame\t\t\t\tcitadel\r\n",
			"\t\t\tGame\t\t\t\tcitadel/addons\r\n" + Added[1] + Added[2] + "\t\t\tGame\t\t\t\tcitadel\r\n"),
			"partly changed", "Mod managers", "verify the files");
	}

	private static void RefusesOtherLayouts()
	{
		(string Anchor, string Part)[] anchors =
		[
			("\t\t\tGame\t\t\t\tcitadel\r\n", "'Game citadel' in SearchPaths"),
			("\tNetworkSystem\r\n\t{\r\n", "NetworkSystem section"),
			("\tConVars\r\n\t{\t \r\n", "ConVars section"),
		];
		foreach (var (anchor, part) in anchors)
		{
			Refuses(Stock.Replace(anchor, ""), part, "not 0 times");
			Refuses(Stock.Replace(anchor, anchor + "\t\t}\r\n" + anchor), part, "not 2 times");
		}
	}

	private static void RefusesOtherFolders()
	{
		InTemporaryFolder(folder =>
		{
			string path = Server(folder, Stock, deadworks: false);
			var (code, output) = Host("setup", "--server", folder);
			Check(code == 1 && output.Contains("Unpack Deadworks"), $"no Deadworks gave {code}: {output}");
			Check(Holds(path, Stock) && !File.Exists(path + Backup), "changed without Deadworks");
		});
		InTemporaryFolder(folder =>
		{
			var (code, output) = Host("setup", "--server", folder);
			Check(code == 1 && output.Contains("no game/citadel/gameinfo.gi"), $"empty folder gave {code}: {output}");
		});
	}

	private static void RefusesSteamLibraries() => InTemporaryFolder(folder =>
	{
		string steam = Path.Combine(folder, "SteamLibrary", "SteamApps", "Common", "Deadlock");
		string path = Server(steam, Stock);
		void Refused(string server, string what)
		{
			var (code, output) = Host("setup", "--server", server);
			Check(code == 1 && output.Contains("is in a Steam library") && output.Contains("separate server folder"),
				$"{what} gave {code}: {output}");
			Check(Holds(path, Stock) && Siblings(path).SequenceEqual(["gameinfo.gi"]), $"{what} changed the game");
		}
		Refused(steam, "Steam folder");

		string link = Path.Combine(folder, "server");
		Directory.CreateSymbolicLink(link, steam);
		Refused(link, "link to the game");

		string above = Path.Combine(folder, "library");
		Directory.CreateSymbolicLink(above, "SteamLibrary");
		Refused(Path.Combine(above, "SteamApps", "Common", "Deadlock"), "relative link above the game");
		string chain = Path.Combine(folder, "chain");
		Directory.CreateSymbolicLink(chain, Path.Combine(above, "SteamApps"));
		Refused(Path.Combine(chain, "Common", "Deadlock"), "link through a link");

		// A copy that shares a folder or the file with the game.
		string shared = Path.Combine(folder, "shared");
		Directory.CreateDirectory(Path.Combine(shared, "game"));
		Directory.CreateSymbolicLink(Path.Combine(shared, "game", "citadel"), Path.GetDirectoryName(path)!);
		Refused(shared, "linked citadel folder");

		string copy = Path.Combine(folder, "copy");
		string own = Server(copy, Stock);
		File.Delete(own);
		File.CreateSymbolicLink(own, path);
		Refused(copy, "linked gameinfo.gi");
	});

	private static byte[] Offline(string file) => throw new System.Net.Http.HttpRequestException("offline");

	/// <summary>An invented game in a Steam library, with mods, and a server folder with Deadworks.</summary>
	private static (string Game, string Server) GameAndServer(string folder, string gameinfo)
	{
		string game = Path.Combine(folder, "steamapps", "common", "Deadlock"), server = Path.Combine(folder, "server");
		foreach (var (path, text) in new Dictionary<string, string>
		{
			["game/citadel/gameinfo.gi"] = gameinfo,
			["game/citadel/steam.inf"] = "ClientVersion=7\r\nServerVersion=7\r\n",
			["game/citadel/pak01_dir.vpk"] = "pack",
			["game/citadel/maps/dl_midtown.vpk"] = "map",
			["game/citadel/cfg/citadel_server.cfg"] = "stock",
			["game/bin/win64/engine2.dll"] = "engine",
			["game/bin/win64/shared.dll"] = "from the game",
			// None of these belong on a server.
			["game/citadel/cfg/autoexec.cfg"] = "personal",
			["game/citadel/cfg/glutenic_reconnect.cfg"] = "secret",
			["game/citadel/cfg/user_keys_0_slot0.vcfg_lastclouded"] = "personal",
			["game/citadel/addons/pak01_dir.vpk"] = "mod",
			["game/citadel/glutenic_mod/pak01_dir.vpk"] = "mod",
			["game/bin/win64/deadlock_crash.mdmp"] = "crash",
		})
			Write(game, path, text);
		Write(server, "game/bin/win64/deadworks.exe", "");
		Write(server, "game/bin/win64/shared.dll", "from Deadworks");
		return (game, server);
	}

	private static void Write(string folder, string path, string text)
	{
		path = Path.Combine(folder, path);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, text);
	}

	/// <summary>Every file with its content and time.</summary>
	private static string Snapshot(string folder) => string.Join("\n", Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
		.Select(path => $"{Path.GetRelativePath(folder, path)} {File.GetLastWriteTimeUtc(path).Ticks} {Convert.ToHexString(File.ReadAllBytes(path))}"));

	private static void LinksTheGame() => InTemporaryFolder(folder =>
	{
		string mods = Stock.Replace("\t\t\tGame\t\t\t\tcore", "\t\t\tGame\t\t\t\tcitadel/addons\r\n\t\t\tGame\t\t\t\tcore");
		var (game, server) = GameAndServer(folder, mods);
		string before = Snapshot(game);
		byte[] Public(string file) => Encoding.UTF8.GetBytes(file == "gameinfo.gi" ? Stock : "ServerVersion=7\n");
		string Read(string path) => File.ReadAllText(Path.Combine(server, path));

		GameFolder.Link(game, server, Public);
		Check(Snapshot(game) == before, "setup changed the player's game");
		Check(Holds(Path.Combine(server, "game/citadel/gameinfo.gi"), Ready), "the server gets Valve's gameinfo.gi with our changes");
		var files = Directory.GetFiles(server, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(server, path)).Order(StringComparer.Ordinal);
		Check(files.SequenceEqual(new[] { "game/bin/win64/deadworks.exe", "game/bin/win64/engine2.dll", "game/bin/win64/shared.dll",
			"game/citadel/cfg/citadel_server.cfg", "game/citadel/gameinfo.gi", "game/citadel/maps/dl_midtown.vpk", "game/citadel/pak01_dir.vpk",
			"game/citadel/steam.inf", "glutenic-game.json" }.Order(StringComparer.Ordinal)), $"server files: {string.Join(' ', files)}");
		Check(Read("game/bin/win64/shared.dll") == "from Deadworks", "Deadworks' files win");
		GameFolder.Check(server);

		// Only the .vpk files share their data with the game.
		foreach (var (path, linked) in new[] { ("game/citadel/pak01_dir.vpk", true), ("game/bin/win64/engine2.dll", false), ("game/citadel/cfg/citadel_server.cfg", false) })
			Check(Inode(Path.Combine(game, path)) == Inode(Path.Combine(server, path)) == linked, $"{path} linked: {!linked}");

		// The server may write to its own files.
		Write(server, "game/citadel/cfg/citadel_server.cfg", "changed on the server");
		Write(server, "game/citadel/gameinfo.gi", "changed on the server");
		Check(Snapshot(game) == before, "the server's own files are separate");
		Outdated("a changed file");
		GameFolder.Link(game, server, Public);
		Check(Snapshot(game) == before && Read("game/citadel/cfg/citadel_server.cfg") == "stock", "repair");

		// A Steam update that replaces, adds and removes files.
		File.Delete(Path.Combine(game, "game/citadel/pak01_dir.vpk"));
		Write(game, "game/citadel/pak01_dir.vpk", "new pack");
		Outdated("a new pack");
		Write(game, "game/citadel/pak01_001.vpk", "more");
		File.Delete(Path.Combine(game, "game/citadel/maps/dl_midtown.vpk"));
		Write(server, "game/citadel/maps/own.vpk", "own map");
		before = Snapshot(game);
		GameFolder.Link(game, server, Public);
		GameFolder.Check(server);
		Check(Snapshot(game) == before, "the update changed the player's game");
		Check(Read("game/citadel/pak01_dir.vpk") == "new pack" && Read("game/citadel/pak01_001.vpk") == "more"
			&& !File.Exists(Path.Combine(server, "game/citadel/maps/dl_midtown.vpk")) && Read("game/citadel/maps/own.vpk") == "own map", "update");

		void Outdated(string what)
		{
			var (code, output) = Host("run", "--server", server);
			Check(code == 1 && output.Contains("Steam changed Deadlock") && output.Contains("--game"), $"{what} gave {code}: {output}");
		}
	});

	private static string Inode(string path) => Start("stat", "-c", "%d:%i", path).Output;

	private static void RefusesToLink()
	{
		void Fails(string what, string message, string gameinfo, Action<string, string> change, Func<string, byte[]> download) => InTemporaryFolder(folder =>
		{
			var (game, server) = GameAndServer(folder, gameinfo);
			change(game, server);
			string before = Snapshot(folder);
			try
			{
				GameFolder.Link(game, server, download);
			}
			catch (Glutenic.Content.ContentException ex) when (ex.Message.Contains(message))
			{
				Check(Snapshot(folder) == before, $"{what}: changed files");
				return;
			}
			throw new Exception($"Setup: {what} was not refused");
		});

		// Without internet, an installed file without mods is good enough.
		InTemporaryFolder(folder =>
		{
			var (game, server) = GameAndServer(folder, Stock);
			GameFolder.Link(game, server, Offline);
			Check(Holds(Path.Combine(server, "game/citadel/gameinfo.gi"), Ready), "offline");
		});
		Fails("mods offline", "offline", "// Deadlock Mod Manager\r\n" + Stock, (_, _) => { }, Offline);
		Fails("mods and another version", "another game version", "// Deadlock Mod Manager\r\n" + Stock, (_, _) => { }, _ => "ServerVersion=8"u8.ToArray());
		Fails("full copy", "already contains a copy", Stock, (_, server) => Write(server, "game/citadel/pak01_dir.vpk", "copy"), Offline);
		Fails("not the game", "is not a Deadlock folder", Stock, (game, _) => File.Delete(Path.Combine(game, "game/citadel/pak01_dir.vpk")), Offline);
		Fails("linked folder", "leads to another folder", Stock,
			(game, server) => Directory.CreateSymbolicLink(Path.Combine(server, "game", "citadel"), Path.Combine(game, "game", "citadel")), Offline);

		InTemporaryFolder(folder =>
		{
			var (game, server) = GameAndServer(folder, Stock);
			string before = Snapshot(game);
			var (code, output) = Host("setup", "--server", game, "--game", game);
			Check(code == 1 && output.Contains("is in a Steam library") && Snapshot(game) == before, $"the game as server gave {code}: {output}");
			File.Delete(Path.Combine(server, "game/bin/win64/deadworks.exe"));
			(code, output) = Host("setup", "--server", server, "--game", game);
			Check(code == 1 && output.Contains("Unpack Deadworks") && Snapshot(game) == before, $"no Deadworks gave {code}: {output}");
		});
	}

	private static void SameBytesAsPython() => InTemporaryFolder(folder =>
	{
		string script = Path.Combine(ContentTests.FindRoot(), "scripts", "stage_gameinfo.py");
		foreach (string input in (string[])[Stock, Stock.Replace("\r\n", "\n"), "\uFEFF" + Stock])
		{
			string server = Path.Combine(folder, Guid.NewGuid().ToString());
			string path = Server(server, input);
			string python = Path.Combine(server, "python.gi");
			var (code, output) = Start("python3", "-B", script, path, python);
			Check(code == 0, $"Python gave {code}: {output}");
			(code, output) = Host("setup", "--server", server);
			Check(code == 0, $"setup gave {code}: {output}");
			Check(File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(python)), "C# and Python differ");
		}
	});

	private static void RunOnlyChecks() => InTemporaryFolder(folder =>
	{
		string path = Server(folder, Stock);
		foreach (string line in (string[])["", .. Added])
		{
			// Everything but one change, at first all of them.
			string text = line == "" ? Stock : Ready.Replace(line, "");
			File.WriteAllText(path, text);
			var (code, output) = Host("run", "--server", folder);
			Check(code == 1 && output.Contains("glutenic-host setup --server"), $"run without '{line.Trim()}' gave {code}: {output}");
			Check(Holds(path, text) && Siblings(path).SequenceEqual(["gameinfo.gi"]), "run changed the server");
		}
		// With all changes, run goes on to build the item data, which this folder lacks.
		File.WriteAllText(path, Ready);
		var result = Host("run", "--server", folder);
		Check(result.Code == 1 && !result.Output.Contains("gameinfo.gi lacks"), $"run on a ready folder: {result.Output}");
	});

	private static void Usage()
	{
		foreach (string[] args in (string[][])[[], ["bogus"]])
		{
			var (code, output) = Host(args);
			Check(code == 2 && output.Contains("glutenic-host setup --server <folder>"), $"usage gave {code}: {output}");
		}
		foreach (string[] args in (string[][])[["setup"], ["setup", "--server"], ["setup", "--server", ".", "extra"]])
		{
			var (code, output) = Host(args);
			Check(code == 1 && output.Contains("glutenic-host setup --server <folder>"), $"{string.Join(' ', args)} gave {code}: {output}");
		}
	}

	private static void FindsDotNet() => InTemporaryFolder(folder =>
	{
		var environment = new Dictionary<string, string>();
		string Root(string registered) => DotNetRuntime.Root(environment.GetValueOrDefault, registered, "programs");
		Check(Root(null) == Path.Combine("programs", "dotnet") && Root("registry") == "registry", "installed .NET");
		environment["DOTNET_ROOT"] = "any";
		Check(Root("registry") == "any", "DOTNET_ROOT");
		environment["DOTNET_ROOT_X64"] = "x64";
		Check(Root("registry") == "x64", "DOTNET_ROOT_X64");

		Check(!DotNetRuntime.IsInstalled(folder), "no runtime folder");
		foreach (string version in (string[])["8.0.11", "9.0.0", "10.0.0-rc.2.25502.107", "11.0.0"])
			Directory.CreateDirectory(Path.Combine(folder, "shared", "Microsoft.NETCore.App", version));
		Directory.CreateDirectory(Path.Combine(folder, "shared", "Microsoft.AspNetCore.App", "10.0.1"));
		Check(!DotNetRuntime.IsInstalled(folder), "other versions and runtimes");
		Directory.CreateDirectory(Path.Combine(folder, "shared", "Microsoft.NETCore.App", "10.0.3"));
		Check(DotNetRuntime.IsInstalled(folder), ".NET 10");
	});
}
