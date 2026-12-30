using System.Reflection;
using System.Text.Json;
using Glutenic.Content;

/// <summary>
/// The Deadworks client files with our lobby and shop scripts, and the maps a host can enable.
/// scripts/client_files.py compiles the files, and the project embeds them, so hosts do not need
/// the build tools.
/// </summary>
public sealed class ClientContent : IContentDefinition
{
	public void Define(ContentBuilder content)
	{
		var plugin = Assembly.GetExecutingAssembly();
		using (var stream = plugin.GetManifestResourceStream("compat.json")!)
		using (var compat = JsonDocument.Parse(stream))
		{
			var pins = compat.RootElement;
			foreach (var map in pins.GetProperty("maps").EnumerateObject())
			{
				string Text(string name) => map.Value.GetProperty(name).GetString()!;
				long Size(string name) => map.Value.GetProperty(name).GetInt64();
				content.Map(map.Name, new MapFile(Text("version"),
					$"https://gamebanana.com/dl/{Size("archive_file_id")}",
					Text("archive_sha256"), Size("archive_size_bytes"), Text("client_vpk_sha256"), Size("client_vpk_size")));
			}
		}

		var names = plugin.GetManifestResourceNames().Where(name => name.StartsWith("client/")).ToList();
		if (names.Count == 0)
			throw new ContentException("The plugin was built without its client files. Run mise run build");
		foreach (string name in names)
		{
			using var stream = plugin.GetManifestResourceStream(name)!;
			var data = new byte[stream.Length];
			stream.ReadExactly(data);
			content.File(name["client/".Length..].Replace('\\', '/'), data);
		}
		// Deadworks ships changed copies of these two layouts. They are Valve's, so we change the host's own.
		content.LayoutScript("panorama/layout/hud_hideout.vxml_c", "panorama/scripts/dw_bootstrap.vjs_c");
		content.LayoutScript("panorama/layout/citadel_db_page_play.vxml_c", "panorama/scripts/dw_serverbrowser.vjs_c");
	}
}
