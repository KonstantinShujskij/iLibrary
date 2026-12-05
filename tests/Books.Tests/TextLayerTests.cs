using Books.Documents;
using Books.Documents.Djvu;
using Xunit;

namespace Books.Tests;

public class DjvuTextLayerTests
{
    [Fact]
    public void Coordinates_become_page_fractions_from_the_top_left()
    {
        var text = DjvuTextLayer.Parse("(page 0 0 1000 2000 (line 100 1800 400 1900 (word 100 1800 200 1900 \"Один\") (word 250 1810 400 1900 \"два\")))");

        Assert.Equal(["Один", "два"], text.Words.Select(w => w.Text));
        var first = text.Words[0];
        Assert.Equal(0.1, first.Left, 6);
        Assert.Equal(0.05, first.Top, 6);
        Assert.Equal(0.2, first.Right, 6);
        Assert.Equal(0.1, first.Bottom, 6);
        Assert.Equal(0, first.Line);
    }

    [Fact]
    public void The_page_size_wins_over_a_page_box_that_only_covers_the_text()
    {
        // The page element hugs the text block (x 500..3500, y 1000..4800) on a 4000x5000 page.
        var text = DjvuTextLayer.Parse("(page 500 1000 3500 4800 (word 500 4700 1000 4800 \"Заголовок\"))", 4000, 5000);

        var word = Assert.Single(text.Words);
        Assert.Equal(0.125, word.Left, 6);
        Assert.Equal(0.04, word.Top, 6);
        Assert.Equal(0.25, word.Right, 6);
        Assert.Equal(0.06, word.Bottom, 6);
    }

    [Fact]
    public void Octal_escapes_are_utf8_bytes()
    {
        // "Слово" as DjVuLibre prints it when it escapes non-ASCII text.
        var text = DjvuTextLayer.Parse("(page 0 0 100 100 (word 0 0 10 10 \"\\320\\241\\320\\273\\320\\276\\320\\262\\320\\276\"))");

        Assert.Equal("Слово", Assert.Single(text.Words).Text);
    }

    [Fact]
    public void Raw_text_and_escaped_quotes_are_kept()
    {
        var text = DjvuTextLayer.Parse("(page 0 0 100 100 (word 0 0 10 10 \"\\\"кот\\\"\") (word 20 0 30 10 \"a\\\\b\"))");

        Assert.Equal(["\"кот\"", "a\\b"], text.Words.Select(w => w.Text));
    }

    [Fact]
    public void Lines_and_paragraphs_are_numbered_across_the_page()
    {
        var text = DjvuTextLayer.Parse("""
            (page 0 0 1000 1000
              (para 0 500 1000 1000
                (line 0 900 1000 1000 (word 0 900 100 1000 "a") (word 200 900 300 1000 "b"))
                (line 0 800 1000 900 (word 0 800 100 900 "c")))
              (para 0 0 1000 500
                (line 0 400 1000 500 (word 0 400 100 500 "d"))))
            """);

        Assert.Equal([0, 0, 1, 2], text.Words.Select(w => w.Line));
        Assert.Equal([0, 0, 0, 1], text.Words.Select(w => w.Paragraph));
    }

    [Fact]
    public void Blank_words_are_skipped()
    {
        var text = DjvuTextLayer.Parse("(page 0 0 100 100 (line 0 0 100 10 (word 0 0 10 10 \" \") (word 20 0 30 10 \"x\")))");

        Assert.Equal("x", Assert.Single(text.Words).Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("(page 0 0 0 0)")]
    [InlineData("(page 0 0 100")]
    [InlineData("garbage")]
    public void Unusable_text_gives_an_empty_page(string sexp)
    {
        Assert.True(DjvuTextLayer.Parse(sexp).IsEmpty);
    }
}

public class TextSelectionTests
{
    private static readonly string Break = Environment.NewLine;

