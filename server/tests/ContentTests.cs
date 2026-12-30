using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Glutenic.Content;

/// <summary>Works on small synthetic files, because Valve's data must not be in the repository.</summary>
static class ContentTests
{
	private const string Abilities = "scripts/abilities.vdata_c";
	private const string Generic = "scripts/generic_data.vdata_c";
	private const string Heroes = "scripts/heroes.vdata_c";
	private static readonly string Fixtures = Path.Combine(FindRoot(), "shared/fixtures/recipe");

	public static void Run()
	{
		SharedFixture();
		KeepsTypes();
		RejectsBadRecipes();
		VpkRoundTrips();
		ScalesBonuses();
		CorruptedItems();
		LayoutScripts();
		ClientFiles();
		HostUsesStartedMaps();
		Console.WriteLine("Content tests passed.");
	}

	internal static string FindRoot()
	{
		var folder = new DirectoryInfo(AppContext.BaseDirectory);
		while (!File.Exists(Path.Combine(folder!.FullName, "compat.json")))
			folder = folder.Parent;
		return folder.FullName;
	}

	private static void Check(bool ok, string message)
	{
		if (!ok)
			throw new Exception($"Content: {message}");
	}

	private static void Fails(Action action, string message)
	{
		try
		{
			action();
		}
		catch (ContentException ex)
		{
			Check(ex.Message.Contains(message), $"expected '{message}', got '{ex.Message}'");
			return;
		}
		throw new Exception($"Content: expected a failure with '{message}'");
	}

	private static byte[] Empty => File.ReadAllBytes(Path.Combine(Fixtures, "empty.vdata_c"));

	/// <summary>Build a data file from JSON by adding every member to an empty one.</summary>
	internal static byte[] Compile(string file, string json)
	{
		var game = new GameFiles(1, _ => Empty);
		var content = new ContentBuilder(game);
		foreach (var member in JsonDocument.Parse(json).RootElement.EnumerateObject())
			content.Data(file).Set([member.Name], member.Value);
		return content.Build().Apply(game)[file];
	}

	private static GameFiles Game(params (string Name, byte[] Data)[] files) =>
		new(1, name => files.First(file => file.Name == name).Data);

	private static KvNode Merge(GameFiles game, Recipe recipe, string file) =>
		new ContentBuilder(new GameFiles(1, _ => recipe.Apply(game)[file])).Data(file).Root;

	/// <summary>The launcher must get the same hash from the same files.</summary>
	private static void SharedFixture()
	{
		var recipe = Recipe.FromJson(File.ReadAllText(Path.Combine(Fixtures, "recipe.json")));
		var game = Game((Abilities, File.ReadAllBytes(Path.Combine(Fixtures, "source.vdata_c"))));
		var root = Merge(game, recipe, Abilities);
		Check(root["upgrade_new"]?["m_mapAbilityProperties"]?["BonusHealth"]?["m_strValue"]?.Text == "500", "fixture item");
		Check(root["upgrade_old"]?["m_mapAbilityProperties"]?["BonusHealth"]?["m_strValue"]?.Text == "210", "copies are independent");
		Check(root["upgrade_old"]?["unused"] == null, "fixture remove");
		Check(root["a/b~c"]?.Number == 2.5, "fixture path escapes");
		Check(root["added"]?.Items.Count == 5, "fixture array");
	}

