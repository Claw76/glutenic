/// <summary>
/// Invites look like GLTN-XXXX-XXXX-XXXX-X: the 12-character OpenTunnel ID and a check
/// character. It catches any single wrong character and any two swapped ones.
/// </summary>
internal static class Invite
{
	private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
	private const int IdLength = 12;

	public static string Encode(string tunnelId)
	{
		if (tunnelId.Length != IdLength)
			throw new FormatException("Unexpected tunnel ID");
		string code = (tunnelId + Check(tunnelId)).ToUpperInvariant();
		return $"GLTN-{code[..4]}-{code[4..8]}-{code[8..12]}-{code[12..]}";
	}

	/// <summary>Weigh each character by a power of 2 in the field GF(32) with x^5 + x^2 + 1.</summary>
	private static char Check(string id)
	{
		int check = 0;
		foreach (char letter in id)
		{
			int value = Alphabet.IndexOf(letter);
			if (value < 0)
				throw new FormatException("Unexpected tunnel ID");
			check <<= 1;
			if (check >= 32)
				check ^= 0b100101;
			check ^= value;
		}
		// Without this step the last character and the check character could be swapped unnoticed.
		check <<= 1;
		return Alphabet[check >= 32 ? check ^ 0b100101 : check];
	}
}
