using System.Security.Cryptography;
using System.Text.Json;

/// <summary>
/// The recipe and files that glutenic-host built before the game started. This only reads
/// JSON by hand: the reflection serializer would keep an old plugin loaded after a hot reload.
/// </summary>
internal sealed class ContentStore
{
	private const string StartedRecipe = "Glutenic.StartedRecipe";

	private readonly byte[] _recipe;
	private readonly string _recipeHash;
	private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

	/// <param name="plugin">The build ID of this plugin. The recipe must have been made for it.</param>
	internal ContentStore(string directory, Guid plugin)
	{
		_recipe = File.ReadAllBytes(Path.Combine(directory, "glutenic-recipe.json"));
		_recipeHash = Hash(_recipe);
		using (var plugins = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "glutenic-plugins.json"))))
			if (!plugins.RootElement.EnumerateArray().Any(id => id.GetGuid() == plugin))
				throw new InvalidDataException("the server started with another build of this plugin");

		using var recipe = JsonDocument.Parse(_recipe);
		GameBuild = recipe.RootElement.GetProperty("game_build").GetInt32();
		foreach (var file in recipe.RootElement.GetProperty("files").EnumerateObject())
		{
			string hash = file.Value.GetProperty("sha256").GetString()!;
			var data = File.ReadAllBytes(Path.Combine(directory, "files", hash));
			if (Hash(data) != hash)
				throw new InvalidDataException($"{file.Name} is damaged");
			_files[hash] = data;
		}
	}

	public int GameBuild { get; }

	/// <summary>
	/// Load the content the game is running. The game read it once at startup, so a recipe
	/// that was rebuilt since then is refused, even by a plugin that would match it.
	/// </summary>
	internal static ContentStore Load(string directory, Guid plugin)
	{
		var store = new ContentStore(directory, plugin);
		if (AppDomain.CurrentDomain.GetData(StartedRecipe) is string started && started != store._recipeHash)
			throw new InvalidDataException("the item data was rebuilt; restart the server to use it");
		AppDomain.CurrentDomain.SetData(StartedRecipe, store._recipeHash);
		return store;
	}

	private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

	/// <summary>Answer a request path.</summary>
	internal HttpReply Respond(string path, ServerInfo server)
	{
		if (path == "/manifest.json")
			return server.Address is { } address
				? new(200, "application/json", Manifest(address, server))
				: new(503, "text/plain", "The server is not connected to Steam yet"u8.ToArray());
		if (path == "/recipe.json")
			return new(200, "application/json", _recipe);
		const string files = "/files/";
		return path.StartsWith(files, StringComparison.Ordinal) && _files.TryGetValue(path[files.Length..], out var data)
			? new(200, "application/octet-stream", data)
			: new(404, "text/plain", "Not found"u8.ToArray());
	}

	private byte[] Manifest(string address, ServerInfo server)
	{
		using var output = new MemoryStream();
		using (var json = new Utf8JsonWriter(output))
		{
			json.WriteStartObject();
			json.WriteNumber("format", 1);
			json.WriteString("name", server.Name);
			json.WriteString("connect", address);
			json.WriteBoolean("password_required", server.PasswordRequired);
			json.WriteNumber("game_build", GameBuild);
			json.WriteStartArray("maps_in_use");
			foreach (string map in server.MapsInUse)
				json.WriteStringValue(map);
			json.WriteEndArray();
			json.WriteStartObject("recipe");
			json.WriteString("sha256", _recipeHash);
			json.WriteNumber("size", _recipe.Length);
			json.WriteEndObject();
			json.WriteEndObject();
		}
		return output.ToArray();
	}
}

/// <param name="Address">The Steam address for "connect", or null before Steam logged the server in.</param>
/// <param name="MapsInUse">The loaded and the selected map. Players can download others later.</param>
internal sealed record ServerInfo(string? Address, string Name, bool PasswordRequired, IReadOnlyList<string> MapsInUse);

internal sealed record HttpReply(int Status, string Type, byte[] Body);