	private static void KeepsTypes()
	{
		var game = Game((Abilities, Compile(Abilities,
			"""{"text":"5","zero":0,"one":1,"whole":7,"real":2.5,"yes":true,"nothing":null,"list":["a","b"],"object":{}}""")));
		var content = new ContentBuilder(game);
		var data = content.Data(Abilities);
		data.Set(["text"], 500);
		data.Set(["zero"], 12);
		data.Set(["one"], "0");
		data.Set(["whole"], "-3");
		data.Set(["real"], 4);
		data.Set(["yes"], false);
		data.Set(["nothing"], "now text");
		data.Set(["list", 1], "c");
		data.Remove(["list", 0]);
		Fails(() => data.Set(["whole"], 1.5), "cannot become");
		Fails(() => data.Set(["yes"], 1), "cannot become");
		Fails(() => data.Set(["object"], 1), "cannot become");
		Fails(() => data.Set(["list", 9], "x"), "does not exist");
		Fails(() => data.Set(["missing", "x"], 1), "does not exist");
		Fails(() => data.Copy(["text"], ["whole"]), "already exists");
		Fails(() => data.Remove(["missing"]), "does not exist");
		var recipe = Recipe.FromJson(content.Build().ToJson());
		Check(recipe.Data[Abilities].Ops.Count == 9, "failed changes must not be recorded");

		var root = Merge(game, recipe, Abilities);
		(KvType, object)[] expected =
		[
			(KvType.String, "500"), (KvType.Int64, 12.0), (KvType.Int64Zero, 0.0), (KvType.Int64, -3.0),
			(KvType.Double, 4.0), (KvType.False, null), (KvType.String, "now text"),
		];
		Check(root.Members.Take(7).Select(member => (member.Value.Type, member.Value.Text ?? (object)member.Value.Number))
			.SequenceEqual(expected), "a changed value must keep its type");
		Check(root["list"]!.Items.Select(item => item.Text).SequenceEqual(["c"]), "array edits");
	}

	private static void RejectsBadRecipes()
	{
		var game = Game((Abilities, Compile(Abilities, """{"a":1}""")));
		var content = new ContentBuilder(game);
		Check(content.Data(Abilities).Root["a"] != null && content.Build().Data.Count == 0, "reading is not a change");
		content.Data(Abilities).Set(["a"], 2);
		var recipe = content.Build();
		string json = recipe.ToJson();
		Check(json == Recipe.FromJson(json).ToJson(), "recipe round trip");

		Fails(() => (recipe with { GameBuild = 2 }).Apply(game), "Deadlock build 2");
		Fails(() => Recipe.FromJson(json.Replace("\"format\":1", "\"format\":2")), "format 2");
		Fails(() => Recipe.FromJson(json.Replace("\"format\":1", "\"format\":1,\"extra\":1")), "Invalid recipe");
		Fails(() => Recipe.FromJson(json.Replace("\"op\":\"set\"", "\"op\":\"run\"")), "Invalid recipe");
		Fails(() => Recipe.FromJson(json.Replace(recipe.Data[Abilities].MergedSha256, "0")).Apply(game), "expected result");
		Fails(() => recipe.Apply(Game((Abilities, Compile(Abilities, """{"a":3}""")))), "differs from the file");
		foreach (string file in (string[])["cfg/server.cfg", "scripts/../cfg/x.vdata_c", "/scripts/a.vdata_c", "scripts/a.vdata_c\n"])
			Fails(() => Recipe.FromJson(json.Replace(Abilities, JsonEncodedText.Encode(file).ToString())).Apply(game), "may not change");

		content.File("panorama/scripts/a.vjs_c", [1, 2]);
		var files = Recipe.FromJson(content.Build().ToJson());
		Check(files.Files["panorama/scripts/a.vjs_c"].Size == 2, "files");
		Fails(() => content.File("panorama/scripts/a.vjs_c", []), "Two plugins");
		var map = new MapFile("1", "https://gamebanana.com/dl/12", "00", 9, "00", 8);
		content.Map("dl_test", map);
		Check(!content.Build().ToJson().Contains("\"maps\""), "maps are off by default");
		content = new ContentBuilder(game, MapSetting.Parse(" dl_test, "));
		Fails(() => content.Build(), "Available maps: none");
		content.Map("dl_test", map);
		content.Map("dl_unused", map);
		Check(Recipe.FromJson(content.Build().ToJson()).Maps!.SequenceEqual([new("dl_test", map)]), "enabled maps");
		Fails(() => content.Map("dl_test", map), "Two plugins");
		Fails(() => content.Map("../dl_test", map), "may not add");
		Fails(() => content.Map("dl_other", map with { Url = "https://example.com/dl/12" }), "may not add");
		foreach (string file in (string[])["cfg/a.cfg", "scripts/a.vdata_c", "panorama/a.js", "panorama/../a.vjs_c", "bin/a.vjs_c", "panorama/a.dll"])
			Fails(() => content.File(file, []), "may not change");

		var damaged = Compile(Abilities, """{"a":"some text"}""");
		for (int cut = 0; cut < damaged.Length; cut += 7)
			Fails(() => new ContentBuilder(new GameFiles(1, _ => damaged[..cut])).Data(Abilities), "");
	}

