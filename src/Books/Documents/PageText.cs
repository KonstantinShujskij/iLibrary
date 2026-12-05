namespace Books.Documents;

/// <summary>
/// A word of a page's text layer (the OCR text hidden under a scan, or the text of a PDF).
/// Bounds are fractions of the page size with the origin at the top left.
/// <paramref name="Paragraph"/> is -1 when the format does not say where paragraphs are.
/// </summary>
public readonly record struct TextWord(string Text, double Left, double Top, double Right, double Bottom, int Line, int Paragraph = -1);

/// <summary>The words of one page in reading order.</summary>
public sealed class PageText(IReadOnlyList<TextWord> words)
{
    public static PageText Empty { get; } = new([]);

    public IReadOnlyList<TextWord> Words { get; } = words;

    public bool IsEmpty => Words.Count == 0;

    /// <summary>Index of the word under or nearest to a point given in page fractions; -1 without text.</summary>
    public int NearestWord(double x, double y)
    {
        int best = -1;
        double bestScore = double.MaxValue;
        for (int i = 0; i < Words.Count; i++)
        {
            var w = Words[i];
            double dx = x < w.Left ? w.Left - x : x > w.Right ? x - w.Right : 0;
            double dy = y < w.Top ? w.Top - y : y > w.Bottom ? y - w.Bottom : 0;
            double score = dx + dy * 3; // staying on the same line matters more than horizontal distance
            if (score < bestScore)
            {
                best = i;
                bestScore = score;
            }
        }
        return best;
    }

    /// <summary>
    /// The word a selection reaches at a point: above all the text it is the first word, below it
    /// the last, so dragging into a margin takes in the rest of the page.
    /// </summary>
    public int WordAt(double x, double y)
    {
        if (IsEmpty)
            return -1;
        if (y < Words.Min(w => w.Top))
            return 0;
        if (y > Words.Max(w => w.Bottom))
            return Words.Count - 1;
        return NearestWord(x, y);
    }

    /// <summary>
    /// Whether a point (page fractions) is on text, for the text cursor. A little slack around each
    /// word keeps the cursor from flickering in the gaps between words.
    /// </summary>
    public bool IsOnWord(double x, double y)
    {
        const double SlackX = 0.008, SlackY = 0.003;
        foreach (var w in Words)
        {
            if (x >= w.Left - SlackX && x <= w.Right + SlackX && y >= w.Top - SlackY && y <= w.Bottom + SlackY)
                return true;
        }
        return false;
    }
}
