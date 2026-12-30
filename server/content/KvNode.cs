using System.Globalization;

namespace Glutenic.Content;

/// <summary>Wire types of binary KV3. Constants such as <see cref="True"/> store no value.</summary>
public enum KvType : byte
{
	Null = 1, Bool = 2, Int64 = 3, UInt64 = 4, Double = 5, String = 6, Array = 8, Object = 9,
	/// <summary>Items share one type. The three kinds differ only in how they are stored.</summary>
	TypedArray = 10, Int32 = 11, UInt32 = 12, True = 13, False = 14, Int64Zero = 15, Int64One = 16,
	DoubleZero = 17, DoubleOne = 18, Float = 19, Int16 = 20, UInt16 = 21, SByte = 22, Byte = 23,
	TypedArrayShort = 24, TypedArrayAux = 25,
}

/// <summary>A value in Valve's data. It keeps its wire type, so a file round-trips without loss.</summary>
public sealed class KvNode
{
	internal KvNode(KvType type, object? value = null, byte flag = 0)
	{
		Type = type;
		Flag = flag;
		Value = type switch
		{
			KvType.Object => value ?? new List<KeyValuePair<string, KvNode>>(),
			_ when IsArrayType(type) => value ?? new List<KvNode>(),
			_ => value,
		};
	}

	public KvType Type { get; internal set; }
	/// <summary>Marks strings that name a resource, sound and so on.</summary>
	public byte Flag { get; }
	internal KvType ItemType { get; init; }
	internal byte ItemFlag { get; init; }
	internal object? Value { get; set; }

	private static bool IsArrayType(KvType type) =>
		type is KvType.Array or KvType.TypedArray or KvType.TypedArrayShort or KvType.TypedArrayAux;

	public bool IsObject => Type == KvType.Object;
	public bool IsArray => IsArrayType(Type);
	internal bool IsTypedArray => IsArray && Type != KvType.Array;

	internal List<KeyValuePair<string, KvNode>> MemberList => IsObject
		? (List<KeyValuePair<string, KvNode>>)Value! : throw new ContentException($"Expected an object, found {Type}");
	internal List<KvNode> ItemList => IsArray
		? (List<KvNode>)Value! : throw new ContentException($"Expected an array, found {Type}");

	/// <summary>Members of an object, in file order. Empty for anything else.</summary>
	public IEnumerable<KeyValuePair<string, KvNode>> Members => IsObject ? MemberList : [];
	/// <summary>Items of an array. Empty for anything else.</summary>
	public IReadOnlyList<KvNode> Items => IsArray ? ItemList : [];

	/// <summary>The member with this name, or null.</summary>
	public KvNode? this[string name]
	{
		get
		{
			foreach (var member in Members)
				if (member.Key == name)
					return member.Value;
			return null;
		}
	}

	/// <summary>The text, or null when the value is not a string.</summary>
	public string? Text => Value as string;

	/// <summary>The number, or null when the value is not one.</summary>
	public double? Number => Type switch
	{
		KvType.Int64Zero or KvType.DoubleZero => 0,
		KvType.Int64One or KvType.DoubleOne => 1,
		KvType.Bool => null,
		_ when Value is IConvertible and not string => Convert.ToDouble(Value, CultureInfo.InvariantCulture),
		_ => null,
	};

	/// <summary>Whether Valve means "true". They write it as a boolean, a number or text.</summary>
	public bool IsTrue => Type == KvType.True || Value is true or "true" or "1" || Number == 1;

	/// <summary>Whether this is null, false, zero, or an empty string, array or object.</summary>
	public bool IsEmpty => Type is KvType.Null or KvType.False || Value is false or "" || Number == 0
		|| (IsObject && MemberList.Count == 0) || (IsArray && ItemList.Count == 0);

	internal KvNode Clone() => new(Type, Value switch
	{
		List<KeyValuePair<string, KvNode>> members =>
			members.ConvertAll(member => KeyValuePair.Create(member.Key, member.Value.Clone())),
		List<KvNode> items => items.ConvertAll(item => item.Clone()),
		_ => Value,
	}, Flag)
	{ ItemType = ItemType, ItemFlag = ItemFlag };
}
