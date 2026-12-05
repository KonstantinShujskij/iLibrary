using System.Text;

namespace Books.Documents;

/// <summary>A word on a page; ordered by page, then by reading order on the page.</summary>
public readonly record struct TextPosition(int Page, int Word) : IComparable<TextPosition>
{
    public int CompareTo(TextPosition other) =>
        Page != other.Page ? Page.CompareTo(other.Page) : Word.CompareTo(other.Word);
}

/// <summary>
/// Selected text that may span pages: from where the drag started (anchor) to where it is now (focus),
/// in either direction.
/// </summary>
public sealed class TextSelection(TextPosition anchor)
{
    // Line endings shorter than this (in page widths) than the longest line mark a paragraph end.
    private const double ParagraphEndGap = 0.08;

    public TextPosition Anchor { get; } = anchor;

    public TextPosition Focus { get; set; } = anchor;

    public TextPosition Start => Anchor.CompareTo(Focus) <= 0 ? Anchor : Focus;

    public TextPosition End => Anchor.CompareTo(Focus) <= 0 ? Focus : Anchor;

    /// <summary>The selected word range on a page, or null when the page is outside the selection.</summary>
    public (int From, int To)? RangeOn(int page, int wordCount)
    {
        if (wordCount == 0 || page < Start.Page || page > End.Page)
            return null;
        int from = page == Start.Page ? Start.Word : 0;
        int to = page == End.Page ? Math.Min(End.Word, wordCount - 1) : wordCount - 1;
        return from <= to ? (from, to) : null;
    }

    /// <summary>
    /// Highlight rectangles (page fractions) for the selection on a page: one per line,
    /// so a selection reads as a band of text rather than a row of separate words.
    /// </summary>
    public IReadOnlyList<(double Left, double Top, double Right, double Bottom)> Highlights(int page, PageText text)
    {
        var result = new List<(double, double, double, double)>();
        if (TextRangeOn(page, text) is not var (from, to))
            return result;

        var words = text.Words;
        int i = from;
        while (i <= to)
        {
            var first = words[i];
            double left = first.Left, top = first.Top, right = first.Right, bottom = first.Bottom;
            int j = i + 1;
            while (j <= to && words[j].Line == first.Line)
            {
                left = Math.Min(left, words[j].Left);
                top = Math.Min(top, words[j].Top);
                right = Math.Max(right, words[j].Right);
                bottom = Math.Max(bottom, words[j].Bottom);
                j++;
            }
            result.Add((left, top, right, bottom));
            i = j;
        }
        return result;
    }

    /// <summary>
    /// The selected text as it should be pasted: printed lines flow together again, words split by a
    /// hyphen at a line end are joined, and paragraphs stay separate.
    /// </summary>
    /// <param name="pages">Text of every page from <see cref="Start"/> to <see cref="End"/>.</param>
    public string Text(Func<int, PageText> pages)
    {
        var builder = new StringBuilder();
        TextWord? previous = null;
        bool previousEndsParagraph = false;

        for (int page = Start.Page; page <= End.Page; page++)
        {
            var text = pages(page);
            if (TextRangeOn(page, text) is not var (from, to))
                continue;
            double lineEnd = text.Words.Max(w => w.Right);
            // Where the text layer marks paragraphs (DjVu often does), they are the truth: OCR moves a
            // word broken at a line end onto the next line, and the line left behind looks short.
            bool knownParagraphs = text.Words.Any(w => w.Paragraph >= 0);

            for (int i = from; i <= to; i++)
            {
                var word = text.Words[i];
                if (word.Text.Length == 0)
                    continue;

                if (previous is { } prev)
                {
                    bool newLine = i == from || word.Line != prev.Line;
                    if (!newLine)
                    {
                        builder.Append(' ');
                    }
                    else if (previousEndsParagraph || (word.Paragraph >= 0 && prev.Paragraph >= 0 && word.Paragraph != prev.Paragraph && i != from))
                    {
                        builder.Append(Environment.NewLine);
                    }
                    else if (IsHyphenated(prev.Text))
                    {
                        // "пере-" + "нос" = "перенос", but "Санкт-" + "Петербург" and "1941-" + "1945"
                        // keep the hyphen. A soft hyphen only ever marks a break.
                        if (char.IsLower(word.Text[0]) || prev.Text[^1] is '­' or '¬')
                            builder.Length -= 1;
                    }
                    else
                    {
                        builder.Append(' ');
                    }
                }

                builder.Append(word.Text);
                previous = word;
                // A line that stops well short of the right margin ends its paragraph. With marked
                // paragraphs this is only needed across a page break, where their numbers restart.
                bool lastOnLine = i + 1 >= text.Words.Count || text.Words[i + 1].Line != word.Line;
                bool lastOnPage = i == to;
                previousEndsParagraph = lastOnLine && word.Right < lineEnd - ParagraphEndGap && (!knownParagraphs || lastOnPage);
            }
        }
        return builder.ToString();
    }

