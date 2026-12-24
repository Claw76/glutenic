using System.Reflection;
using System.Runtime.Loader;
using Glutenic.Content;

namespace Glutenic.Host;

/// <summary>Finds content definitions in plugin DLLs without starting Deadworks.</summary>
internal static class PluginContent
{
	/// <param name="plugins">The plugin folder.</param>
	/// <param name="sdk">The folder with the Deadworks assemblies that plugins reference.</param>
	/// <returns>The definitions, and the build ID of every plugin.</returns>
	public static (List<IContentDefinition> Definitions, List<Guid> Ids) Load(string plugins, string sdk)
	{
		if (!Directory.Exists(plugins))
			throw new ContentException($"Plugin folder {plugins} does not exist");
		var definitions = new List<IContentDefinition>();
		var ids = new List<Guid>();
		foreach (string path in Directory.GetFiles(plugins, "*.dll").Order(StringComparer.Ordinal))
		{
			if (!IsManaged(path) || AssemblyLoadContext.Default.Assemblies.Any(shared => IsNamed(shared, path)))
				continue;
			try
			{
				var plugin = new PluginContext(path, sdk).LoadPlugin();
				ids.Add(plugin.ManifestModule.ModuleVersionId);
				definitions.AddRange(plugin.GetTypes()
					.Where(type => type is { IsAbstract: false, IsInterface: false } && type.IsAssignableTo(typeof(IContentDefinition)))
					.OrderBy(type => type.FullName, StringComparer.Ordinal)
					.Select(type => (IContentDefinition)Activator.CreateInstance(type)!));
			}
			catch (Exception ex) when (ex is ReflectionTypeLoadException or IOException or BadImageFormatException
				or MissingMethodException or TargetInvocationException or TypeLoadException)
			{
				string reason = (ex as ReflectionTypeLoadException)?.LoaderExceptions.FirstOrDefault()?.Message
					?? ex.InnerException?.Message ?? ex.Message;
				throw new ContentException($"Cannot load {Path.GetFileName(path)}: {reason}", ex);
			}
		}
		return (definitions, ids);
	}

	private static bool IsNamed(Assembly assembly, string path) =>
		string.Equals(assembly.GetName().Name, Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase);

	private static bool IsManaged(string path)
	{
		try
		{
			AssemblyName.GetAssemblyName(path);
			return true;
		}
		catch (BadImageFormatException)
		{
			return false;
		}
	}

	private sealed class PluginContext(string plugin, string sdk) : AssemblyLoadContext(Path.GetFileName(plugin))
	{
		private readonly AssemblyDependencyResolver _resolver = new(plugin);

		// Load from memory: the server loads the same files later and may replace them.
		private Assembly LoadFile(string path) => LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));

		public Assembly LoadPlugin() => LoadFile(plugin);

		protected override Assembly? Load(AssemblyName name)
		{
			// The plugin must see our IContentDefinition, not a second copy of it.
			if (name.Name == typeof(IContentDefinition).Assembly.GetName().Name)
				return typeof(IContentDefinition).Assembly;
			string path = Path.Combine(sdk, name.Name + ".dll");
			if (File.Exists(path))
				return LoadFile(path);
			return _resolver.ResolveAssemblyToPath(name) is { } local ? LoadFile(local) : null;
		}
	}
}
