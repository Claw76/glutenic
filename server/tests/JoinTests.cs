using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>Everything about joining that works without Windows, Steam or a tunnel.</summary>
static class JoinTests
{
	private static readonly ServerInfo Online = new("[A:1:123:456]", "Test \"server\"", false, ["dl_harbor"]);

	public static void Run()
	{
		Invites();
		Store();
		Requests();
		TunnelReplies();
		RefreshTiming();
		if (JoinService.FormatAddress(1UL << 56 | 4UL << 52 | 456UL << 32 | 123) != "[A:1:123:456]"
			|| JoinService.FormatAddress(1UL << 56 | 1UL << 52 | 1UL << 32 | 123) != null || JoinService.FormatAddress(0) != null)
			throw new Exception("Join: Steam address");
		Console.WriteLine("Join tests passed.");
	}

	private static void Check(bool ok, string message)
	{
		if (!ok)
			throw new Exception($"Join: {message}");
	}

	private static void Fails<T>(Action action) where T : Exception
	{
		try
		{
			action();
		}
		catch (T)
		{
			return;
		}
		throw new Exception($"Join: expected {typeof(T).Name}");
	}

	private static void Invites()
	{
		// Shared with the launcher.
		foreach (string line in File.ReadLines(Path.Combine(FindRoot(), "shared/fixtures/invite.tsv")).Where(line => !line.StartsWith('#')))
			Check(line.Split('\t') is [var id, var invite] && Invite.Encode(id) == invite, $"invite fixture {line}");

		const string sample = "abcdefgh2345", letters = "abcdefghijklmnopqrstuvwxyz234567";
		char Last(string id) => Invite.Encode(id)[^1];
		for (int i = 0; i < sample.Length; i++)
		{
			foreach (char letter in letters.Where(letter => letter != sample[i]))
				Check(Last(sample[..i] + letter + sample[(i + 1)..]) != Last(sample), "wrong character");
			for (int j = i + 1; j < sample.Length; j++)
			{
				var swapped = sample.ToCharArray();
				(swapped[i], swapped[j]) = (swapped[j], swapped[i]);
				Check(Last(new string(swapped)) != Last(sample), "swapped characters");
			}
		}
		foreach (string bad in (string[])["", "abcdefgh234", "abcdefgh2341", "ABCDEFGH2345"])
			Fails<FormatException>(() => Invite.Encode(bad));
	}

	private static void RefreshTiming()
	{
		const long second = 1_000_000;
		Check(JoinService.IsRefreshDue(null, 0, second), "first refresh");
		Check(!JoinService.IsRefreshDue(5 * second, 5 * second, second), "same instant");
		Check(!JoinService.IsRefreshDue(5 * second, 6 * second - 1, second), "less than a second");
		Check(JoinService.IsRefreshDue(5 * second, 6 * second, second), "one second later");
		Check(JoinService.IsRefreshDue(5 * second, 8 * second, second), "much later");
		Check(!JoinService.IsRefreshDue(5 * second, 4 * second, second), "clock went backwards");
	}

	private static string FindRoot()
	{
		var folder = new DirectoryInfo(AppContext.BaseDirectory);
		while (!File.Exists(Path.Combine(folder!.FullName, "compat.json")))
			folder = folder.Parent;
		return folder.FullName;
	}

	private static void Store()
	{
		var plugin = Guid.NewGuid();
		var file = Encoding.UTF8.GetBytes("a compiled file");
		string hash = Convert.ToHexStringLower(SHA256.HashData(file));
		string folder = Directory.CreateTempSubdirectory().FullName;
		try
		{
			string Text(string name) => Path.Combine(folder, name);
			Directory.CreateDirectory(Text("files"));
			File.WriteAllBytes(Path.Combine(folder, "files", hash), file);
			string recipe = """{"game_build":7,"files":{"panorama/a.vjs_c":{"sha256":"HASH","size":15}}}""".Replace("HASH", hash);
			File.WriteAllText(Text("glutenic-recipe.json"), recipe);
			File.WriteAllText(Text("glutenic-plugins.json"), $"[\"{Guid.NewGuid()}\",\"{plugin}\"]");
			var store = ContentStore.Load(folder, plugin);
			Fails<InvalidDataException>(() => ContentStore.Load(folder, Guid.NewGuid()));

			using (var manifest = JsonDocument.Parse(store.Respond("/manifest.json", Online).Body))
			{
				var root = manifest.RootElement;
				Check(root.GetProperty("connect").GetString() == Online.Address && root.GetProperty("name").GetString() == Online.Name
					&& root.GetProperty("game_build").GetInt32() == 7 && !root.GetProperty("password_required").GetBoolean()
					&& root.GetProperty("maps_in_use").EnumerateArray().Select(map => map.GetString()).SequenceEqual(["dl_harbor"]), "manifest");
				var served = store.Respond("/recipe.json", Online).Body;
				Check(root.GetProperty("recipe").GetProperty("sha256").GetString() == Convert.ToHexStringLower(SHA256.HashData(served))
					&& root.GetProperty("recipe").GetProperty("size").GetInt32() == served.Length, "recipe hash");
			}
			Check(store.Respond("/manifest.json", Online with { Address = null }).Status == 503, "no address before Steam login");
			Check(store.Respond($"/files/{hash}", Online).Body.SequenceEqual(file), "file");
			foreach (string path in (string[])["/", "/files/", "/files/../glutenic-recipe.json", "/files/panorama/a.vjs_c", $"/FILES/{hash}"])
				Check(store.Respond(path, Online).Status == 404, $"{path} must not exist");

			File.WriteAllText(Text("glutenic-recipe.json"), recipe + " ");
			Fails<InvalidDataException>(() => ContentStore.Load(folder, plugin));
			File.WriteAllText(Text("glutenic-recipe.json"), recipe);
			File.WriteAllText(Path.Combine(folder, "files", hash), "damaged");
			Fails<InvalidDataException>(() => ContentStore.Load(folder, plugin));
		}
		finally
		{
			Directory.Delete(folder, true);
			AppDomain.CurrentDomain.SetData("Glutenic.StartedRecipe", null);
		}
	}