    /// <summary>
    /// The selected words on a page, leaving out the running header or footer of a page the
    /// selection only passes through: copied text should read on from page to page.
    /// </summary>
    private (int From, int To)? TextRangeOn(int page, PageText text)
    {
        if (RangeOn(page, text.Words.Count) is not var (from, to))
            return null;
        int last = text.Words.Count - 1;
        if (page > Start.Page && from == 0)
            from = RunningLineWords(text, top: true);
        if (page < End.Page && to == last)
            to = last - RunningLineWords(text, top: false);
        return from <= to ? (from, to) : null;
    }

    /// <summary>
    /// How many words at the top (or bottom) of a page make up its running header (or footer):
    /// a short band of text at the page edge, set off from the body by a gap, that holds the page
    /// number alone or at the side, e.g. "10   Проповеди". A centred heading such as "Глава 1" is not one.
    /// </summary>
    private static int RunningLineWords(PageText text, bool top)
    {
        const int MaxWords = 8;
        const double EdgeZone = 0.15, SideSlack = 0.05;
        var words = text.Words;
        int count = words.Count;
        TextWord At(int k) => top ? words[k] : words[count - 1 - k];

        var first = At(0);
        if (top ? first.Top > EdgeZone : first.Bottom < 1 - EdgeZone)
            return 0;

        // Whole lines that sit in the same band as the first word (header parts side by side).
        int taken = 0;
        double bandTop = first.Top, bandBottom = first.Bottom;
        while (taken < count && taken <= MaxWords)
        {
            var w = At(taken);
            double center = (w.Top + w.Bottom) / 2;
            if (center < first.Top || center > first.Bottom)
                break;
            bandTop = Math.Min(bandTop, w.Top);
            bandBottom = Math.Max(bandBottom, w.Bottom);
            taken++;
        }
        if (taken > MaxWords || taken == count || At(taken - 1).Line == At(taken).Line)
            return 0;

        // Body lines follow each other closely; a running line stands apart.
        var next = At(taken);
        double gap = top ? next.Top - bandBottom : bandTop - next.Bottom;
        if (gap < (bandBottom - bandTop) * 0.5)
            return 0;

        double columnLeft = words.Min(w => w.Left), columnRight = words.Max(w => w.Right);
        for (int k = 0; k < taken; k++)
        {
            var w = At(k);
            bool atSide = w.Left - columnLeft < SideSlack || columnRight - w.Right < SideSlack;
            if (IsPageNumber(w.Text) && (taken == 1 || atSide))
                return taken;
        }
        return 0;
    }

    private static bool IsPageNumber(string word) =>
        word.Length is > 0 and <= 4 && word.All(char.IsAsciiDigit);

    private static bool IsHyphenated(string word) =>
        word.Length > 1 && word[^1] is '-' or '­' or '‐' or '¬' && char.IsLetterOrDigit(word[^2]);
}
