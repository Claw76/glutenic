using System.Buffers.Binary;

namespace Glutenic.Content;

/// <summary>Swaps the data inside a compiled Source 2 file such as <c>abilities.vdata_c</c>.</summary>
internal static class ResourceFile
{
	public const uint Data = 0x41544144; // "DATA"
	/// <summary>The panels of a Panorama layout, as KV3.</summary>
	public const uint Layout = 0x6F43614C; // "LaCo"
	private const uint EditInfo = 0x49434C46; // "FLCI", describes the old data

	private static List<(uint Kind, byte[] Bytes)> Blocks(ReadOnlySpan<byte> file)
	{
		try
		{
			int start = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(file[8..]);
			uint count = BinaryPrimitives.ReadUInt32LittleEndian(file[12..]);
			var blocks = new List<(uint, byte[])>();
			for (int i = 0; i < count; i++)
			{
				int entry = start + 12 * i;
				int offset = entry + 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(file[(entry + 4)..]);
				int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file[(entry + 8)..]);
				blocks.Add((BinaryPrimitives.ReadUInt32LittleEndian(file[entry..]), file.Slice(offset, size).ToArray()));
			}
			return blocks;
		}
		catch (ArgumentOutOfRangeException ex)
		{
			throw new ContentException("Not a compiled Source 2 file", ex);
		}
	}

	public static byte[] GetData(ReadOnlySpan<byte> file, uint kind = Data) =>
		Blocks(file).FirstOrDefault(block => block.Kind == kind).Bytes
		?? throw new ContentException($"Compiled file has no {(kind == Data ? "DATA" : "LaCo")} block");

	public static byte[] ReplaceData(ReadOnlySpan<byte> file, byte[] data, uint kind = Data)
	{
		var blocks = Blocks(file).Where(block => block.Kind != EditInfo).ToList();
		int position = 16 + 12 * blocks.Count;
		var directory = new byte[position];
		using var body = new MemoryStream();
		for (int i = 0; i < blocks.Count; i++)
		{
			var bytes = blocks[i].Kind == kind ? data : blocks[i].Bytes;
			int start = (position + (int)body.Length + 15) & ~15;
			body.Write(new byte[start - position - body.Length]);
			body.Write(bytes);
			var entry = directory.AsSpan(16 + 12 * i);
			BinaryPrimitives.WriteUInt32LittleEndian(entry, blocks[i].Kind);
			BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], (uint)(start - (16 + 12 * i + 4)));
			BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)bytes.Length);
		}
		BinaryPrimitives.WriteUInt32LittleEndian(directory, (uint)(position + body.Length));
		file[4..8].CopyTo(directory.AsSpan(4));
		BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(8), 8);
		BinaryPrimitives.WriteUInt32LittleEndian(directory.AsSpan(12), (uint)blocks.Count);
		return [.. directory, .. body.ToArray()];
	}
}