	private static void VpkRoundTrips()
	{
		var files = new Dictionary<string, byte[]>
		{
			["scripts/b.vdata_c"] = [1, 2, 3], ["scripts/a.vdata_c"] = [], ["root.txt"] = Encoding.UTF8.GetBytes("text"),
		};
		string path = Path.GetTempFileName();
		try
		{
			var bytes = Vpk.Build(files);
			File.WriteAllBytes(path, bytes);
			var vpk = new Vpk(path);
			Check(vpk.Names.Order().SequenceEqual(files.Keys.Order()), "VPK names");
			Check(files.All(file => vpk.Read(file.Key).SequenceEqual(file.Value)), "VPK contents");
			bytes[^1] ^= 1;
			File.WriteAllBytes(path, bytes);
			Fails(() => new Vpk(path).Read("scripts/b.vdata_c"), "damaged");
		}
		finally
		{
			File.Delete(path);
		}
	}

	private static void ScalesBonuses()
	{
		foreach (var (text, scaled) in ((string, string)[])
			[("115", "144"), ("10", "12"), ("1", "1.25"), ("+4%", "5%"), ("-1.5m", "-1.88m"), ("0.06", "0.07"), ("text", "text"), ("", "")])
			Check(CorruptedContent.ScaleBonus(text) == scaled, $"{text} gave {CorruptedContent.ScaleBonus(text)}");
	}

	private static void CorruptedItems()
	{
		string Item(string extra = "", string tier = "\"EModTier_1\"") => $$"""
			{"m_eAbilityType":"EAbilityType_Item","m_iItemTier":{{tier}}{{extra}},"m_vecAbilityUpgrades":[{"m_vecPropertyUpgrades":[
			{"m_strPropertyName":"BonusHealth","m_strBonus":"100"},{"m_strPropertyName":"Other","m_strBonus":8}]}]}
			""";
		string penalties = string.Join(",", new[] { "MODIFIER_VALUE_HEALTH_MAX", "OTHER" }
			.Select(modifier => $$"""{"m_strName":"Health","m_vecEffects":[{"m_eModifierValue":"{{modifier}}","m_strBonusPerTier":["0","0","0","0","0","0"]}]}"""));
		var game = Game(
			(Abilities, Compile(Abilities, $$"""
				{"_base_item":{"m_bDisabled":"true"},"upgrade_plain":{{Item()}},"upgrade_disabled":{{Item(",\"m_bDisabled\":1")}},
				"upgrade_inherits":{{Item(",\"_base\":\"_base_item\"")}},"upgrade_seasonal":{{Item(",\"m_eChristmasBrokerTier\":\"x\"")}},
				"upgrade_unused":{{Item()}},"upgrade_no_tier":{{Item(tier: "\"\"")}},
				"upgrade_authored":{{Item(",\"m_CorruptedItemInfo\":{\"m_Upgrade\":{}}")}},"upgrade_blank":{{Item(",\"m_CorruptedItemInfo\":{}")}}}
				""")),
			(Generic, Compile(Generic, $$"""{"m_vecCorruptedPenaltyDefs":[{{penalties}}]}""")),
			(Heroes, Compile(Heroes, """{"hero_base":{"m_mapItemDraftBucketing":{"upgrade_unused":{"m_flWeight":0.0},"upgrade_plain":{"m_flWeight":1.0}}}}""")));
		var content = new ContentBuilder(game);
		new CorruptedContent().Define(content);
		var recipe = content.Build();
		Check(recipe.Data.Keys.SequenceEqual([Abilities, Generic]), "changed files");
		var root = Merge(game, recipe, Abilities);
		var created = root.Members.Where(item => item.Value["m_CorruptedItemInfo"]?["m_Upgrade"]?["m_vecPropertyUpgrades"] != null);
		Check(created.Select(item => item.Key).SequenceEqual(["upgrade_plain", "upgrade_blank"]), "item selection");
		var info = root["upgrade_plain"]!["m_CorruptedItemInfo"]!;
		var bonuses = info["m_Upgrade"]!["m_vecPropertyUpgrades"]!.Items;
		Check(bonuses[0]["m_strBonus"]?.Text == "125" && bonuses[1]["m_strBonus"]?.Number == 8, "Corrupted bonuses");
		Check(info["m_vecExcludedPenalties"]!.Items.Select(item => item.Text).SequenceEqual(["Health"]), "excluded penalties");
		var tiers = Merge(game, recipe, Generic)["m_vecCorruptedPenaltyDefs"]!.Items
			.Select(item => item["m_vecEffects"]!.Items[0]["m_strBonusPerTier"]!.Items[5].Text);
		Check(tiers.SequenceEqual(["-480", "0"]), "tier 5 penalties");
	}

