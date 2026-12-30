using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Glutenic.Content;
using Glutenic.Host;

const string RecipeName = "glutenic-recipe.json";
const string PluginsName = "glutenic-plugins.json";
const string Usage = """
	Prepare and start a Glutenic server.

	  glutenic-host setup --server <folder> --game <Deadlock folder in Steam>
	      Add the game to a folder with Deadworks. Your own game stays unchanged. The large files
	      become links that need no space. Run it again after each Deadlock update.
	  glutenic-host setup --server <folder>
	      Only change gameinfo.gi in a server folder that is a full copy of the game.
	  glutenic-host run --server <folder> [-- <deadworks.exe arguments>]
	      Build the server's item data, then start Deadworks from a server folder.
	  glutenic-host build --game <game/citadel> --plugins <folder> --sdk <folder> --out <folder>
	      Only write the item data, recipe and files.
	  glutenic-host approve --game <game/citadel> --plugins <folder> --sdk <folder> --started <folder>
	      Allow new plugin builds on a running server, if they need the content it started with.
	  glutenic-host dump --game <game/citadel> <file> [entry ...]
	      Print a compiled data file such as scripts/abilities.vdata_c as JSON.

	run and build read GLUTENIC_MAPS, the optional maps that every player must download, such as
	dl_harbor. Separate names with commas. Set it for the server too if you do not use run.
	approve uses the maps that the server started with.
	""";

try
{
	return args switch
	{
		["setup", .. var rest] => Setup(rest),
		["run", .. var rest] => Run(rest),
		["build", .. var rest] => Build(rest),
		["approve", .. var rest] => Approve(rest),
		["dump", .. var rest] => Dump(rest),
		_ => Fail(Usage, 2),
	};
}
catch (Exception ex) when (ex is ContentException or IOException or UnauthorizedAccessException)
{
	return Fail($"glutenic-host: {ex.Message}", 1);
}

static int Fail(string message, int code)
{
	Console.Error.WriteLine(message);
	return code;
}

static (Dictionary<string, string> Options, string[] Arguments) Parse(string[] args, params string[] names)
{
	var options = new Dictionary<string, string>();
	int next = 0;
	for (; next + 1 < args.Length && args[next].StartsWith("--") && args[next] != "--"; next += 2)
		if (!names.Any(name => name.TrimEnd('?') == args[next][2..]) || !options.TryAdd(args[next][2..], args[next + 1]))
			throw new ContentException($"Unexpected option {args[next]}\n\n{Usage}");
	if (names.FirstOrDefault(name => !name.EndsWith('?') && !options.ContainsKey(name)) is { } missing)
		throw new ContentException($"Missing option --{missing}\n\n{Usage}");
	return (options, args[next..]);
}

static int Build(string[] args)
{
	var (options, rest) = Parse(args, "game", "plugins", "sdk", "out");
	if (rest.Length > 0)
		throw new ContentException($"Unexpected argument {rest[0]}\n\n{Usage}");
	Prepare(options["game"], options["plugins"], options["sdk"], options["out"]);
	return 0;
}

static int Setup(string[] args)
{
	var (options, rest) = Parse(args, "server", "game?");
	if (rest.Length > 0)
		throw new ContentException($"Unexpected argument {rest[0]}\n\n{Usage}");

	string server = Path.GetFullPath(options["server"]);
	string path = Path.Combine(server, "game", "citadel", "gameinfo.gi");
	// First, so that nobody is told to unpack Deadworks into their own game.
	RefuseSteamLibrary(server, path);
	bool link = options.TryGetValue("game", out string? game);
	if (!link && !File.Exists(path))
		throw new ContentException($"{server} has no game/citadel/gameinfo.gi. Add --game and your Deadlock folder in Steam");
	if (!File.Exists(Path.Combine(server, "game", "bin", "win64", "deadworks.exe")))
		throw new ContentException($"{server} has no game/bin/win64/deadworks.exe. Unpack Deadworks into it first");
	if (link)
		GameFolder.Link(ResolveLinks(game!), ResolveLinks(server), GameFolder.Download);

	byte[] original = File.ReadAllBytes(path);
	if (GameInfo.Patch(original) is { } patched)
	{
		string backup = path + ".glutenic-backup";
		bool kept = File.Exists(backup);
		if (!kept)
			Replace(backup, original);
		Replace(path, patched);
		Console.WriteLine($"[Setup] Changed {path}. " + (kept ? $"Kept the older backup {backup}" : $"The original is in {backup}"));
	}
	else
		Console.WriteLine($"[Setup] {path} is ready. Nothing to change");

	// Only a warning: .NET may be somewhere that this does not look. On Linux, Wine has its own.
	if (OperatingSystem.IsWindows() && DotNetRuntime.Root() is var root && !DotNetRuntime.IsInstalled(root))
		Console.Error.WriteLine($"[Setup] No .NET 10 Runtime (x64) in {root}. Deadworks needs it. "
			+ $"Install it from {DotNetRuntime.Download} before you start the server");
	return 0;
}

