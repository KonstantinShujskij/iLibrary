using System.Text;
using Books.Documents;
using Books.Documents.Fb2;
using Xunit;

namespace Books.Tests;

public sealed class Fb2BookTests : IDisposable
{
    // 1×1 PNG
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private readonly string _folder = Directory.CreateTempSubdirectory("books-tests-").FullName;

    static Fb2BookTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task ReadsCatalogInfo()
    {
        var info = await Fb2Book.ReadInfoAsync(Save(Book("<section><p>Текст</p></section>")));

        Assert.Equal("Война и мир", info.Title);
        Assert.Equal("Лев Толстой, Аноним", info.Authors);
        Assert.Equal("ru", info.Language);
        Assert.NotNull(info.Cover);
        Assert.Equal(0x89, info.Cover![0]); // PNG signature
    }

    [Fact]
    public async Task ConvertsStructureToHtml()
    {
        var book = await Fb2Book.LoadAsync(Save(Book("""
            <section>
              <title><p>Часть 1</p><p>Начало</p></title>
              <epigraph><p>Эпиграф</p><text-author>Автор</text-author></epigraph>
              <p>Обычный <emphasis>курсив</emphasis> и <strong>жирный</strong> текст<a l:href="#n1" type="note">[1]</a>.</p>
              <poem><stanza><v>Строка стиха</v></stanza></poem>
              <cite><p>Цитата</p></cite>
              <image l:href="#cover.png"/>
              <table><tr><th>A</th><td colspan="2">B</td></tr></table>
              <p><a l:href="https://example.com">сайт</a> <a l:href="javascript:alert(1)">ловушка</a></p>
            </section>
            """, Notes)));

        string html = Visible(book.BodyHtml);
        Assert.Contains("<h2 class=\"title\">Часть 1<br>Начало</h2>", html);
        Assert.Contains("class=\"epigraph\"", html);
        Assert.Contains("<p class=\"text-author\">Автор</p>", html);
        Assert.Contains("<em>курсив</em>", html);
        Assert.Contains("<strong>жирный</strong>", html);
        Assert.Contains("<a href=\"#n1\" class=\"note\">[1]</a>", html);
        Assert.Contains("<p class=\"v\">Строка стиха</p>", html);
        Assert.Contains("class=\"cite\"", html);
        Assert.Contains("src=\"res/cover.png\"", html);
        Assert.Contains("<td colspan=\"2\">B</td>", html);
        Assert.Contains("<a href=\"https://example.com\" class=\"external\">сайт</a>", html);
        Assert.DoesNotContain("javascript:", html);
        Assert.Contains("ловушка", html);
        Assert.Contains("<div class=\"notes\"", html);
    }

    [Fact]
    public async Task BuildsTableOfContents()
    {
        var book = await Fb2Book.LoadAsync(Save(Book("""
            <section><title><p>Часть 1</p><p>Начало</p></title>
              <section><title><p>Глава 1</p></title><p>Текст</p></section>
              <section><p>Раздел без заголовка</p></section>
            </section>
            """, Notes)));

        Assert.Equal(
            new[] { ("Часть 1. Начало", 1), ("Глава 1", 2), ("Примечания", 1) },
            book.Toc.Select(e => (e.Title, e.Level)));
        foreach (var entry in book.Toc)
            Assert.Contains($"id=\"{entry.Anchor}\"", book.BodyHtml);
    }

    [Fact]
    public async Task ServesOnlyItsOwnImages()
    {
        var book = await Fb2Book.LoadAsync(Save(Book("<section><p>Текст</p></section>")));

        Assert.True(book.TryGetResource("res/cover.png", out string type, out byte[] data));
        Assert.Equal("image/png", type);
        Assert.Equal(0x89, data[0]);
        Assert.False(book.TryGetResource("res/missing.png", out _, out _));
        Assert.False(book.TryGetResource("../library.json", out _, out _));
    }

    [Fact]
    public async Task ReadsWindows1251WithHtmlEntities()
    {
        string path = Save(Book("<section><p>Сказал&nbsp;он &mdash; и ушёл.</p></section>", encoding: "windows-1251"), "windows-1251");

        var book = await Fb2Book.LoadAsync(path);

        Assert.Equal("Война и мир", book.Info.Title);
        Assert.Contains("Сказал он — и ушёл.", Visible(book.BodyHtml));
    }

    [Fact]
    public async Task HyphenatesRussianText()
    {
        var book = await Fb2Book.LoadAsync(Save(Book("<section><p>просыпался</p></section>")));

        Assert.Contains("про­сы­пал­ся", book.BodyHtml);
    }

    [Theory]
    [InlineData("<FictionBook><body><p>не закрыт")]
    [InlineData("<html><body>не FB2</body></html>")]
    public async Task RejectsFilesThatAreNotFb2(string content)
    {
        string path = Save(content);
        await Assert.ThrowsAsync<BookDocumentException>(() => Fb2Book.LoadAsync(path));
    }

    private const string Notes = """
        <body name="notes">
          <title><p>Примечания</p></title>
          <section id="n1"><title><p>1</p></title><p>Текст сноски.</p></section>
        </body>
        """;

    private static string Book(string body, string extraBodies = "", string encoding = "utf-8") => $"""
        <?xml version="1.0" encoding="{encoding}"?>
        <FictionBook xmlns="http://www.gribuser.ru/xml/fictionbook/2.0" xmlns:l="http://www.w3.org/1999/xlink">
          <description><title-info>
            <author><first-name>Лев</first-name><middle-name>Николаевич</middle-name><last-name>Толстой</last-name></author>
            <author><nickname>Аноним</nickname></author>
            <book-title>  Война   и мир </book-title>
            <coverpage><image l:href="#cover.png"/></coverpage>
            <lang>ru</lang>
          </title-info></description>
          <body>{body}</body>
          {extraBodies}
          <binary id="cover.png" content-type="image/png">{Png}</binary>
        </FictionBook>
        """;

    private string Save(string content, string encoding = "utf-8")
    {
        string path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".fb2");
        File.WriteAllBytes(path, Encoding.GetEncoding(encoding).GetBytes(content));
        return path;
    }

    /// <summary>HTML without the soft hyphens added for line breaking.</summary>
    private static string Visible(string html) => html.Replace("­", "");
}
