using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class PresetFile
{
	public int Schema { get; set; }
	public Dictionary<string, SavedSettings> Presets { get; set; } = [];
}

// Source generation keeps plugin types out of the shared reflection caches, as in HotReload.
// Unknown properties are refused, so that an older plugin never drops them from a newer file.
[JsonSourceGenerationOptions(WriteIndented = true, IgnoreReadOnlyProperties = true, UseStringEnumConverter = true,
	RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PresetFile))]
internal sealed partial class PresetFileJson : JsonSerializerContext;

/// <summary>
/// Named lobby settings in one JSON file. Every call reads the file again, so nothing is loaded
/// at startup. A file this version cannot read is never overwritten.
/// </summary>
internal sealed class PresetStore(string path)
{
	public const int MaxPresets = 20;
	public const int MaxNameLength = 24;
	private const int Schema = 1;

	private bool _reported;

	/// <summary>Names are only keys in the file, never a part of a path.</summary>
	public static bool TryParseName(string raw, out string name)
	{
		name = raw.ToLowerInvariant();
		return name.Length is > 0 and <= MaxNameLength
			&& name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
	}

	public bool TryList(out List<string> names, out string error)
	{
		bool ok = TryRead(out var file, out error);
		names = [.. file.Presets.Keys.Order(StringComparer.Ordinal)];
		return ok;
	}

	public bool TryGet(string name, out SavedSettings preset, out string error)
	{
		preset = new();
		return TryFind(name, out var file, out error) && file.Presets.TryGetValue(name, out preset!);
	}

	public bool TrySave(string name, SavedSettings preset, out string message)
	{
		if (!TryRead(out var file, out message))
			return false;
		bool replaced = file.Presets.ContainsKey(name);
		if (!replaced && file.Presets.Count >= MaxPresets)
		{
			message = $"There are already {MaxPresets} presets. Delete one first.";
			return false;
		}
		file.Presets[name] = preset;
		if (!TryWrite(file, out message))
			return false;
		message = $"{(replaced ? "Replaced" : "Saved")} preset '{name}'.";
		return true;
	}

	public bool TryDelete(string name, out string message)
	{
		if (!TryFind(name, out var file, out message))
			return false;
		file.Presets.Remove(name);
		if (!TryWrite(file, out message))
			return false;
		message = $"Deleted preset '{name}'.";
		return true;
	}

	private bool TryFind(string name, out PresetFile file, out string error)
	{
		if (!TryRead(out file, out error))
			return false;
		error = $"There is no preset '{name}'. See /preset list.";
		return file.Presets.ContainsKey(name);
	}

	private bool TryRead(out PresetFile file, out string error)
	{
		file = new();
		error = "";
		try
		{
			var read = JsonSerializer.Deserialize(File.ReadAllText(path), PresetFileJson.Default.PresetFile);
			if (read is { Schema: Schema } && read.Presets.All(p => p.Value != null && TryParseName(p.Key, out string name) && name == p.Key))
			{
				file = read;
				_reported = false;
				return true;
			}
			error = read?.Schema > Schema ? "The preset file is from a newer version. It was left unchanged."
				: "The preset file is damaged. It was left unchanged.";
		}
		catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
		{
			_reported = false;
			return true;
		}
		catch (JsonException)
		{
			error = "The preset file is damaged or from a newer version. It was left unchanged.";
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			error = $"The preset file cannot be read ({ex.GetType().Name}).";
		}
		if (!_reported)
			Console.WriteLine($"[Presets] {error} File: {path}");
		_reported = true;
		return false;
	}

	/// <summary>Replaces the file in one step, so a crash leaves the old or the new one.</summary>
	private bool TryWrite(PresetFile file, out string error)
	{
		file.Schema = Schema;
		string staged = path + ".tmp";
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			using (var stream = File.Create(staged))
			{
				JsonSerializer.Serialize(stream, file, PresetFileJson.Default.PresetFile);
				stream.Flush(flushToDisk: true);
			}
			File.Move(staged, path, overwrite: true);
			error = "";
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			error = $"The preset file could not be written ({ex.GetType().Name}). Nothing changed.";
			Console.WriteLine($"[Presets] {error} File: {path}");
			return false;
		}
	}
}
