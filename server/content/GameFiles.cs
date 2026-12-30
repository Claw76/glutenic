using System.Security.Cryptography;

namespace Glutenic.Content;

/// <summary>Valve's unchanged files.</summary>
public sealed class GameFiles
{
	private readonly Func<string, byte[]> _read;

	public GameFiles(int build, Func<string, byte[]> read)
	{
		Build = build;
		_read = read;
	}

	/// <param name="citadel">The <c>game/citadel</c> folder of a Deadlock installation.</param>
	public static GameFiles Open(string citadel)
	{
		string info = Path.Combine(citadel, "steam.inf");
		string pak = Path.Combine(citadel, "pak01_dir.vpk");
		if (!File.Exists(info) || !File.Exists(pak))
			throw new ContentException($"{citadel} is not the game/citadel folder of Deadlock");
		string? version = File.ReadLines(info).FirstOrDefault(line => line.StartsWith("ServerVersion="));
		if (!int.TryParse(version?["ServerVersion=".Length..], out int build))
			throw new ContentException($"{info} has no ServerVersion");
		return new GameFiles(build, new Vpk(pak).Read);
	}

	public int Build { get; }

	public byte[] Read(string name) => _read(name);

	public static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
