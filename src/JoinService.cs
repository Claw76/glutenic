using System.Runtime.InteropServices;
using DeadworksManaged.Api;

/// <summary>
/// Lets players join with an invite: serves the content over HTTP and makes it public through
/// OpenTunnel. It works without game frames, because an empty server hibernates.
/// </summary>
internal sealed class JoinService : IDisposable
{
	private readonly ContentServer _server;
	private readonly OpenTunnel _tunnel;
	private volatile ServerInfo _info = new(null, "", true);

	private JoinService(ContentStore content, string exe, string keys)
	{
		_server = new ContentServer(path => content.Respond(path, _info with { Address = SteamAddress() }));
		try
		{
			_tunnel = new OpenTunnel(exe, keys, _server.Port);
		}
		catch
		{
			_server.Dispose();
			throw;
		}
	}

	/// <param name="exe">The path to opentunnel.exe, or null to stay offline.</param>
	public static JoinService? TryStart(string? exe)
	{
		if (string.IsNullOrEmpty(exe))
			return null;
		try
		{
			var content = ContentStore.Load(Path.Combine(ServerFolders.Citadel, "deadworks_mods"),
				typeof(JoinService).Module.ModuleVersionId);
			return new JoinService(content, exe, Path.Combine(ServerFolders.Binaries, "configs", "opentunnel"));
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[Join] ERROR: players cannot join by invite: {ex.Message}");
			return null;
		}
	}

	/// <summary>Read the settings that players see. Call this on the game thread.</summary>
	public void RefreshInfo() => _info = new(null,
		ConVar.Find("hostname")?.GetString() ?? "",
		ConVar.Find("sv_password")?.GetString() is not (null or ""));

	public string Describe() =>
		_tunnel.TunnelId is not { } id ? $"[Join] not ready: tunnel is {_tunnel.State}"
		: SteamAddress() == null ? "[Join] not ready: waiting for Steam"
		: $"[Join] {Invite.Encode(id)}";

	public void Dispose()
	{
		_tunnel.Dispose();
		_server.Dispose();
	}

	/// <summary>The address players connect to, or null until Steam has logged the server in.</summary>
	private static string? SteamAddress()
	{
		nint server = SteamGameServer();
		return server != 0 && BLoggedOn(server) ? FormatAddress(GetSteamID(server)) : null;
	}

	/// <summary>An anonymous game server ID such as [A:1:account:instance], or null.</summary>
	internal static string? FormatAddress(ulong id)
	{
		uint account = (uint)id, instance = (uint)(id >> 32) & 0xFFFFF, type = (uint)(id >> 52) & 0xF, universe = (uint)(id >> 56);
		return type == 4 && account != 0 ? $"[A:{universe}:{account}:{instance}]" : null;
	}

	[DllImport("steam_api64", EntryPoint = "SteamAPI_SteamGameServer_v015")]
	private static extern nint SteamGameServer();

	[DllImport("steam_api64", EntryPoint = "SteamAPI_ISteamGameServer_BLoggedOn")]
	[return: MarshalAs(UnmanagedType.I1)]
	private static extern bool BLoggedOn(nint server);

	[DllImport("steam_api64", EntryPoint = "SteamAPI_ISteamGameServer_GetSteamID")]
	private static extern ulong GetSteamID(nint server);
}
