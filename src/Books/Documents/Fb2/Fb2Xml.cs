using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Books.Documents.Fb2;

/// <summary>Loads FB2 XML, tolerating the usual defects of real-world files.</summary>
internal static partial class Fb2Xml
{
    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CheckCharacters = false,
    };

    // HTML entities that FB2 editors leave in files although XML does not define them.
    private static readonly Dictionary<string, int> HtmlEntities = new()
    {
        ["nbsp"] = 160, ["shy"] = 173, ["laquo"] = 171, ["raquo"] = 187, ["bdquo"] = 8222,
        ["ldquo"] = 8220, ["rdquo"] = 8221, ["lsquo"] = 8216, ["rsquo"] = 8217, ["sbquo"] = 8218,
        ["mdash"] = 8212, ["ndash"] = 8211, ["hellip"] = 8230, ["middot"] = 183, ["bull"] = 8226,
        ["copy"] = 169, ["reg"] = 174, ["trade"] = 8482, ["deg"] = 176, ["sect"] = 167,
        ["para"] = 182, ["times"] = 215, ["plusmn"] = 177, ["euro"] = 8364, ["numero"] = 8470,
        ["prime"] = 8242, ["Prime"] = 8243, ["frac12"] = 189, ["frac14"] = 188, ["frac34"] = 190,
    };

    static Fb2Xml()
    {
        // FB2 files are often windows-1251 or koi8-r.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static XElement Load(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var reader = XmlReader.Create(stream, ReaderSettings);
            return XDocument.Load(reader).Root ?? throw new XmlException("Пустой документ.");
        }
        catch (XmlException)
        {
            string text = HtmlEntity().Replace(ReadText(path), m =>
                HtmlEntities.TryGetValue(m.Groups[1].Value, out int code) ? $"&#{code};" : m.Value);
            using var reader = XmlReader.Create(new StringReader(text), ReaderSettings);
            return XDocument.Load(reader).Root ?? throw new XmlException("Пустой документ.");
        }
    }

    private static string ReadText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 256));
        var declared = DeclaredEncoding().Match(head);
        Encoding encoding = Encoding.UTF8;
        if (declared.Success)
        {
            try
            {
                encoding = Encoding.GetEncoding(declared.Groups[1].Value);
            }
            catch (ArgumentException)
            {
                // Unknown name: stay with UTF-8.
            }
        }
        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // Element helpers that ignore namespaces: FB2 files are not consistent about them.

    public static XElement? Child(this XElement element, string name) =>
        element.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    public static IEnumerable<XElement> Children(this XElement element, string name) =>
        element.Elements().Where(e => e.Name.LocalName == name);

    public static string? Href(this XElement element) =>
        element.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value;

    [GeneratedRegex(@"&([A-Za-z][A-Za-z0-9]*);")]
    private static partial Regex HtmlEntity();

    [GeneratedRegex(@"encoding\s*=\s*[""']([^""']+)[""']")]
    private static partial Regex DeclaredEncoding();
}
