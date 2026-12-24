namespace Glutenic.Content;

/// <summary>Content, a recipe or a game file is not usable. The message is meant for the host.</summary>
public sealed class ContentException(string message, Exception? inner = null) : Exception(message, inner);
