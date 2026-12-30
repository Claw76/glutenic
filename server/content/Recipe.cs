using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Glutenic.Content;

/// <summary>
/// The changes a server makes to Valve's files. It holds results only, so both sides
/// can apply it to their own game files.
/// </summary>
public sealed partial record Recipe
{
	public const int CurrentFormat = 1;

	private static readonly JsonSerializerOptions Json = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		AllowDuplicateProperties = false,
		RespectRequiredConstructorParameters = true,
		RespectNullableAnnotations = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	[GeneratedRegex(@"^scripts/([a-z0-9_]+/)*[a-z0-9_]+\.vdata_c\z")]
	private static partial Regex AllowedData { get; }

	// Compiled assets only. Data files are left out, because they must go through operations.
	[GeneratedRegex(@"^(panorama|materials|models|particles|soundevents|sounds)/([a-z0-9_]+/)*[a-z0-9_]+\.(vjs|vxml|vcss|vsvg|vtex|vmat|vmdl|vpcf|vsnd|vsndevts)_c\z")]
	private static partial Regex AllowedFile { get; }

	[GeneratedRegex(@"^[a-z0-9_]{1,32}\z")]
	private static partial Regex AllowedMap { get; }

	// The launcher downloads maps from this page only, so servers cannot point it elsewhere.
	[GeneratedRegex(@"^https://gamebanana\.com/dl/[0-9]+\z")]
	private static partial Regex MapPage { get; }

	public required int Format { get; init; }
	public required int GameBuild { get; init; }
	/// <summary>The Deadworks client files that <see cref="Files"/> are added to. Only older servers used this.</summary>
	public BootstrapPin? Base { get; init; }
	/// <summary>Finished files by game path. The server offers each one under its hash.</summary>
	public required SortedDictionary<string, FileEntry> Files { get; init; }
	/// <summary>Large maps by name. Players download them from their original page.</summary>
	public SortedDictionary<string, MapFile>? Maps { get; init; }
	public required SortedDictionary<string, DataChange> Data { get; init; }

	public string ToJson() => JsonSerializer.Serialize(this, Json);

	public static Recipe FromJson(string json)
	{
		try
		{
			var recipe = JsonSerializer.Deserialize<Recipe>(json, Json)
				?? throw new ContentException("The recipe is empty");
			return recipe.Format == CurrentFormat ? recipe
				: throw new ContentException($"Recipe format {recipe.Format} is not supported");
		}
		catch (JsonException ex)
		{
			throw new ContentException($"Invalid recipe: {ex.Message}", ex);
		}
	}

	internal static void RequireAllowed(string file, bool data)
	{
		if (!(data ? AllowedData : AllowedFile).IsMatch(file))
			throw new ContentException($"Content may not change {file}");
	}

	internal static void RequireAllowedMap(string name, MapFile map)
	{
		if (!AllowedMap.IsMatch(name) || !MapPage.IsMatch(map.Url) || map.Size <= 0 || map.ArchiveSize <= 0)
			throw new ContentException($"Content may not add the map {name}");
	}

	/// <summary>Return the merged data files. Throws unless every hash matches.</summary>
	public Dictionary<string, byte[]> Apply(GameFiles game)
	{
		if (game.Build != GameBuild)
			throw new ContentException($"The recipe is for Deadlock build {GameBuild}, but {game.Build} is installed");
		var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
		foreach (var (name, change) in Data)
		{
			RequireAllowed(name, data: true);
			var source = game.Read(name);
			if (GameFiles.Hash(source) != change.SourceSha256)
				throw new ContentException($"{name} differs from the file the recipe was made for");
			var document = Kv3.Parse(ResourceFile.GetData(source));
			foreach (var operation in change.Ops)
				operation.Apply(document.Root);
			var (data, hash) = document.Write();
			if (hash != change.MergedSha256)
				throw new ContentException($"{name} did not merge to the expected result");
			files[name] = ResourceFile.ReplaceData(source, data);
		}
		return files;
	}
}

/// <summary>A published version of the Deadworks client files, with the hash of the unpacked VPK.</summary>
public sealed record BootstrapPin(int Version, string Sha256);

public sealed record FileEntry(string Sha256, int Size);

