namespace PersonaBot;

/// <summary>Chooses which of the user's messages the chat arrows scroll to.</summary>
public static class TranscriptNavigation
{
    public static double? Target(IReadOnlyList<double> mine, double offset, bool previous, double margin = 8, double slack = 12)
    {
        ArgumentNullException.ThrowIfNull(mine);
        // A message already aligned at the top of the viewport counts as current.
        return previous
            ? mine.Where(y => y < offset - slack + margin).Select(y => (double?)y).LastOrDefault()
            : mine.Where(y => y > offset + slack).Select(y => (double?)y).FirstOrDefault();
    }
}