	private const string Hideout = "panorama/layout/hud_hideout.vxml_c";
	private const string PlayPage = "panorama/layout/citadel_db_page_play.vxml_c";

	/// <summary>A layout has the same container as a data file, but another block name.</summary>
	private static byte[] Layout(string root = """{"eType":"ROOT","vecChildren":[{"eType":"STYLES"}]}""") =>
		Rename(Compile(Abilities, "{\"m_AST\":{\"m_pRoot\":" + root + "}}"), "DATA", "LaCo");

	private static byte[] Rename(byte[] file, string from, string to)
	{
		var renamed = file.ToArray();
		Encoding.ASCII.GetBytes(to).CopyTo(renamed, file.AsSpan().IndexOf(Encoding.ASCII.GetBytes(from)));
		return renamed;
	}

	private static void LayoutScripts()
	{
		const string script = "panorama/scripts/a.vjs_c";
		ContentBuilder With(byte[] layout)
		{
			var content = new ContentBuilder(Game((Hideout, layout)));
			content.File(script, [1]);
			return content;
		}
		var content = With(Layout());
		content.LayoutScript(Hideout, script);
		var changed = Rename(content.Files[Hideout], "LaCo", "DATA");
		var children = new ContentBuilder(new GameFiles(1, _ => changed)).Data(Abilities).Root["m_AST"]!["m_pRoot"]!["vecChildren"]!.Items;
		Check(children.Select(child => child["eType"]!.Text).SequenceEqual(["SCRIPTS", "STYLES"]), "scripts come first");
		var include = children[0]["child"]!;
		Check(include["eType"]!.Text == "INCLUDE" && include["child"]!["eType"]!.Text == "REFERENCE_COMPILED"
			&& include["child"]!["name"]!.Text == "panorama/scripts/a.vjs", "script include");

		Fails(() => content.LayoutScript(Hideout, script), "Two plugins");
		Fails(() => content.LayoutScript(Hideout, "panorama/scripts/b.vjs_c"), "not a script that was added");
		Fails(() => With(changed).LayoutScript(Hideout, script), "no LaCo block");
		Fails(() => With(content.Files[Hideout]).LayoutScript(Hideout, script), "already has scripts");
		Fails(() => With(Layout("""{"eType":"ROOT"}""")).LayoutScript(Hideout, script), "Unknown layout structure");
	}

