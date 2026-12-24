using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using DeadworksManaged.Api.UI;

internal static class UiTree
{
	public static IEnumerable<UINode> Nodes(UINode node) => node.Children.SelectMany(Nodes).Prepend(node);

	public static bool HasId(UINode node, string id) => Nodes(node).Any(n => n.Id == id);

	public static bool HasButton(UINode node, string id) => Nodes(node).OfType<UIButton>().Any(b => b.Id == id);

	public static bool HasText(UINode node, string text) => Nodes(node).Any(n =>
		(n is UILabel label && label.Text.Contains(text)) || (n is UIButton button && button.Text.Contains(text)));

	public static void CheckWireBudget(UINode tree, string label)
	{
		// The pinned SDK only exposes its encoder internally. Exercise its real
		// escape/chunk logic without sending messages to a running client.
		static object Call(string type, string method, params object[] args) =>
			typeof(UINode).Assembly.GetType($"DeadworksManaged.Api.UI.{type}", true)
				.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args);
		var encoded = (string)Call("UIPanel", "EncodeBuildPayload", tree);
		var build = (string)Call("UIWire", "EncodeBuild", LobbyUi.LobbyPanelId, encoded);
		var frames = (List<string>)Call("UIWire", "Chunk", build, 'a');
		if (frames.Count == 0 || frames.Max(Encoding.UTF8.GetByteCount) >= 4000)
			throw new Exception($"{label}: every frame must stay under the client's 4000-byte caption buffer");
	}
}
