using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Books.Documents.Pdf;

/// <summary>
/// Best-effort title and author from a PDF: XMP metadata first, then the document /Info dictionary.
/// Windows.Data.Pdf does not expose either. Metadata inside compressed object streams is not reached;
/// the caller falls back to the file name.
/// </summary>
public static partial class PdfMetadata
{
    private const long WholeFileLimit = 64L * 1024 * 1024;
    private const int SampleSize = 8 * 1024 * 1024;

    public static Task<BookInfo> ReadAsync(string path) => Task.Run(() => Read(path));

    public static BookInfo Read(string path)
    {
        byte[] sample;
        try
        {
            sample = ReadSample(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BookInfo(null, null, null, null);
        }
        return Parse(sample);
    }

    public static BookInfo Parse(byte[] pdf)
    {
        // Latin-1 maps every byte to one char, so offsets and binary data survive the regexes.
        string text = Encoding.Latin1.GetString(pdf);

        string? title = XmpValue(text, "title");
        string? author = XmpValue(text, "creator");
        if (title is null || author is null)
        {
            string? info = InfoDictionary(text);
            if (info is not null)
            {
                title ??= Clean(InfoString(info, "Title"));
                author ??= Clean(InfoString(info, "Author"));
            }
        }
        return new BookInfo(IsJunkTitle(title) ? null : title, author, null, null);
    }

    private static byte[] ReadSample(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length <= WholeFileLimit)
        {
            var all = new byte[file.Length];
            file.ReadExactly(all);
            return all;
        }
        // Huge file: metadata is usually near the start (XMP) or the end (trailer, updates).
        var sample = new byte[SampleSize * 2];
        file.ReadExactly(sample, 0, SampleSize);
        file.Seek(-SampleSize, SeekOrigin.End);
        file.ReadExactly(sample, SampleSize, SampleSize);
        return sample;
    }

    // ---------- XMP ----------

    private static string? XmpValue(string text, string property)
    {
        var match = Regex.Match(text,
            $@"<dc:{property}>\s*<rdf:(?:Alt|Seq|Bag)>(?<items>.*?)</rdf:(?:Alt|Seq|Bag)>\s*</dc:{property}>",
            RegexOptions.Singleline);
        if (!match.Success)
            return null;
        var values = XmpItem().Matches(match.Groups["items"].Value)
            .Select(m => Clean(WebUtility.HtmlDecode(Utf8(m.Groups[1].Value))))
            .OfType<string>()
            .Distinct()
            .ToList();
        return values.Count == 0 ? null : string.Join(", ", property == "title" ? values.Take(1) : values);
    }

    private static string Utf8(string latin1) => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(latin1));

    // ---------- /Info dictionary ----------

    private static string? InfoDictionary(string text)
    {
        // The last trailer wins: incremental updates append newer ones.
        var reference = InfoReference().Matches(text).LastOrDefault();
        if (reference is null)
            return null;
        string number = reference.Groups[1].Value;
        string generation = reference.Groups[2].Value;

        var start = Regex.Matches(text, $@"(?<![0-9]){number}\s+{generation}\s+obj\b").LastOrDefault();
        if (start is null)
            return null;
        int bodyStart = start.Index + start.Length;
        int end = text.IndexOf("endobj", bodyStart, StringComparison.Ordinal);
        return end < 0 ? null : text[bodyStart..end];
    }

    private static string? InfoString(string dictionary, string key)
    {
        var match = Regex.Match(dictionary, $@"/{key}\s*(?=[(<])");
        if (!match.Success)
            return null;
        int i = match.Index + match.Length;
        byte[]? bytes = dictionary[i] == '('
            ? LiteralString(dictionary, i)
            : dictionary.AsSpan(i).StartsWith("<<") ? null : HexString(dictionary, i);
        return bytes is null ? null : DecodeText(bytes);
    }

    /// <summary>A (literal string) with escapes and balanced parentheses, starting at '('.</summary>
    private static byte[] LiteralString(string s, int start)
    {
        var bytes = new List<byte>();
        int depth = 0;
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                char next = s[++i];
                switch (next)
                {
                    case 'n': bytes.Add((byte)'\n'); break;
                    case 'r': bytes.Add((byte)'\r'); break;
                    case 't': bytes.Add((byte)'\t'); break;
                    case 'b': bytes.Add(8); break;
                    case 'f': bytes.Add(12); break;
                    case '\r':
                        if (i + 1 < s.Length && s[i + 1] == '\n')
                            i++;
                        break; // line continuation
                    case '\n':
                        break;
                    case >= '0' and <= '7':
                        int value = next - '0';
                        for (int k = 0; k < 2 && i + 1 < s.Length && s[i + 1] is >= '0' and <= '7'; k++)
                            value = value * 8 + (s[++i] - '0');
                        bytes.Add((byte)value);
                        break;
                    default:
                        bytes.Add((byte)next); // \( \) \\ and unknown escapes
                        break;
                }
                continue;
            }
            if (c == '(')
            {
                if (depth++ == 0)
                    continue;
            }
            else if (c == ')' && --depth == 0)
            {
                break;
            }
            bytes.Add((byte)c);
        }
        return [.. bytes];
    }

    /// <summary>A &lt;hex string&gt; starting at '&lt;'.</summary>
    private static byte[] HexString(string s, int start)
    {
        int end = s.IndexOf('>', start);
        if (end < 0)
            return [];
        string hex = new(s[(start + 1)..end].Where(Uri.IsHexDigit).ToArray());
        if (hex.Length % 2 == 1)
            hex += "0";
        return Convert.FromHexString(hex);
    }

    /// <summary>PDF text strings: UTF-16BE or UTF-8 with a BOM, otherwise PDFDocEncoding (≈ Latin-1).</summary>
    private static string DecodeText(byte[] bytes)
    {
        if (bytes is [0xFE, 0xFF, ..])
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes is [0xEF, 0xBB, 0xBF, ..])
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.Latin1.GetString(bytes);
    }

    // ---------- Cleanup ----------

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = Whitespace().Replace(value, " ").Trim();
        if (value.Length > 300 || value.Any(c => char.IsControl(c) || c == '�'))
            return null;
        return value;
    }

    // Titles that word processors and scanners leave behind.
    private static bool IsJunkTitle(string? title) =>
        title is null ||
        title.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase) ||
        JunkTitle().IsMatch(title);

    [GeneratedRegex(@"<rdf:li[^>]*>(.*?)</rdf:li>", RegexOptions.Singleline)]
    private static partial Regex XmpItem();

    [GeneratedRegex(@"/Info\s+(\d+)\s+(\d+)\s+R")]
    private static partial Regex InfoReference();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^(untitled|без имени|document\d*|документ\d*|title)$|\.(docx?|rtf|odt|pdf|indd|tex|dvi|ps|qxd|p65)$", RegexOptions.IgnoreCase)]
    private static partial Regex JunkTitle();
}
