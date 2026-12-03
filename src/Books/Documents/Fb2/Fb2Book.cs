using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Books.Documents.Fb2;

/// <summary>A FictionBook 2 file converted to HTML for the text reader.</summary>
public sealed partial class Fb2Book : IFlowDocument
{
    private const string ResourcePrefix = "res/";

    private readonly Dictionary<string, XElement> _binaries;

    private Fb2Book(XElement root)
    {
        _binaries = ReadBinaries(root);
        Info = ReadInfo(root, _binaries);
        Language = Info.Language ?? "ru";
        bool hyphenate = Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        (BodyHtml, Toc) = new HtmlWriter(_binaries, hyphenate).Write(root);
    }

    public BookInfo Info { get; }

    public string Language { get; }

    public string BodyHtml { get; }

    public IReadOnlyList<TocEntry> Toc { get; }

    public static Task<Fb2Book> LoadAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => new Fb2Book(LoadRoot(path)), cancellationToken);

    /// <summary>Title, authors and cover, without converting the text.</summary>
    public static Task<BookInfo> ReadInfoAsync(string path) =>
        Task.Run(() =>
        {
            var root = LoadRoot(path);
            return ReadInfo(root, ReadBinaries(root));
        });

    public bool TryGetResource(string path, out string contentType, out byte[] data)
    {
        contentType = "";
        data = [];
        if (!path.StartsWith(ResourcePrefix, StringComparison.Ordinal) ||
            !_binaries.TryGetValue(path[ResourcePrefix.Length..], out var binary))
            return false;
        try
        {
            data = Convert.FromBase64String(binary.Value);
        }
        catch (FormatException)
        {
            return false;
        }
        contentType = binary.Attribute("content-type")?.Value is { Length: > 0 } type ? type : GuessImageType(path);
        return true;
    }

    private static XElement LoadRoot(string path)
    {
        try
        {
            var root = Fb2Xml.Load(path);
            if (root.Name.LocalName != "FictionBook")
                throw new BookDocumentException("Это не книга FB2.");
            return root;
        }
        catch (XmlException ex)
        {
            throw new BookDocumentException($"Файл FB2 повреждён (строка {ex.LineNumber}).", ex);
        }
    }

    private static Dictionary<string, XElement> ReadBinaries(XElement root)
    {
        var binaries = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var binary in root.Children("binary"))
        {
            if (binary.Attribute("id")?.Value is { Length: > 0 } id)
                binaries.TryAdd(id, binary);
        }
        return binaries;
    }

    private static BookInfo ReadInfo(XElement root, Dictionary<string, XElement> binaries)
    {
        var titleInfo = root.Child("description")?.Child("title-info");
        if (titleInfo is null)
            return new BookInfo(null, null, null, null);

        string? title = Clean(titleInfo.Child("book-title")?.Value);
        var authors = titleInfo.Children("author").Select(AuthorName).OfType<string>().Distinct().ToList();
        string? language = Clean(titleInfo.Child("lang")?.Value);

        byte[]? cover = null;
        string? coverRef = titleInfo.Child("coverpage")?.Child("image")?.Href();
        if (coverRef is not null && binaries.TryGetValue(coverRef.TrimStart('#'), out var binary))
        {
            try
            {
                cover = Convert.FromBase64String(binary.Value);
            }
            catch (FormatException)
            {
                // Broken image data: the placeholder cover will do.
            }
        }

        return new BookInfo(title, authors.Count > 0 ? string.Join(", ", authors) : null, language, cover);
    }

    private static string? AuthorName(XElement author)
    {
        // "Имя Фамилия"; the middle name makes catalog captions too long.
        string? name = Clean(string.Join(" ", new[] { "first-name", "last-name" }
            .Select(part => Clean(author.Child(part)?.Value))
            .OfType<string>()));
        return name ?? Clean(author.Child("nickname")?.Value);
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        return Whitespace().Replace(text, " ").Trim();
    }

    private static string GuessImageType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>Turns FB2 markup into semantic HTML; reader.css styles it.</summary>
    private sealed class HtmlWriter(Dictionary<string, XElement> binaries, bool hyphenate)
    {
        private readonly StringBuilder _html = new();
        private readonly List<TocEntry> _toc = [];
        private int _autoId;

        public (string Html, List<TocEntry> Toc) Write(XElement root)
        {
            var bodies = root.Children("body").ToList();
            for (int i = 0; i < bodies.Count; i++)
            {
                if (i == 0)
                    WriteMainBody(bodies[i]);
                else
                    WriteNotesBody(bodies[i]);
            }
            return (_html.ToString(), _toc);
        }

        private void WriteMainBody(XElement body)
        {
            _html.Append("<div class=\"book\">");
            foreach (var child in body.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "title":
                        WriteTitle(child, 1);
                        break;
                    case "section":
                        WriteSection(child, 1, inNotes: false);
                        break;
                    default:
                        WriteBlock(child);
                        break;
                }
            }
            _html.Append("</div>");
        }

        // Second and later bodies hold footnotes ("notes") or comments.
        private void WriteNotesBody(XElement body)
        {
            string id = $"notes{++_autoId}";
            var title = body.Child("title");
            string heading = title is not null
                ? TitleText(title)
                : body.Attribute("name")?.Value == "comments" ? "Комментарии" : "Примечания";

            _html.Append($"<div class=\"notes\" id=\"{id}\"><h2 class=\"title\">{Text(heading)}</h2>");
            _toc.Add(new TocEntry(heading, id, 1));
            foreach (var child in body.Elements())
            {
                if (child.Name.LocalName == "section")
                    WriteSection(child, 2, inNotes: true);
                else if (child.Name.LocalName != "title")
                    WriteBlock(child);
            }
            _html.Append("</div>");
        }

        private void WriteSection(XElement section, int depth, bool inNotes)
        {
            string id = section.Attribute("id")?.Value is { Length: > 0 } own ? own : $"s{++_autoId}";
            _html.Append($"<section id=\"{Attr(id)}\">");
            foreach (var child in section.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "title":
                        WriteTitle(child, Math.Min(depth + 1, 6));
                        if (!inNotes && depth <= 3)
                            _toc.Add(new TocEntry(TitleText(child), id, depth));
                        break;
                    case "section":
                        WriteSection(child, depth + 1, inNotes);
                        break;
                    default:
                        WriteBlock(child);
                        break;
                }
            }
            _html.Append("</section>");
        }

        private void WriteBlock(XElement element)
        {
            switch (element.Name.LocalName)
            {
                case "p":
                    WriteParagraph(element, null);
                    break;
                case "subtitle":
                    WriteParagraph(element, "subtitle");
                    break;
                case "text-author":
                    WriteParagraph(element, "text-author");
                    break;
                case "date":
                    WriteParagraph(element, "date");
                    break;
                case "v":
                    WriteParagraph(element, "v");
                    break;
                case "empty-line":
                    _html.Append("<div class=\"empty-line\"></div>");
                    break;
                case "image":
                    WriteImage(element, inline: false);
                    break;
                case "title":
                    WriteTitle(element, 4);
                    break;
                case "epigraph":
                    WriteContainer(element, "blockquote", "epigraph");
                    break;
                case "cite":
                    WriteContainer(element, "blockquote", "cite");
                    break;
                case "annotation":
                    WriteContainer(element, "div", "annotation");
                    break;
                case "poem":
                    WriteContainer(element, "div", "poem");
                    break;
                case "stanza":
                    WriteContainer(element, "div", "stanza");
                    break;
                case "table":
                    WriteTable(element);
                    break;
                case "section":
                    WriteSection(element, 4, inNotes: true);
                    break;
                default:
                    if (element.HasElements)
                    {
                        foreach (var child in element.Elements())
                            WriteBlock(child);
                    }
                    else if (!string.IsNullOrWhiteSpace(element.Value))
                    {
                        WriteParagraph(element, null);
                    }
                    break;
            }
        }

        private void WriteContainer(XElement element, string tag, string cssClass)
        {
            _html.Append($"<{tag} class=\"{cssClass}\"{IdAttr(element)}>");
            foreach (var child in element.Elements())
            {
                if (child.Name.LocalName == "title" && cssClass is "poem" or "stanza")
                    WriteParagraph(child, "poem-title");
                else
                    WriteBlock(child);
            }
            _html.Append($"</{tag}>");
        }

        private void WriteTitle(XElement title, int level)
        {
            _html.Append($"<h{level} class=\"title\">");
            var lines = title.Children("p").ToList();
            if (lines.Count == 0)
                WriteInline(title);
            for (int i = 0; i < lines.Count; i++)
            {
                if (i > 0)
                    _html.Append("<br>");
                WriteInline(lines[i]);
            }
            _html.Append($"</h{level}>");
        }

        private void WriteParagraph(XElement element, string? cssClass)
        {
            // A title used as a paragraph (e.g. a poem title) keeps its lines.
            if (element.Name.LocalName == "title")
            {
                _html.Append($"<p class=\"{cssClass}\">");
                bool first = true;
                foreach (var line in element.Children("p"))
                {
                    if (!first)
                        _html.Append("<br>");
                    WriteInline(line);
                    first = false;
                }
                _html.Append("</p>");
                return;
            }

            _html.Append(cssClass is null ? "<p" : $"<p class=\"{cssClass}\"").Append(IdAttr(element)).Append('>');
            WriteInline(element);
            _html.Append("</p>");
        }

        private void WriteInline(XElement element)
        {
            foreach (var node in element.Nodes())
            {
                if (node is XText text)
                {
                    _html.Append(Text(text.Value));
                    continue;
                }
                if (node is not XElement child)
                    continue;

                string? tag = child.Name.LocalName switch
                {
                    "strong" => "strong",
                    "emphasis" => "em",
                    "strikethrough" => "s",
                    "sub" => "sub",
                    "sup" => "sup",
                    "code" => "code",
                    "style" => "span",
                    _ => null,
                };
                if (tag is not null)
                {
                    _html.Append('<').Append(tag).Append('>');
                    WriteInline(child);
                    _html.Append("</").Append(tag).Append('>');
                }
                else if (child.Name.LocalName == "a")
                {
                    WriteLink(child);
                }
                else if (child.Name.LocalName == "image")
                {
                    WriteImage(child, inline: true);
                }
                else
                {
                    WriteInline(child);
                }
            }
        }

        private void WriteLink(XElement link)
        {
            string href = link.Href()?.Trim() ?? "";
            bool isNote = link.Attribute("type")?.Value == "note";

            // Only in-book anchors and web/mail links: never script or file URLs from the book.
            if (href.StartsWith('#'))
                _html.Append($"<a href=\"{Attr(href)}\"{(isNote ? " class=\"note\"" : "")}>");
            else if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     href.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                     href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                _html.Append($"<a href=\"{Attr(href)}\" class=\"external\">");
            else
            {
                WriteInline(link);
                return;
            }
            WriteInline(link);
            _html.Append("</a>");
        }

        private void WriteImage(XElement image, bool inline)
        {
            string? id = image.Href()?.TrimStart('#');
            if (id is null || !binaries.ContainsKey(id))
                return;
            string src = ResourcePrefix + Uri.EscapeDataString(id);
            string alt = Attr(image.Attribute("alt")?.Value ?? "");
            if (inline)
            {
                _html.Append($"<img class=\"inline\" src=\"{src}\" alt=\"{alt}\">");
                return;
            }
            _html.Append($"<figure{IdAttr(image)}><img src=\"{src}\" alt=\"{alt}\" loading=\"lazy\">");
            if (image.Attribute("title")?.Value is { Length: > 0 } caption)
                _html.Append($"<figcaption>{Text(caption)}</figcaption>");
            _html.Append("</figure>");
        }

        private void WriteTable(XElement table)
        {
            _html.Append("<div class=\"table\"><table>");
            foreach (var row in table.Children("tr"))
            {
                _html.Append("<tr>");
                foreach (var cell in row.Elements())
                {
                    string tag = cell.Name.LocalName == "th" ? "th" : "td";
                    _html.Append('<').Append(tag);
                    foreach (string span in new[] { "colspan", "rowspan" })
                    {
                        if (int.TryParse(cell.Attribute(span)?.Value, out int n) && n > 1)
                            _html.Append($" {span}=\"{n}\"");
                    }
                    _html.Append('>');
                    WriteInline(cell);
                    _html.Append("</").Append(tag).Append('>');
                }
                _html.Append("</tr>");
            }
            _html.Append("</table></div>");
        }

        private static string TitleText(XElement title)
        {
            var lines = title.Children("p").Select(p => Clean(p.Value)).OfType<string>().ToList();
            if (lines.Count == 0)
                return Clean(title.Value) ?? "Без названия";
            var text = new StringBuilder(lines[0]);
            foreach (string line in lines.Skip(1))
                text.Append(".!?:;".Contains(text[^1]) ? " " : ". ").Append(line);
            return text.ToString();
        }

        private static string IdAttr(XElement element) =>
            element.Attribute("id")?.Value is { Length: > 0 } id ? $" id=\"{Attr(id)}\"" : "";

        /// <summary>Text content: escaped and, for Russian books, with soft hyphens.</summary>
        private string Text(string value) =>
            Escape(hyphenate ? RussianHyphenator.Hyphenate(value) : value);

        private static string Escape(string value) =>
            value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        private static string Attr(string value) =>
            Escape(value).Replace("\"", "&quot;").Replace("'", "&#39;");
    }
}