	private static void Requests()
	{
		var body = RandomNumberGenerator.GetBytes(3_000_000);
		var server = new ContentServer(path => path switch
		{
			"/data" => new(200, "application/octet-stream", body),
			"/crash" => throw new InvalidOperationException(),
			_ => new(404, "text/plain", []),
		});
		string Raw(string request)
		{
			using var client = new TcpClient();
			client.Connect(IPAddress.Loopback, server.Port);
			using var stream = client.GetStream();
			client.Client.Send(Encoding.ASCII.GetBytes(request));
			client.Client.Shutdown(SocketShutdown.Send);
			try
			{
				return new StreamReader(stream, Encoding.Latin1).ReadToEnd();
			}
			catch (IOException)
			{
				return "";
			}
		}

		// Visitors that never finish their request must not block others.
		var idle = Enumerable.Range(0, 20).Select(_ => new TcpClient("127.0.0.1", server.Port)).ToList();
		using (var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") })
		{
			var replies = Enumerable.Range(0, 10).Select(_ => http.GetByteArrayAsync("/data?x=1")).ToArray();
			Check(replies.All(reply => reply.Result.SequenceEqual(body)), "parallel downloads");
			Check(http.GetAsync("/other").Result.StatusCode == HttpStatusCode.NotFound, "404");
			Check(http.PostAsync("/data", null).Result.StatusCode == HttpStatusCode.MethodNotAllowed, "405");
		}
		idle.ForEach(client => client.Dispose());
		Check(Raw("nonsense\r\n\r\n").StartsWith("HTTP/1.1 400 "), "400");
		Check(Raw("GET /data HTTP/1.1\r\n") == "", "unfinished request");
		Check(Raw("GET /" + new string('a', 9000)) == "", "oversized request");
		Check(Raw("GET /crash HTTP/1.1\r\n\r\n") == "", "handler error");
		Check(Raw("GET /other HTTP/1.1\r\n\r\n").StartsWith("HTTP/1.1 404 "), "alive after errors");
		int port = server.Port;
		server.Dispose();
		Fails<SocketException>(() => new TcpClient("127.0.0.1", port).Dispose());
	}

	private static void TunnelReplies()
	{
		Check(OpenTunnel.ParseId("https://g.abcdefgh2345.opentunnel.xyz") == "abcdefgh2345", "address");
		foreach (string bad in (string[])[null, "", "https://x.abcdefgh2345.opentunnel.xyz", "https://g.abc.opentunnel.xyz", "https://g.abcdefgh2345.example.com"])
			Check(OpenTunnel.ParseId(bad) == null, $"address {bad}");
		Check(OpenTunnel.ParseStatus("""{"ok":true,"status":{"phase":"running","tunnel":{"state":"connected","last_error":"old"}}}""") == ("connected", null), "connected");
		Check(OpenTunnel.ParseStatus("""{"ok":true,"status":{"phase":"running","tunnel":{"state":"connecting","last_error":"offline"}}}""") == ("connecting", "offline"), "connecting");
		Check(OpenTunnel.ParseStatus("""{"ok":true,"status":{"phase":"no-tunnel"}}""") == ("no-tunnel", null), "no tunnel");
		Check(OpenTunnel.ParseStatus("""{"ok":true,"status":{"phase":"stopped","last_error":"gone"}}""") == ("stopped", "gone"), "stopped");
	}
}
