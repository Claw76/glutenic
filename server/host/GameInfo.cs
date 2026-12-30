using System.Text;
using Glutenic.Content;

namespace Glutenic.Host;

/// <summary>
/// The three changes that a server needs in gameinfo.gi. scripts/stage_gameinfo.py makes the same
/// ones for the Linux host, and the tests require the same bytes from both.
/// </summary>
internal static class GameInfo
{
	/// <summary>Lines that go between <c>Before</c> and <c>After</c>, which must occur once together.</summary>
	private sealed record Change(string Name, string Anchor, string Before, string Lines, string After, bool OneValue);

	private static readonly Change[] Changes =
	[
		new("the Deadworks search paths", "the line 'Game citadel' in SearchPaths", "",
			"\t\t\tGame\t\t\t\tcitadel/deadworks_mods\n"
			+ "\t\t\tMod\t\t\t\tcitadel\n"
			+ "\t\t\tWrite\t\t\t\tcitadel\n"
			+ "\t\t\taddonroot\t\t\tcitadel/deadworks_addons\n",
			"\t\t\tGame\t\t\t\tcitadel\n", OneValue: false),
		new("CreateListenSocketP2P 2", "the start of the NetworkSystem section", "\n\tNetworkSystem\n\t{\n",
			"\t\tCreateListenSocketP2P\t2\n", "", OneValue: true),
		new("net_p2p_listen_dedicated 1", "the start of the ConVars section", "\n\tConVars\n\t{\t \n",
			"\t\t\"net_p2p_listen_dedicated\"\t\"1\"\n", "", OneValue: true),
	];

	private const string Restore = "Nothing was changed. Mod managers often change this file. Let Steam verify the files of your own game, "
		+ "copy its game/citadel/gameinfo.gi into the server folder, then run setup again";

	private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

	/// <summary>The names of the changes that the file does not have completely.</summary>
	public static List<string> Missing(string text)
	{
		var lines = Lines(text);
		return [.. Changes.Where(change => !Lines(change.Lines).All(wanted => lines.Any(line => Has(line, wanted))))
			.Select(change => change.Name)];
	}

	/// <returns>The file with all three changes and CRLF line endings, or null if it has them already.</returns>
	public static byte[]? Patch(byte[] file)
	{
		string text;
		try
		{
			// Keeps a byte order mark, as Python does.
			text = Utf8.GetString(file);
		}
		catch (DecoderFallbackException ex)
		{
			throw new ContentException("gameinfo.gi is not UTF-8 text. Nothing was changed", ex);
		}

		var missing = Missing(text);
		if (missing.Count == 0)
			return null;
		// Do not guess what a half-edited file should look like.
		var lines = Lines(text);
		var traces = Changes.Where(change => Lines(change.Lines).Any(wanted =>
			lines.Any(line => change.OneValue ? line[0] == wanted[0] : Has(line, wanted)))).ToList();
		if (traces.Count > 0)
			throw new ContentException($"gameinfo.gi is partly changed. It has lines for {string.Join(" and ", traces.Select(change => change.Name))}, "
				+ $"but it lacks {string.Join(" and ", missing)}. {Restore}");

		text = text.Replace("\r\n", "\n");
		foreach (var change in Changes)
		{
			string anchor = change.Before + change.After;
			int found = text.Split(anchor).Length - 1;
			if (found != 1)
				throw new ContentException($"Unexpected gameinfo.gi: {change.Anchor} must occur once, not {found} times. {Restore}");
			text = text.Replace(anchor, change.Before + change.Lines + change.After);
		}
		return Utf8.GetBytes(text.Replace("\n", "\r\n"));
	}

	/// <summary>The words of every line that has any, without quotes.</summary>
	private static List<string[]> Lines(string text) =>
		[.. text.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
			.Select(word => word.Trim('"')).ToArray()).Where(words => words.Length > 0)];

	private static bool Has(string[] line, string[] wanted) => line.Take(wanted.Length).SequenceEqual(wanted);
}
