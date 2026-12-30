namespace Glutenic.Content;

/// <summary>Changes a compiled Panorama layout such as <c>hud_hideout.vxml_c</c>.</summary>
internal static class LayoutFile
{
	/// <summary>Add what the compiler makes of a <c>&lt;scripts&gt;</c> element with one include.</summary>
	public static byte[] AddScript(byte[] file, string script)
	{
		var document = Kv3.Parse(ResourceFile.GetData(file, ResourceFile.Layout));
		var root = document.Root["m_AST"]?["m_pRoot"];
		if (root?["eType"]?.Text != "ROOT" || root["vecChildren"] is not { IsArray: true } children)
			throw new ContentException("Unknown layout structure");
		if (children.Items.Any(child => child["eType"]?.Text == "SCRIPTS"))
			throw new ContentException("The layout already has scripts");
		children.ItemList.Insert(0, Element("SCRIPTS", ("child", Element("INCLUDE",
			("child", Element("REFERENCE_COMPILED", ("name", new KvNode(KvType.String, script))))))));
		return ResourceFile.ReplaceData(file, document.Write().Data, ResourceFile.Layout);
	}

	private static KvNode Element(string type, (string Name, KvNode Value) member) =>
		new(KvType.Object, new List<KeyValuePair<string, KvNode>>
		{
			new("eType", new KvNode(KvType.String, type)),
			new(member.Name, member.Value),
		});
}
