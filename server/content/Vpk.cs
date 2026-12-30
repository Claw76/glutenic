using System.Buffers.Binary;
using System.Text;

namespace Glutenic.Content;

/// <summary>Reads files from a VPK v2 and writes self-contained ones.</summary>
public sealed class Vpk
{
	private const uint Magic = 0x55AA1234;
	private const int HeaderSize = 28;
	private const ushort InlineArchive = 0x7FFF;

	private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(index =>
	{
		uint value = (uint)index;
		for (int bit = 0; bit < 8; bit++)
			value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320 : value >> 1;
		return value;
	})];

	private sealed record Entry(uint Crc, byte[] Preload, ushort Archive, uint Offset, uint Length);

	private readonly string _path;
	private readonly long _dataStart;
	private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

	public Vpk(string path)
	{
		_path = path;
		using var file = File.OpenRead(path);
		using var reader = new BinaryReader(file, Encoding.UTF8);
		try
		{
			if (reader.ReadUInt32() != Magic || reader.ReadUInt32() != 2)
				throw new ContentException($"{path} is not a VPK v2 file");
			uint treeSize = reader.ReadUInt32();
			file.Position = HeaderSize;
			_dataStart = HeaderSize + treeSize;
			ReadTree(reader);
			if (file.Position != _dataStart)
				throw new ContentException($"{path} has trailing bytes in its file list");
		}
		catch (EndOfStreamException ex)
		{
			throw new ContentException($"{path} is truncated", ex);
		}
	}

	public IReadOnlyCollection<string> Names => _entries.Keys;

	private void ReadTree(BinaryReader reader)
	{
		while (ReadText(reader) is { Length: > 0 } ext)
			while (ReadText(reader) is { Length: > 0 } folder)
				while (ReadText(reader) is { Length: > 0 } stem)
				{
					uint crc = reader.ReadUInt32();
					ushort preload = reader.ReadUInt16();
					ushort archive = reader.ReadUInt16();
					uint offset = reader.ReadUInt32();
					uint length = reader.ReadUInt32();
					if (reader.ReadUInt16() != 0xFFFF)
						throw new ContentException($"{_path} has an invalid file list");
					string name = folder == " " ? $"{stem}.{ext}" : $"{folder}/{stem}.{ext}";
					var bytes = reader.ReadBytes(preload);
					if (!_entries.TryAdd(name, new Entry(crc, bytes, archive, offset, length)))
						throw new ContentException($"{_path} lists {name} twice");
				}
	}

	private static string ReadText(BinaryReader reader)
	{
		var bytes = new List<byte>();
		while (reader.ReadByte() is not 0 and var value)
			bytes.Add(value);
		return Encoding.UTF8.GetString(bytes.ToArray());
	}

	public byte[] Read(string name)
	{
		if (!_entries.TryGetValue(name, out var entry))
			throw new ContentException($"{_path} does not contain {name}");
		string archive = entry.Archive == InlineArchive
			? _path
			: Path.Combine(Path.GetDirectoryName(_path) ?? "",
				Path.GetFileName(_path).Replace("_dir.vpk", $"_{entry.Archive:000}.vpk"));
		using var file = File.OpenRead(archive);
		file.Position = entry.Offset + (entry.Archive == InlineArchive ? _dataStart : 0);
		if (entry.Length > file.Length - file.Position)
			throw new ContentException($"{name} is truncated in {archive}");
		var data = new byte[entry.Preload.Length + entry.Length];
		entry.Preload.CopyTo(data, 0);
		file.ReadExactly(data, entry.Preload.Length, (int)entry.Length);
		if (Crc32(data) != entry.Crc)
			throw new ContentException($"{name} is damaged in {archive}; verify the game files");
		return data;
	}

	private static uint Crc32(ReadOnlySpan<byte> data)
	{
		uint crc = uint.MaxValue;
		foreach (byte value in data)
			crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ value)];
		return ~crc;
	}

	/// <summary>Write one file that contains everything, in a stable order.</summary>
	public static byte[] Build(IReadOnlyDictionary<string, byte[]> files)
	{
		using var data = new MemoryStream();
		using var tree = new MemoryStream();
		using var writer = new BinaryWriter(tree);

		void Text(string text)
		{
			writer.Write(Encoding.UTF8.GetBytes(text));
			writer.Write((byte)0);
		}

		var parts = files.OrderBy(file => file.Key, StringComparer.Ordinal).Select(file =>
		{
			int slash = file.Key.LastIndexOf('/');
			int dot = file.Key.LastIndexOf('.');
			if (dot <= slash)
				throw new ContentException($"{file.Key} needs a file extension");
			return (Ext: file.Key[(dot + 1)..], Folder: slash < 0 ? " " : file.Key[..slash],
				Stem: file.Key[(slash + 1)..dot], Data: file.Value);
		});
		foreach (var ext in parts.GroupBy(part => part.Ext).OrderBy(group => group.Key, StringComparer.Ordinal))
		{
			Text(ext.Key);
			foreach (var folder in ext.GroupBy(part => part.Folder).OrderBy(group => group.Key, StringComparer.Ordinal))
			{
				Text(folder.Key);
				foreach (var part in folder)
				{
					Text(part.Stem);
					writer.Write(Crc32(part.Data));
					writer.Write((ushort)0);
					writer.Write(InlineArchive);
					writer.Write((uint)data.Length);
					writer.Write((uint)part.Data.Length);
					writer.Write((ushort)0xFFFF);
					data.Write(part.Data);
				}
				Text("");
			}
			Text("");
		}
		Text("");

		var header = new byte[HeaderSize];
		BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
		BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 2);
		BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)tree.Length);
		BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)data.Length);
		return [.. header, .. tree.ToArray(), .. data.ToArray()];
	}
}