	private static void ClientFiles()
	{
		ContentBuilder Client(string? maps)
		{
			var builder = new ContentBuilder(new GameFiles(1, _ => Layout()), MapSetting.Parse(maps));
			new ClientContent().Define(builder);
			return builder;
		}
		var content = Client(null);
		string[] needed = [Hideout, PlayPage, .. new[] { "dw_addon", "dw_bootstrap", "dw_serverbrowser" }.Select(name => $"panorama/scripts/{name}.vjs_c")];
		Check(needed.All(content.Files.ContainsKey), "scripts and layouts");
		Check(content.Files.Keys.Except(needed).All(name => name.StartsWith("panorama/images/")) && content.Files.Count > needed.Length,
			"only images besides them");
		Check(content.Build().Base == null, "players download nothing from Deadworks");
		Check(content.Build().Maps == null, "Harbor is off by default");
		Check(Client("dl_harbor").Build().Maps!.Single() is { Key: "dl_harbor" } harbor
			&& harbor.Value.Url.EndsWith("/1865267"), "map download");
		Fails(() => Client("dl_harbour").Build(), "Unknown map 'dl_harbour' in GLUTENIC_MAPS. Available maps: dl_harbor");
	}

	/// <summary>Runs the real glutenic-host with the built plugin on a synthetic game folder.</summary>
	private static void HostUsesStartedMaps()
	{
		string root = FindRoot();
		string temp = Directory.CreateTempSubdirectory("glutenic-host-test").FullName;
		try
		{
			string game = Directory.CreateDirectory(Path.Combine(temp, "game")).FullName;
			File.WriteAllText(Path.Combine(game, "steam.inf"), "ServerVersion=1\n");
			File.WriteAllBytes(Path.Combine(game, "pak01_dir.vpk"), Vpk.Build(new Dictionary<string, byte[]>
			{
				[Abilities] = Compile(Abilities, """{"upgrade_test":{}}"""),
				[Generic] = Compile(Generic, """{"m_vecCorruptedPenaltyDefs":[]}"""),
				[Heroes] = Compile(Heroes, """{"hero_base":{"m_mapItemDraftBucketing":{}}}"""),
				[Hideout] = Layout(),
				[PlayPage] = Layout(),
			}));

			(int Code, string Error) Host(string action, string option, string folder, string? maps)
			{
				var start = new ProcessStartInfo("dotnet",
				[
					Path.Combine(root, "server/host/bin/Release/net10.0/glutenic-host.dll"), action, "--game", game,
					"--plugins", Path.Combine(root, "server/plugin/bin/Release/net10.0"), "--sdk", Path.Combine(root, ".local/sdk"),
					option, Path.Combine(temp, folder),
				]) { RedirectStandardError = true };
				start.Environment.Remove(MapSetting.Variable);
				if (maps != null)
					start.Environment[MapSetting.Variable] = maps;
				using var process = Process.Start(start)!;
				string error = process.StandardError.ReadToEnd();
				process.WaitForExit();
				return (process.ExitCode, error);
			}

			var (code, error) = Host("build", "--out", "unknown", "dl_harbour");
			Check(code == 1 && error.Contains("Unknown map 'dl_harbour'"), $"unknown map: {error}");
			foreach (string? started in (string?[])[null, "dl_harbor"])
			{
				string folder = started ?? "none";
				(code, error) = Host("build", "--out", folder, started);
				Check(code == 0, $"build with maps '{started}': {error}");
				string path = Path.Combine(temp, folder, "glutenic-recipe.json");
				string recipe = File.ReadAllText(path);
				Check(Recipe.FromJson(recipe).Maps?.Keys.Single() == started, $"recipe with maps '{started}'");
				// The shell that approves a hot reload can have any other value.
				foreach (string? shell in (string?[])[null, "dl_harbor", "dl_harbour"])
				{
					(code, error) = Host("approve", "--started", folder, shell);
					Check(code == 0, $"approve '{started}' from a shell with '{shell}': {error}");
				}
				File.WriteAllText(path, recipe.Replace("\"game_build\":1", "\"game_build\":2"));
				(code, error) = Host("approve", "--started", folder, started);
				Check(code == 1 && error.Contains("Restart the server"), "approve must still refuse changed content");
			}
		}
		finally
		{
			Directory.Delete(temp, recursive: true);
		}
	}
}