    /// <summary>
    /// A page of lines of words spread over the width. A line ending with ¶ stops at mid-page,
    /// as the last line of a paragraph does.
    /// </summary>
    private static PageText Lines(params string[] lines)
    {
        var words = new List<TextWord>();
        for (int l = 0; l < lines.Length; l++)
        {
            bool shortLine = lines[l].EndsWith('¶');
            var parts = lines[l].TrimEnd('¶').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            double right = shortLine ? 0.5 : 0.9;
            double step = (right - 0.1) / parts.Length;
            double top = 0.1 + l * 0.05;
            for (int w = 0; w < parts.Length; w++)
                words.Add(new TextWord(parts[w], 0.1 + w * step, top, 0.1 + (w + 1) * step - 0.01, top + 0.03, l));
        }
        return new PageText(words);
    }

    private static TextSelection Select(int fromPage, int fromWord, int toPage, int toWord) =>
        new(new TextPosition(fromPage, fromWord)) { Focus = new TextPosition(toPage, toWord) };

    private static TextSelection All(PageText page) => Select(0, 0, 0, page.Words.Count - 1);

    [Fact]
    public void Ranges_cover_the_pages_between_the_ends_in_either_direction()
    {
        foreach (var selection in new[] { Select(1, 5, 3, 2), Select(3, 2, 1, 5) })
        {
            Assert.Null(selection.RangeOn(0, 10));
            Assert.Equal((5, 9), selection.RangeOn(1, 10));
            Assert.Equal((0, 9), selection.RangeOn(2, 10));
            Assert.Equal((0, 2), selection.RangeOn(3, 10));
            Assert.Null(selection.RangeOn(4, 10));
            Assert.Null(selection.RangeOn(2, 0));
        }
    }

    [Fact]
    public void Printed_lines_flow_together_and_paragraphs_stay_apart()
    {
        var page = Lines("Первая строка", "вторая строка.¶", "Новый абзац");

        Assert.Equal($"Первая строка вторая строка.{Break}Новый абзац", All(page).Text(_ => page));
    }

    [Fact]
    public void A_word_broken_by_a_hyphen_is_joined()
    {
        var page = Lines("Это пере-", "нос и ещё раз пере­", "нос");

        Assert.Equal("Это перенос и ещё раз перенос", All(page).Text(_ => page));
    }

    [Fact]
    public void A_hyphen_that_belongs_to_the_word_stays()
    {
        var page = Lines("город Санкт-", "Петербург в 1941-", "1945 годах");

        Assert.Equal("город Санкт-Петербург в 1941-1945 годах", All(page).Text(_ => page));
    }

    [Fact]
    public void A_dash_between_words_is_not_a_hyphen()
    {
        var page = Lines("слово -", "другое");

        Assert.Equal("слово - другое", All(page).Text(_ => page));
    }

    [Fact]
    public void Text_continues_across_pages()
    {
        var pages = new[] { Lines("Конец стра-"), Lines("ницы и начало") };

        var text = Select(0, 0, 1, 1).Text(i => pages[i]);

        Assert.Equal("Конец страницы и", text);
    }

    [Fact]
    public void A_selection_made_backwards_copies_the_same_text()
    {
        var page = Lines("один два три", "четыре пять");

        Assert.Equal("два три четыре", Select(0, 3, 0, 1).Text(_ => page));
        Assert.Equal("два три четыре", Select(0, 1, 0, 3).Text(_ => page));
    }

    [Fact]
    public void Known_paragraphs_break_even_on_full_lines()
    {
        var page = new PageText(
        [
            new TextWord("Первый", 0.1, 0.1, 0.9, 0.13, Line: 0, Paragraph: 0),
            new TextWord("Второй", 0.1, 0.15, 0.9, 0.18, Line: 1, Paragraph: 1),
        ]);

        Assert.Equal($"Первый{Break}Второй", All(page).Text(_ => page));
    }

    private static TextWord Word(string text, double left, double top, double right, int line, int paragraph = -1) =>
        new(text, left, top, right, top + 0.02, line, paragraph);

    [Fact]
    public void Marked_paragraphs_win_over_short_lines()
    {
        // OCR moved the broken word to the next line, so the first line stops short mid-paragraph.
        var page = new PageText(
        [
            Word("один", 0.1, 0.10, 0.3, 0, paragraph: 0),
            Word("два", 0.4, 0.10, 0.6, 0, paragraph: 0),
            Word("три", 0.1, 0.13, 0.9, 1, paragraph: 0),
            Word("Новый", 0.1, 0.16, 0.9, 2, paragraph: 1),
        ]);

        Assert.Equal($"один два три{Break}Новый", All(page).Text(_ => page));
    }

