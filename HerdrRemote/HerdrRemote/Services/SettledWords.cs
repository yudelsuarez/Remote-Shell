namespace HerdrRemote.Services;

// Keeps the words of a growing phrase still while it is transcribed again and again: a word two answers in a row give the
// same, with another word after it in both (the end of the audio may cut the last one), is fixed and no later answer changes
// it. Only the words after the fixed ones move. Words are compared by letters and digits, whatever their case and punctuation.
internal sealed class SettledWords
{
	private readonly List<string> _fixed = [];
	private string[] _open = [];

	// Takes the next answer and returns the phrase to show.
	public string Take(string answer)
	{
		string[] words = answer.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		string[] rest = words[After(words)..];
		int agreed = 0;
		while (agreed < rest.Length - 1 && agreed < _open.Length - 1 && Same(rest[agreed], _open[agreed])) { agreed++; }
		_fixed.AddRange(rest.AsSpan(0, agreed));
		_open = rest[agreed..];
		// The mark that ends an answer changes with the next one ("hacer el...", "hacer el."), so it is not shown.
		return string.Join(' ', [.. _fixed, .. _open]).TrimEnd('.', ',', '…', '?', '!');
	}

	public void Clear()
	{
		_fixed.Clear();
		_open = [];
	}

	// Where the fixed words end in an answer, which may have added, dropped or changed some of them: the start of the answer
	// that takes the fewest word changes to become the fixed words, the longest one when several take the same.
	private int After(string[] words)
	{
		int[] changes = [.. Enumerable.Range(0, words.Length + 1)];
		for (int row = 1; row <= _fixed.Count; row++)
		{
			int diagonal = changes[0];
			changes[0] = row;
			for (int column = 1; column <= words.Length; column++)
			{
				int above = changes[column];
				changes[column] = Math.Min(Math.Min(above, changes[column - 1]) + 1, diagonal + (Same(_fixed[row - 1], words[column - 1]) ? 0 : 1));
				diagonal = above;
			}
		}
		return _fixed.Count == 0 ? 0 : Array.LastIndexOf(changes, changes.Min());
	}

	private static bool Same(string a, string b)
	{
		return a.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).SequenceEqual(b.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));
	}
}