// The player's own game must stay unchanged, also when a link leads into it.
static void RefuseSteamLibrary(params string[] paths)
{
	foreach (string path in paths)
	{
		string real = ResolveLinks(path);
		string[] parts = real.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (parts.Zip(parts.Skip(1)).Any(pair => pair.First.Equals("steamapps", StringComparison.OrdinalIgnoreCase)
			&& pair.Second.Equals("common", StringComparison.OrdinalIgnoreCase)))
			throw new ContentException($"{real} is in a Steam library. That is your own game, which must stay unchanged. "
				+ "Use a separate server folder, and name your game with --game");
	}
}

// The full path without symbolic links and junctions, also those above the last folder.
static string ResolveLinks(string path, int depth = 0)
{
	string full = Path.GetFullPath(path);
	string real = Path.GetPathRoot(full)!;
	foreach (string part in full[real.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
	{
		real = Path.Combine(real, part);
		FileSystemInfo entry = Directory.Exists(real) ? new DirectoryInfo(real) : new FileInfo(real);
		if (entry.LinkTarget == null)
			continue;
		if (depth == 40)
			throw new ContentException($"{path} has too many links");
		real = ResolveLinks(entry.ResolveLinkTarget(returnFinalTarget: false)!.FullName, depth + 1);
	}
	return real;
}

static int Run(string[] args)
{
	var (options, rest) = Parse(args, "server");
	if (rest is ["--", ..])
		rest = rest[1..];
	else if (rest.Length > 0)
		throw new ContentException($"Put server arguments after --\n\n{Usage}");

	string server = Path.GetFullPath(options["server"]);
	string binaries = Path.Combine(server, "game", "bin", "win64");
	string managed = Path.Combine(binaries, "managed");
	string citadel = Path.Combine(server, "game", "citadel");
	string deadworks = Path.Combine(binaries, "deadworks.exe");
	if (!File.Exists(deadworks))
		throw new ContentException($"{server} has no game/bin/win64/deadworks.exe");
	GameFolder.Check(server);
	// Without these changes the game would silently start with Valve's data, or nobody could join.
	var missing = GameInfo.Missing(File.ReadAllText(Path.Combine(citadel, "gameinfo.gi")));
	if (missing.Count > 0)
		throw new ContentException($"gameinfo.gi lacks {string.Join(" and ", missing)}. "
			+ $"Run: glutenic-host setup --server \"{server}\"");
	Prepare(citadel, Path.Combine(managed, "plugins"), managed, Path.Combine(citadel, "deadworks_mods"));

	// Ctrl+C reaches the server too. Wait for it to stop.
	Console.CancelKeyPress += (_, e) => e.Cancel = true;
	var start = new ProcessStartInfo(deadworks, rest) { WorkingDirectory = binaries, UseShellExecute = false };
	// The plugin runs OpenTunnel when it is shipped next to this program.
	string tunnel = Path.Combine(AppContext.BaseDirectory, "opentunnel.exe");
	if (File.Exists(tunnel))
		start.Environment.TryAdd("GLUTENIC_TUNNEL", tunnel);
	using var process = Process.Start(start)!;
	process.WaitForExit();
	return process.ExitCode;
}

static (GameFiles Game, ContentBuilder Content, string Recipe, List<Guid> Plugins) Define(
	string game, string plugins, string sdk, IReadOnlySet<string> maps)
{
	var files = GameFiles.Open(game);
	var content = new ContentBuilder(files, maps);
	var (definitions, ids) = PluginContent.Load(plugins, sdk);
	foreach (var definition in definitions)
		definition.Define(content);
	return (files, content, content.Build().ToJson(), ids);
}

static void Prepare(string game, string plugins, string sdk, string output)
{
	string pack = Path.Combine(output, "pak01_dir.vpk");
	if (File.Exists(pack) && new FileInfo(pack).Length > 0 && !File.Exists(Path.Combine(output, RecipeName)))
		throw new ContentException($"{pack} is not from glutenic-host. Move it away first");

	var (files, content, recipe, ids) = Define(game, plugins, sdk,
		MapSetting.Parse(Environment.GetEnvironmentVariable(MapSetting.Variable)));
	// Apply what was written, as the launcher will, instead of trusting the builder's copy.
	var merged = Recipe.FromJson(recipe).Apply(files);

	string folder = Directory.CreateDirectory(Path.Combine(output, "files")).FullName;
	foreach (var data in content.Files.Values)
		Replace(Path.Combine(folder, GameFiles.Hash(data)), data);
	foreach (string old in Directory.GetFiles(folder).Except(content.Files.Values.Select(data => Path.Combine(folder, GameFiles.Hash(data)))))
		File.Delete(old);
	Replace(pack, Vpk.Build(merged));
	WritePlugins(output, ids);
	Replace(Path.Combine(output, RecipeName), Encoding.UTF8.GetBytes(recipe));
	Console.WriteLine($"[Content] Wrote {pack}: build {files.Build}, {merged.Count} data files, "
		+ $"{content.Files.Count} client files, recipe {recipe.Length} bytes");
}

static int Approve(string[] args)
{
	var (options, _) = Parse(args, "game", "plugins", "sdk", "started");
	string started = options["started"];
	string path = Path.Combine(started, RecipeName);
	string? running = File.Exists(path) ? File.ReadAllText(path) : null;
	// This shell may have another GLUTENIC_MAPS than the one that started the server.
	var maps = running == null ? null : Recipe.FromJson(running).Maps;
	var (_, _, recipe, ids) = Define(options["game"], options["plugins"], options["sdk"],
		maps?.Keys.ToHashSet() ?? []);
	if (running != recipe)
		throw new ContentException("This build changes item data or client files. Restart the server to use it");
	// Keep the old builds, in case the server has to go back to one.
	var known = JsonSerializer.Deserialize<List<Guid>>(File.ReadAllText(Path.Combine(started, PluginsName)))!;
	WritePlugins(started, known.Union(ids));
	Console.WriteLine("[Content] Unchanged");
	return 0;
}

static void WritePlugins(string output, IEnumerable<Guid> ids) =>
	Replace(Path.Combine(output, PluginsName), JsonSerializer.SerializeToUtf8Bytes(ids));

static void Replace(string path, byte[] data)
{
	File.WriteAllBytes(path + ".tmp", data);
	File.Move(path + ".tmp", path, overwrite: true);
}

static int Dump(string[] args)
{
	var (options, rest) = Parse(args, "game");
	if (rest.Length == 0)
		throw new ContentException($"Name a data file\n\n{Usage}");
	var root = new ContentBuilder(GameFiles.Open(options["game"])).Data(rest[0]).Root;
	var output = rest.Length == 1 ? ToJson(root) : new JsonObject(rest[1..].Select(name =>
		KeyValuePair.Create(name, ToJson(root[name] ?? throw new ContentException($"{rest[0]} has no {name}")))));
	Console.WriteLine(output?.ToJsonString(new JsonSerializerOptions
	{
		WriteIndented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	}));
	return 0;
}

static JsonNode? ToJson(KvNode node) => node switch
{
	{ IsObject: true } => new JsonObject(node.Members.Select(member => KeyValuePair.Create(member.Key, ToJson(member.Value)))),
	{ IsArray: true } => new JsonArray([.. node.Items.Select(ToJson)]),
	{ Text: { } text } => text,
	{ Number: { } number } => number,
	{ Type: KvType.Null } => null,
	_ => node.IsTrue,
};