    private static readonly PageText EndOfPage = new(
    [
        Word("Конец", 0.1, 0.80, 0.5, 0),
        Word("стра-", 0.55, 0.80, 0.9, 0),
        Word("15", 0.48, 0.94, 0.52, 1), // page number, centred at the bottom
    ]);

    private static readonly PageText PageWithHeader = new(
    [
        Word("10", 0.1, 0.05, 0.13, 0),
        Word("Проповеди", 0.45, 0.05, 0.6, 1),
        Word("ницы", 0.1, 0.10, 0.3, 2),
        Word("продолжается", 0.35, 0.10, 0.9, 2),
    ]);

    [Fact]
    public void Running_headers_and_footers_are_left_out_between_pages()
    {
        var pages = new[] { EndOfPage, PageWithHeader };
        var selection = Select(0, 0, 1, 3);

        Assert.Equal("Конец страницы продолжается", selection.Text(i => pages[i]));
        Assert.Single(selection.Highlights(0, EndOfPage));
        Assert.Single(selection.Highlights(1, PageWithHeader));
    }

    [Fact]
    public void A_header_where_the_selection_starts_is_kept()
    {
        var text = Select(1, 0, 1, 3).Text(_ => PageWithHeader);

        Assert.StartsWith("10", text);
        Assert.EndsWith("ницы продолжается", text);
    }

    [Fact]
    public void A_chapter_heading_with_a_number_is_kept()
    {
        var chapter = new PageText(
        [
            Word("Глава", 0.42, 0.08, 0.52, 0),
            Word("1", 0.54, 0.08, 0.56, 0),
            Word("Текст", 0.1, 0.15, 0.5, 1),
            Word("главы", 0.55, 0.15, 0.9, 1),
        ]);
        var pages = new[] { Lines("Конец."), chapter };

        Assert.Contains("Глава 1", Select(0, 0, 1, 3).Text(i => pages[i]));
    }

    [Fact]
    public void Highlights_are_one_band_per_line()
    {
        var page = Lines("a b c", "d e");

        var bands = Select(0, 1, 0, 3).Highlights(0, page);

        Assert.Equal(2, bands.Count);
        Assert.Equal(page.Words[1].Left, bands[0].Left, 6);
        Assert.Equal(page.Words[2].Right, bands[0].Right, 6);
        Assert.Equal(page.Words[3].Left, bands[1].Left, 6);
        Assert.Equal(page.Words[3].Right, bands[1].Right, 6);
        Assert.Empty(Select(0, 1, 0, 3).Highlights(1, page));
    }
}

public class PageTextTests
{
    private static readonly PageText Page = new(
    [
        new TextWord("верх", 0.1, 0.1, 0.3, 0.13, 0),
        new TextWord("слово", 0.4, 0.1, 0.6, 0.13, 0),
        new TextWord("низ", 0.1, 0.2, 0.3, 0.23, 1),
        new TextWord("конец", 0.4, 0.2, 0.6, 0.23, 1),
    ]);

    [Fact]
    public void The_nearest_word_prefers_the_same_line()
    {
        Assert.Equal(1, Page.NearestWord(0.9, 0.115));
        Assert.Equal(2, Page.NearestWord(0.0, 0.215));
    }

    [Fact]
    public void Above_or_below_the_text_the_selection_reaches_the_first_or_last_word()
    {
        Assert.Equal(0, Page.WordAt(0.9, 0.01));
        Assert.Equal(3, Page.WordAt(0.0, 0.95));
        Assert.Equal(-1, PageText.Empty.WordAt(0.5, 0.5));
    }

    [Fact]
    public void The_text_cursor_shows_over_words_and_the_gaps_between_them()
    {
        Assert.True(Page.IsOnWord(0.2, 0.115));
        Assert.True(Page.IsOnWord(0.305, 0.115));
        Assert.False(Page.IsOnWord(0.35, 0.115));
        Assert.False(Page.IsOnWord(0.2, 0.17));
    }
}
