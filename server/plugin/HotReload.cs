using System.Text.Json;
using System.Text.Json.Serialization;
using DeadworksManaged.Api;

/// <summary>Everything the plugin remembers about a running session. Engine state survives a reload by itself.</summary>
internal sealed class SavedSession
{
	public int Schema { get; set; }
	public string Map { get; set; } = "";
	public long Rules { get; set; }
	public float Time { get; set; }
	public EGameState GameState { get; set; }
	public SavedLobby Lobby { get; set; } = new();
	public List<int> OpenLobbies { get; set; } = [];
	/// <summary>See <see cref="EmptyMatchWait"/>. The clock belongs to the process, so it goes on after a reload.</summary>
	public long? EmptyMatchDeadline { get; set; }
	/// <summary>When each player voted to give up, by Steam ID.</summary>
	public Dictionary<ulong, long> ForfeitVotes { get; set; } = [];
	/// <summary>Who already fights in the warmup, by slot.</summary>
	public Dictionary<int, SavedFighter> Fighters { get; set; } = [];
	public SavedMatch Match { get; set; } = new();
}

// Source generation keeps plugin types out of the shared reflection caches,
// so the old assembly can unload. New properties need a sensible default.
[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true,
	NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(SavedSession))]
internal sealed partial class SavedSessionJson : JsonSerializerContext;

/// <summary>
/// Hands plugin state from the old assembly to the new one. The old and new plugin share
/// no types, so the state crosses as a JSON string in process memory. It never reaches disk.
/// </summary>
internal static class HotReload
{
	/// <summary>Raise this when an older snapshot can no longer be read. `scripts/hot_reload.py` checks it.</summary>
	public const int Schema = 1;

	private const string Slot = "Glutenic.HotReload";

	/// <summary>Why a reload could lose state now, or null when it is safe.</summary>
	public static string? Blocker(LobbyPhase phase, bool startPending = false) =>
		Server.IsChangingLevel || !GameRules.IsValid ? "map is loading"
		: phase == LobbyPhase.Starting || startPending ? "match is starting"
		: null;

	public static string Describe(LobbyPhase phase, bool startPending = false) => Blocker(phase, startPending) is { } reason
		? $"[Reload] blocked schema={Schema} reason={reason}"
		: $"[Reload] ready schema={Schema} phase={phase}";

	public static void Save(SavedSession session)
	{
		session.Schema = Schema;
		session.Map = Server.MapName;
		session.Rules = GameRules.Pointer;
		session.Time = GlobalVars.CurTime;
		session.GameState = GameRules.IsValid ? GameRules.GameState : default;
		AppDomain.CurrentDomain.SetData(Slot, Encode(session));
	}

	/// <summary>The snapshot stays available until <see cref="Clear"/>, so a failed load can fall back to the old plugin.</summary>
	public static SavedSession? Load()
	{
		if (AppDomain.CurrentDomain.GetData(Slot) is not string json)
			return null;
		var session = Decode(json);
		if (Mismatch(session, Server.MapName, GameRules.Pointer, GlobalVars.CurTime) is not { } reason)
			return session;
		Console.WriteLine($"[Reload] Not restored: {reason}");
		return null;
	}

	public static void Clear() => AppDomain.CurrentDomain.SetData(Slot, null);

	internal static string Encode(SavedSession session) =>
		JsonSerializer.Serialize(session, SavedSessionJson.Default.SavedSession);

	internal static SavedSession Decode(string json) =>
		JsonSerializer.Deserialize(json, SavedSessionJson.Default.SavedSession)
		?? throw new JsonException("Empty hot reload snapshot");

	/// <summary>A snapshot belongs to one map load: the same rules object with time moving forward.</summary>
	internal static string? Mismatch(SavedSession session, string map, long rules, float time) =>
		session.Schema != Schema ? $"schema {session.Schema}, expected {Schema}"
		: session.Map != map || session.Rules != rules || time < session.Time ? "the map changed"
		: null;
}