/// <param name="Url">A GameBanana download, <c>https://gamebanana.com/dl/&lt;file ID&gt;</c>.</param>
/// <param name="ArchiveSha256">Hash of the downloaded archive.</param>
/// <param name="Sha256">Hash of the map's VPK inside the archive.</param>
public sealed record MapFile(string Version, string Url,
	[property: JsonPropertyName("archive_sha256")] string ArchiveSha256, long ArchiveSize, string Sha256, long Size);

/// <param name="SourceSha256">Hash of Valve's file, as stored in the game.</param>
/// <param name="MergedSha256">Hash of the merged data before compression.</param>
public sealed record DataChange(
	[property: JsonPropertyName("source_sha256")] string SourceSha256,
	[property: JsonPropertyName("merged_sha256")] string MergedSha256,
	List<Operation> Ops);

/// <summary>One change to a data file. Paths are JSON Pointers (RFC 6901).</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "op")]
[JsonDerivedType(typeof(SetOperation), "set")]
[JsonDerivedType(typeof(CopyOperation), "copy")]
[JsonDerivedType(typeof(RemoveOperation), "remove")]
public abstract record Operation(string Path)
{
	internal abstract void Apply(KvNode root);

	internal static string Pointer(params ReadOnlySpan<object> path)
	{
		var text = new System.Text.StringBuilder();
		foreach (var part in path)
			text.Append('/').Append(Convert.ToString(part, CultureInfo.InvariantCulture)!
				.Replace("~", "~0").Replace("/", "~1"));
		return text.ToString();
	}

	internal static KvNode? Find(KvNode root, string path)
	{
		if (path.Length == 0)
			return root;
		var (parent, name) = Split(root, path);
		return parent.IsArray
			? Index(parent, name) is >= 0 and var index ? parent.ItemList[index] : null
			: parent[name];
	}

	/// <summary>The container that a path points into, and the last part of the path.</summary>
	private protected static (KvNode Parent, string Name) Split(KvNode root, string path)
	{
		if (!path.StartsWith('/'))
			throw new ContentException($"Invalid path '{path}'");
		int last = path.LastIndexOf('/');
		var parent = Find(root, path[..last]);
		if (parent is not ({ IsObject: true } or { IsArray: true }))
			throw new ContentException($"{path[..last]} does not exist or holds no values");
		return (parent, path[(last + 1)..].Replace("~1", "/").Replace("~0", "~"));
	}

	private protected static int Index(KvNode array, string name) =>
		int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
		&& (name == "0" || name[0] != '0') && index < array.ItemList.Count ? index : -1;
}

/// <summary>Change a value, or add one to an object. A changed value keeps its type.</summary>
public sealed record SetOperation(string Path, JsonElement Value) : Operation(Path)
{
	internal override void Apply(KvNode root)
	{
		if (Find(root, Path) is { } node)
		{
			var parent = Split(root, Path).Parent;
			var (type, value) = Convert(node, Path);
			if (parent.IsTypedArray && type != node.Type)
				throw new ContentException($"{Path} is in an array that cannot hold this value");
			node.Type = type;
			node.Value = value;
			return;
		}
		var (target, name) = Split(root, Path);
		if (!target.IsObject)
			throw new ContentException($"{Path} does not exist");
		target.MemberList.Add(new(name, Create(Value)));
	}

	private (KvType, object?) Convert(KvNode node, string path)
	{
		bool whole = Value.ValueKind == JsonValueKind.Number && IsWhole(Value);
		switch (node.Type, Value.ValueKind)
		{
			case (KvType.Null, _) when Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array):
				var created = Create(Value);
				return (created.Type, created.Value);
			case (KvType.String, JsonValueKind.String):
				return (KvType.String, Value.GetString());
			case (KvType.True or KvType.False, JsonValueKind.True or JsonValueKind.False):
				return (Value.GetBoolean() ? KvType.True : KvType.False, null);
			case (KvType.Bool, JsonValueKind.True or JsonValueKind.False):
				return (KvType.Bool, Value.GetBoolean());
			case (KvType.Double or KvType.DoubleZero or KvType.DoubleOne, JsonValueKind.Number):
				return Compact(node.Type, Double(Value));
			case (KvType.Float, JsonValueKind.Number):
				float single = (float)Double(Value);
				return float.IsFinite(single) ? (KvType.Float, single) : throw OutOfRange();
			case (KvType.Int64Zero or KvType.Int64One, JsonValueKind.Number) when whole:
				return Compact(Value.TryGetInt64(out long number) ? number : throw OutOfRange());
			case (KvType.Int64, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetInt64(out long i64) ? i64 : throw OutOfRange());
			case (KvType.UInt64, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetUInt64(out ulong u64) ? u64 : throw OutOfRange());
			case (KvType.Int32, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetInt32(out int i32) ? i32 : throw OutOfRange());
			case (KvType.UInt32, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetUInt32(out uint u32) ? u32 : throw OutOfRange());
			case (KvType.Int16, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetInt16(out short i16) ? i16 : throw OutOfRange());
			case (KvType.UInt16, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetUInt16(out ushort u16) ? u16 : throw OutOfRange());
			case (KvType.SByte, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetSByte(out sbyte i8) ? i8 : throw OutOfRange());
			case (KvType.Byte, JsonValueKind.Number) when whole:
				return (node.Type, Value.TryGetByte(out byte u8) ? u8 : throw OutOfRange());
			default:
				throw new ContentException($"{path} is {node.Type} and cannot become {Value.GetRawText()}");
		}

