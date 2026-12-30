using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ZstdSharp;

namespace Glutenic.Content;

/// <summary>A binary KV3 v5 document, the format inside <c>*.vdata_c</c>.</summary>
public sealed class Kv3
{
	private const uint Magic = 0x4B563305;
	private const int HeaderSize = 120;
	private const uint Trailer = 0xFFEEDD00;
	private const int MaxSize = 256 << 20;
	private const int MaxDepth = 256;
	private static readonly int[] Widths = [1, 2, 4, 8];
	private static readonly UTF8Encoding Utf8 = new(false, true);

	private readonly byte[] _format;

	internal Kv3(byte[] format, KvNode root)
	{
		_format = format;
		Root = root;
	}

	public KvNode Root { get; }

	public static Kv3 Parse(ReadOnlySpan<byte> data)
	{
		try
		{
			return new Reader(data).Parse(data.Slice(4, 16).ToArray());
		}
		catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or ZstdException or OverflowException)
		{
			throw new ContentException("Damaged KV3 data", ex);
		}
	}

	/// <summary>
	/// Encode the document, with the hash that recipes use: SHA-256 of the format ID and
	/// both buffers before compression. Compressed bytes can differ between library versions.
	/// </summary>
	internal (byte[] Data, string Sha256) Write() => new Writer().Write(this);

	private static int Align(int offset, int alignment) => (offset + alignment - 1) & ~(alignment - 1);

	private static int WidthOf(KvType type) => type switch
	{
		KvType.Bool or KvType.SByte or KvType.Byte => 1,
		KvType.Int16 or KvType.UInt16 => 2,
		KvType.Int32 or KvType.UInt32 or KvType.Float => 4,
		KvType.Int64 or KvType.UInt64 or KvType.Double => 8,
		_ => 0,
	};

	/// <summary>Values are stored by width, each width in its own aligned lane.</summary>
	private sealed class Lanes
	{
		private readonly byte[] _data;
		private readonly int[] _next = new int[9];
		private readonly int[] _end = new int[9];

		public Lanes(byte[] data, int offset, params ReadOnlySpan<uint> counts)
		{
			_data = data;
			for (int i = 0; i < Widths.Length; i++)
			{
				int width = Widths[i];
				if (counts[i] > 0)
					offset = Align(offset, width);
				_next[width] = offset;
				offset = _end[width] = checked(offset + width * (int)counts[i]);
			}
			End = offset;
			if (End > data.Length)
				throw new ContentException("Damaged KV3 data: truncated buffer");
		}

		public int End { get; }
		public bool Done => Widths.All(width => _next[width] == _end[width]);

		public ReadOnlySpan<byte> Take(int width)
		{
			int start = _next[width];
			if (start + width > _end[width])
				throw new ContentException("Damaged KV3 data: missing values");
			_next[width] += width;
			return _data.AsSpan(start, width);
		}

		public int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

		public string Text()
		{
			int start = _next[1];
			int length = _data.AsSpan(start, _end[1] - start).IndexOf((byte)0);
			if (length < 0)
				throw new ContentException("Damaged KV3 data: unterminated text");
			_next[1] += length + 1;
			return Utf8.GetString(_data, start, length);
		}
	}

	private sealed class Reader
	{
		private readonly Lanes _aux;
		private readonly Lanes _main;
		private readonly byte[] _second;
		private readonly string[] _strings;
		private readonly int _lengthsEnd;
		private readonly int _typesEnd;
		private int _length;
		private int _type;

		public Reader(ReadOnlySpan<byte> data)
		{
			var header = data[..HeaderSize].ToArray();
			uint Field(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(offset));
			if (Field(0) != Magic)
				throw new ContentException("Unsupported KV3 version");
			if (Field(20) > 2 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(24)) != 0 || Field(56) != 0)
				throw new ContentException("Unsupported KV3 variant (compression, dictionary or binary blobs)");

			int rawFirst = Size(Field(72)), rawSecond = Size(Field(80));
			bool packed = Field(20) != 0;
			int first = packed ? Size(Field(76)) : rawFirst;
			int second = packed ? Size(Field(84)) : rawSecond;
			var body = data[HeaderSize..];
			var aux = Unpack(Field(20), body[..first], rawFirst);
			_second = Unpack(Field(20), body.Slice(first, second), rawSecond);

			_aux = new Lanes(aux, 0, Field(28), Field(64), Field(32), Field(36));
			_strings = new string[Size((uint)_aux.Int())];
			for (int i = 0; i < _strings.Length; i++)
				_strings[i] = _aux.Text();

			_lengthsEnd = checked(4 * (int)Field(108));
			_main = new Lanes(_second, _lengthsEnd, Field(88), Field(92), Field(96), Field(100));
			_type = _main.End;
			_typesEnd = checked(_type + (int)Field(40));
			if (_typesEnd + 4 != _second.Length
				|| BinaryPrimitives.ReadUInt32LittleEndian(_second.AsSpan(_typesEnd)) != Trailer)
				throw new ContentException("Damaged KV3 data: missing trailer");
		}

		private static int Size(uint value) =>
			value <= MaxSize ? (int)value : throw new ContentException("KV3 data is too large");

		private static byte[] Unpack(uint method, ReadOnlySpan<byte> data, int size)
		{
			if (method == 0)
				return data.ToArray();
			if (method == 1)
				return Lz4(data, size);
			var output = new byte[size];
			using var zstd = new Decompressor();
			if (zstd.Unwrap(data, output) != size)
				throw new ContentException("Damaged KV3 data: wrong size");
			return output;
		}

		private static byte[] Lz4(ReadOnlySpan<byte> data, int size)
		{
			var output = new byte[size];
			int read = 0, written = 0;
			while (read < data.Length)
			{
				byte token = data[read++];
				int literals = Lz4Length(data, ref read, token >> 4);
				data.Slice(read, literals).CopyTo(output.AsSpan(written));
				read += literals;
				written += literals;
				if (read == data.Length)
					break;
				int distance = BinaryPrimitives.ReadUInt16LittleEndian(data[read..]);
				read += 2;
				int length = Lz4Length(data, ref read, token & 15) + 4;
				if (distance == 0 || distance > written)
					throw new ContentException("Damaged LZ4 data");
				// Source and target overlap when a short pattern repeats.
				for (; length > 0; length--, written++)
					output[written] = output[written - distance];
			}
			return written == size ? output : throw new ContentException("Damaged LZ4 data: wrong size");
		}

		private static int Lz4Length(ReadOnlySpan<byte> data, ref int read, int length)
		{
			if (length != 15)
				return length;
			byte more;
			do
			{
				more = data[read++];
				length = checked(length + more);
			}
			while (more == 255);
			return length;
		}

		public Kv3 Parse(byte[] format)
		{
			var (type, flag) = ReadType();
			var root = ReadNode(type, flag, _main, 0);
			if (_type != _typesEnd || _length != _lengthsEnd || !_main.Done || !_aux.Done)
				throw new ContentException("Damaged KV3 data: unread values");
			return new Kv3(format, root);
		}

		private byte NextType() =>
			_type < _typesEnd ? _second[_type++] : throw new ContentException("Damaged KV3 data: missing types");

		private (KvType Type, byte Flag) ReadType()
		{
			byte value = NextType();
			byte flag = (value & 0x80) != 0 ? NextType() : (byte)0;
			if ((value & 0x40) != 0)
				throw new ContentException("Unsupported KV3 type annotation");
			return ((KvType)(value & 0x3F), flag);
		}

		private string ReadString()
		{
			int index = _main.Int();
			return index < 0 ? "" : _strings[index];
		}

		private int ReadLength()
		{
			if (_length >= _lengthsEnd)
				throw new ContentException("Damaged KV3 data: missing object size");
			int count = BinaryPrimitives.ReadInt32LittleEndian(_second.AsSpan(_length));
			_length += 4;
			return count;
		}

		private KvNode ReadNode(KvType type, byte flag, Lanes lanes, int depth)
		{
			if (depth > MaxDepth)
				throw new ContentException("KV3 data is nested too deeply");
			switch (type)
			{
				case KvType.Null or KvType.True or KvType.False or KvType.Int64Zero or KvType.Int64One
					or KvType.DoubleZero or KvType.DoubleOne:
					return new KvNode(type, null, flag);
				case KvType.String:
					return new KvNode(type, ReadString(), flag);
				case KvType.Object:
					var members = new List<KeyValuePair<string, KvNode>>();
					for (int count = ReadLength(); count > 0; count--)
					{
						var (memberType, memberFlag) = ReadType();
						string name = ReadString();
						members.Add(new(name, ReadNode(memberType, memberFlag, _main, depth + 1)));
					}
					return new KvNode(type, members, flag);
				case KvType.Array:
					var items = new List<KvNode>();
					for (int count = _main.Int(); count > 0; count--)
					{
						var (itemType, itemFlag) = ReadType();
						items.Add(ReadNode(itemType, itemFlag, _main, depth + 1));
					}
					return new KvNode(type, items, flag);
				case KvType.TypedArray or KvType.TypedArrayShort or KvType.TypedArrayAux:
					int length = type == KvType.TypedArray ? _main.Int() : _main.Take(1)[0];
					if (length > MaxSize)
						throw new ContentException("KV3 data is too large");
					var (sharedType, sharedFlag) = ReadType();
					var typed = new List<KvNode>();
					for (int i = 0; i < length; i++)
						typed.Add(ReadNode(sharedType, sharedFlag, type == KvType.TypedArrayAux ? _aux : _main, depth + 1));
					return new KvNode(type, typed, flag) { ItemType = sharedType, ItemFlag = sharedFlag };
				default:
					return new KvNode(type, ReadScalar(type, lanes), flag);
			}
		}

		private static object ReadScalar(KvType type, Lanes lanes)
		{
			int width = WidthOf(type);
			if (width == 0)
				throw new ContentException($"Unsupported KV3 type {(int)type}");
			var bytes = lanes.Take(width);
			return type switch
			{
				KvType.Bool => bytes[0] != 0,
				KvType.SByte => (sbyte)bytes[0],
				KvType.Byte => bytes[0],
				KvType.Int16 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
				KvType.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
				KvType.Int32 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
				KvType.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
				KvType.Float => BinaryPrimitives.ReadSingleLittleEndian(bytes),
				KvType.Int64 => BinaryPrimitives.ReadInt64LittleEndian(bytes),
				KvType.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(bytes),
				_ => BinaryPrimitives.ReadDoubleLittleEndian(bytes),
			};
		}
	}

	private sealed class Writer
	{
		private readonly Dictionary<string, int> _strings = new(StringComparer.Ordinal);
		private readonly List<byte> _lengths = [];
		private readonly List<byte> _types = [];
		private readonly Dictionary<int, List<byte>> _main = Widths.ToDictionary(width => width, _ => new List<byte>());
		private readonly Dictionary<int, List<byte>> _aux = Widths.ToDictionary(width => width, _ => new List<byte>());
		private int _nodes, _arrays, _items;

		private void PutType(KvType type, byte flag)
		{
			_types.Add((byte)((byte)type | (flag != 0 ? 0x80 : 0)));
			if (flag != 0)
				_types.Add(flag);
		}

		private void PutString(string text)
		{
			int index = -1;
			if (text.Length > 0 && !_strings.TryGetValue(text, out index))
				_strings[text] = index = _strings.Count;
			_main[4].AddRange(BitConverter.GetBytes(index));
		}

		private void PutNode(KvNode node, Dictionary<int, List<byte>> lanes)
		{
			_nodes++;
			if (node.IsObject)
			{
				_lengths.AddRange(BitConverter.GetBytes(node.MemberList.Count));
				foreach (var (name, child) in node.MemberList)
				{
					PutType(child.Type, child.Flag);
					PutString(name);
					PutNode(child, _main);
				}
			}
			else if (node.IsArray)
			{
				var items = node.ItemList;
				_arrays++;
				_items += items.Count;
				if (node.Type is KvType.TypedArrayShort or KvType.TypedArrayAux)
					_main[1].Add(checked((byte)items.Count));
				else
					_main[4].AddRange(BitConverter.GetBytes(items.Count));
				if (node.IsTypedArray)
					PutType(node.ItemType, node.ItemFlag);
				foreach (var item in items)
				{
					if (!node.IsTypedArray)
						PutType(item.Type, item.Flag);
					PutNode(item, node.Type == KvType.TypedArrayAux ? _aux : _main);
				}
			}
			else if (node.Type == KvType.String)
				PutString((string)node.Value!);
			else if (WidthOf(node.Type) is > 0 and var width)
				lanes[width].AddRange(node.Value switch
				{
					bool value => [value ? (byte)1 : (byte)0],
					sbyte value => [(byte)value],
					byte value => [value],
					short value => BitConverter.GetBytes(value),
					ushort value => BitConverter.GetBytes(value),
					int value => BitConverter.GetBytes(value),
					uint value => BitConverter.GetBytes(value),
					float value => BitConverter.GetBytes(value),
					long value => BitConverter.GetBytes(value),
					ulong value => BitConverter.GetBytes(value),
					double value => BitConverter.GetBytes(value),
					_ => throw new InvalidOperationException($"Unexpected value for {node.Type}"),
				});
		}

		private static byte[] Join(List<byte> start, Dictionary<int, List<byte>> lanes)
		{
			var output = new List<byte>(start);
			foreach (int width in Widths)
				if (lanes[width].Count > 0)
				{
					output.AddRange(new byte[Align(output.Count, width) - output.Count]);
					output.AddRange(lanes[width]);
				}
			return output.ToArray();
		}

		public (byte[] Data, string Sha256) Write(Kv3 document)
		{
			PutType(document.Root.Type, document.Root.Flag);
			PutNode(document.Root, _main);
			// The string table shares the auxiliary lanes with typed-array items.
			_aux[1].InsertRange(0, _strings.OrderBy(pair => pair.Value)
				.SelectMany(pair => Utf8.GetBytes(pair.Key).Append((byte)0)));
			_aux[4].InsertRange(0, BitConverter.GetBytes(_strings.Count));

			var first = Join([], _aux);
			var second = (byte[])[.. Join(_lengths, _main), .. _types, .. BitConverter.GetBytes(Trailer)];
			using var zstd = new Compressor(3);
			var packedFirst = zstd.Wrap(first).ToArray();
			var packedSecond = zstd.Wrap(second).ToArray();

			int objects = _lengths.Count / 4;
			using var output = new MemoryStream();
			using var writer = new BinaryWriter(output);
			void Ints(params ReadOnlySpan<int> values)
			{
				foreach (int value in values)
					writer.Write(value);
			}
			writer.Write(Magic);
			writer.Write(document._format);
			Ints(2, 0, _aux[1].Count, _aux[4].Count / 4, _aux[8].Count / 8, _types.Count);
			writer.Write((ushort)Math.Min(objects, ushort.MaxValue));
			writer.Write((ushort)Math.Min(_arrays, ushort.MaxValue));
			Ints(first.Length + second.Length, packedFirst.Length + packedSecond.Length, 0, 0);
			Ints(_aux[2].Count / 2, 0, first.Length, packedFirst.Length, second.Length, packedSecond.Length);
			foreach (int width in Widths)
				writer.Write(_main[width].Count / width);
			Ints(_nodes, objects, _arrays, _items);
			writer.Write(packedFirst);
			writer.Write(packedSecond);
			var hash = SHA256.HashData([.. document._format, .. first, .. second]);
			return (output.ToArray(), Convert.ToHexStringLower(hash));
		}
	}
}
