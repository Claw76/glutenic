using System.Globalization;
using System.Text.Json;

namespace Glutenic.Content;

/// <summary>
/// Implement this in a plugin to change game data. The host program creates the class
/// before Deadlock starts, so it needs a public constructor without parameters and must
/// not use the Deadworks API. The same game files must always give the same changes.
/// </summary>
public interface IContentDefinition
{
	void Define(ContentBuilder content);
}

/// <summary>Collects the content of all plugins and turns it into one recipe.</summary>
/// <param name="enabledMaps">The maps to put in the recipe, or null for none. See <see cref="MapSetting"/>.</param>
public sealed class ContentBuilder(GameFiles game, IReadOnlySet<string>? enabledMaps = null)
{
	private const string Abilities = "scripts/abilities.vdata_c";
	private readonly SortedDictionary<string, DataFile> _data = new(StringComparer.Ordinal);
	private readonly SortedDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
	private readonly SortedDictionary<string, MapFile> _maps = new(StringComparer.Ordinal);

	/// <summary>Finished files by game path.</summary>
	public IReadOnlyDictionary<string, byte[]> Files => _files;

	/// <summary>
	/// Add a compiled file for players, such as <c>panorama/scripts/my_mod.vjs_c</c>. It replaces
	/// a file of the same name. The server does not load it.
	/// </summary>
	public void File(string path, byte[] data)
	{
		Recipe.RequireAllowed(path, data: false);
		if (!_files.TryAdd(path, data))
			throw new ContentException($"Two plugins provide {path}");
	}

	/// <summary>
	/// Run a script in one of the game's layouts, such as <c>panorama/layout/hud_hideout.vxml_c</c>.
	/// Players get the host's copy of the layout with the script added.
	/// </summary>
	/// <param name="script">A file from <see cref="File"/>, such as <c>panorama/scripts/my_mod.vjs_c</c>.</param>
	public void LayoutScript(string layout, string script)
	{
		if (!_files.ContainsKey(script) || !script.EndsWith(".vjs_c", StringComparison.Ordinal))
			throw new ContentException($"{script} is not a script that was added");
		try
		{
			// Layouts name the compiled file without its "_c".
			File(layout, LayoutFile.AddScript(game.Read(layout), script[..^2]));
		}
		catch (ContentException ex)
		{
			throw new ContentException($"{layout}: {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Offer a large map that players download from its original page. It is only in the recipe
	/// if the host enabled it. Install it on the server yourself.
	/// </summary>
	public void Map(string name, MapFile map)
	{
		Recipe.RequireAllowedMap(name, map);
		if (!_maps.TryAdd(name, map))
			throw new ContentException($"Two plugins provide the map {name}");
	}

	/// <summary>A data file such as <c>scripts/heroes.vdata_c</c>, to read or change.</summary>
	public DataFile Data(string name)
	{
		if (!_data.TryGetValue(name, out var file))
			_data[name] = file = new DataFile(name, game.Read(name));
		return file;
	}

	/// <summary>Add an item. It starts as a copy of an existing one.</summary>
	public AbilityBuilder Item(string name, string from) => Clone(name, from, "EAbilityType_Item");

	/// <summary>Add a hero ability. It starts as a copy of an existing one.</summary>
	public AbilityBuilder Ability(string name, string from) => Clone(name, from, null);

	private AbilityBuilder Clone(string name, string from, string? type)
	{
		var file = Data(Abilities);
		var source = file.Root[from] ?? throw new ContentException($"{from} does not exist");
		bool isItem = source["m_eAbilityType"]?.Text == "EAbilityType_Item";
		if (isItem != (type != null))
			throw new ContentException($"{from} is {(isItem ? "an item" : "not an item")}");
		file.Copy([from], [name]);
		return new AbilityBuilder(file, name);
	}

	public Recipe Build()
	{
		var enabled = enabledMaps ?? new HashSet<string>();
		if (enabled.FirstOrDefault(name => !_maps.ContainsKey(name)) is { } unknown)
			throw new ContentException($"Unknown map '{unknown}' in {MapSetting.Variable}. "
				+ $"Available maps: {(_maps.Count == 0 ? "none" : string.Join(", ", _maps.Keys))}");
		var maps = new SortedDictionary<string, MapFile>(
			_maps.Where(map => enabled.Contains(map.Key)).ToDictionary(), StringComparer.Ordinal);
		var data = new SortedDictionary<string, DataChange>(StringComparer.Ordinal);
		foreach (var (name, file) in _data)
			if (file.Change() is { } change)
				data[name] = change;
		return new Recipe
		{
			Format = Recipe.CurrentFormat,
			GameBuild = game.Build, Data = data,
			Maps = maps.Count == 0 ? null : maps,
			Files = new(_files.ToDictionary(file => file.Key, file => new FileEntry(GameFiles.Hash(file.Value), file.Value.Length)),
				StringComparer.Ordinal),
		};
	}
}

/// <summary>A new item or ability.</summary>
public sealed class AbilityBuilder(DataFile file, string name)
{
	/// <summary>Set the base value of a property, such as <c>BonusHealth</c>.</summary>
	public AbilityBuilder Set(string property, object value)
	{
		file.Set([name, "m_mapAbilityProperties", property, "m_strValue"], value, mustExist: true);
		return this;
	}
}

/// <summary>
/// One of Valve's data files. Changes apply at once, so later reads see them.
/// A path lists member names and array positions.
/// </summary>
public sealed class DataFile
{
	private readonly byte[] _source;
	private readonly Kv3 _document;
	private readonly List<Operation> _operations = [];

	internal DataFile(string name, byte[] source)
	{
		Name = name;
		_source = source;
		_document = Kv3.Parse(ResourceFile.GetData(source));
	}

	public string Name { get; }
	public KvNode Root => _document.Root;

	/// <summary>Change a value, or add one to an existing object. A changed value keeps its type.</summary>
	public void Set(ReadOnlySpan<object> path, object value) => Set(path, value, mustExist: false);

	internal void Set(ReadOnlySpan<object> path, object value, bool mustExist)
	{
		string pointer = Operation.Pointer(path);
		var current = Operation.Find(Root, pointer);
		if (current == null && mustExist)
			throw new ContentException($"{Name}: {pointer} does not exist");
		// Valve stores the same field as text in one entry and as a number in the next.
		if (current?.Type == KvType.String && value is IConvertible and not (string or bool))
			value = Convert.ToString(value, CultureInfo.InvariantCulture)!;
		else if (current?.Number != null && value is string text
			&& decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
			value = number;
		Do(new SetOperation(pointer, JsonSerializer.SerializeToElement(value)));
	}

	/// <summary>Add a copy of a value to an existing object.</summary>
	public void Copy(ReadOnlySpan<object> from, ReadOnlySpan<object> to) =>
		Do(new CopyOperation(Operation.Pointer(from), Operation.Pointer(to)));

	public void Remove(ReadOnlySpan<object> path) => Do(new RemoveOperation(Operation.Pointer(path)));

	private void Do(Operation operation)
	{
		Recipe.RequireAllowed(Name, data: true);
		try
		{
			operation.Apply(Root);
		}
		catch (ContentException ex)
		{
			throw new ContentException($"{Name}: {ex.Message}", ex);
		}
		_operations.Add(operation);
	}

	internal DataChange? Change() => _operations.Count == 0 ? null
		: new DataChange(GameFiles.Hash(_source), _document.Write().Sha256, _operations);
}