		ContentException OutOfRange() => new($"{path} is {node.Type}, which cannot hold {Value.GetRawText()}");
	}

	private static bool IsWhole(JsonElement value) => value.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') < 0;

	private static double Double(JsonElement value) =>
		value.TryGetDouble(out double number) && double.IsFinite(number)
			? number : throw new ContentException($"{value.GetRawText()} is out of range");

	private static (KvType, object?) Compact(long value) => value switch
	{
		0 => (KvType.Int64Zero, null),
		1 => (KvType.Int64One, null),
		_ => (KvType.Int64, value),
	};

	/// <summary>A stored double keeps its bytes. Only constants change type, and only if they must.</summary>
	private static (KvType, object?) Compact(KvType type, double value) => (type, value) switch
	{
		(KvType.Double, _) => (KvType.Double, value),
		(_, 0) => (KvType.DoubleZero, null),
		(_, 1) => (KvType.DoubleOne, null),
		_ => (KvType.Double, value),
	};

	private static KvNode Create(JsonElement value)
	{
		switch (value.ValueKind)
		{
			case JsonValueKind.String:
				return new KvNode(KvType.String, value.GetString());
			case JsonValueKind.True:
				return new KvNode(KvType.True);
			case JsonValueKind.False:
				return new KvNode(KvType.False);
			case JsonValueKind.Null:
				return new KvNode(KvType.Null);
			case JsonValueKind.Object:
				return new KvNode(KvType.Object, value.EnumerateObject()
					.Select(member => KeyValuePair.Create(member.Name, Create(member.Value))).ToList());
			case JsonValueKind.Array:
				return new KvNode(KvType.Array, value.EnumerateArray().Select(Create).ToList());
			case JsonValueKind.Number when IsWhole(value):
				var (type, number) = Compact(value.TryGetInt64(out long whole)
					? whole : throw new ContentException($"{value.GetRawText()} is out of range"));
				return new KvNode(type, number);
			case JsonValueKind.Number:
				var (real, bits) = Compact(KvType.DoubleZero, Double(value));
				return new KvNode(real, bits);
			default:
				throw new ContentException("A set operation needs a value");
		}
	}
}

/// <summary>Add an independent copy of a value to an object, under a new name.</summary>
public sealed record CopyOperation(string From, string Path) : Operation(Path)
{
	internal override void Apply(KvNode root)
	{
		var source = Find(root, From) ?? throw new ContentException($"{From} does not exist");
		var (target, name) = Split(root, Path);
		if (!target.IsObject || target[name] != null)
			throw new ContentException($"{Path} already exists or cannot be added");
		target.MemberList.Add(new(name, source.Clone()));
	}
}

/// <summary>Delete a value from an object or array.</summary>
public sealed record RemoveOperation(string Path) : Operation(Path)
{
	internal override void Apply(KvNode root)
	{
		var (parent, name) = Split(root, Path);
		int index = parent.IsArray ? Index(parent, name) : parent.MemberList.FindIndex(member => member.Key == name);
		if (index < 0)
			throw new ContentException($"{Path} does not exist");
		if (parent.IsArray)
			parent.ItemList.RemoveAt(index);
		else
			parent.MemberList.RemoveAt(index);
	}
}
