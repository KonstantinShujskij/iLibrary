using System.Globalization;
using System.Text;

namespace Books.Documents.Djvu;

/// <summary>
/// Turns DjVuLibre's hidden text, printed as an S-expression such as
/// <c>(page 0 0 2480 3508 (line 100 3200 900 3260 (word 100 3200 180 3260 "Слово") …))</c>,
/// into words with page-fraction bounds. DjVu coordinates start at the bottom left.
/// </summary>
public static class DjvuTextLayer
{
    /// <param name="pageWidth">Page size in pixels. The <c>page</c> element's own box often covers only
    /// the text block rather than the whole page, so it is used only when the size is not known.</param>
    public static PageText Parse(string sexp, int pageWidth = 0, int pageHeight = 0)
    {
        if (Sexp.Parse(sexp) is not List<object?> page || page.Count < 5 || !TryBox(page, out var box))
            return PageText.Empty;
        if (pageWidth > 0 && pageHeight > 0)
            box = (0, 0, pageWidth, pageHeight);
        double width = box.X1 - box.X0;
        double height = box.Y1 - box.Y0;
        if (width <= 0 || height <= 0)
            return PageText.Empty;

        var words = new List<TextWord>();
        int line = -1;
        int paragraph = -1;

        void Walk(List<object?> element)
        {
            string type = element.Count > 0 && element[0] is Sexp.Symbol symbol ? symbol.Name : "";
            if (type == "para")
                paragraph++;
            if (type == "line")
                line++;

            if (element.Count >= 6 && element[^1] is string text)
            {
                if (TryBox(element, out var b) && !string.IsNullOrWhiteSpace(text))
                {
                    words.Add(new TextWord(
                        text.Trim(),
                        (b.X0 - box.X0) / width,
                        1 - (b.Y1 - box.Y0) / height,
                        (b.X1 - box.X0) / width,
                        1 - (b.Y0 - box.Y0) / height,
                        Math.Max(line, 0),
                        paragraph));
                }
                return;
            }
            for (int i = 5; i < element.Count; i++)
            {
                if (element[i] is List<object?> child)
                    Walk(child);
            }
        }

        Walk(page);
        return new PageText(words);
    }

    private static bool TryBox(List<object?> element, out (double X0, double Y0, double X1, double Y1) box)
    {
        box = default;
        if (element.Count < 5 || element[1] is not double x0 || element[2] is not double y0 ||
            element[3] is not double x1 || element[4] is not double y1)
            return false;
        box = (Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1));
        return true;
    }

    /// <summary>A small reader for the S-expressions miniexp prints.</summary>
    internal static class Sexp
    {
        public sealed record Symbol(string Name);

        /// <summary>Lists become <c>List&lt;object?&gt;</c>, numbers <c>double</c>, strings <c>string</c>, the rest <see cref="Symbol"/>.</summary>
        public static object? Parse(string text)
        {
            int i = 0;
            return Read(text, ref i);
        }

        private static object? Read(string s, ref int i)
        {
            SkipSpace(s, ref i);
            if (i >= s.Length)
                return null;

            if (s[i] == '(')
            {
                i++;
                var list = new List<object?>();
                while (true)
                {
                    SkipSpace(s, ref i);
                    if (i >= s.Length)
                        break;
                    if (s[i] == ')')
                    {
                        i++;
                        break;
                    }
                    list.Add(Read(s, ref i));
                }
                return list;
            }

            if (s[i] == '"')
                return ReadString(s, ref i);

            int start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('(' or ')' or '"'))
                i++;
            string atom = s[start..i];
            return double.TryParse(atom, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                ? number
                : new Symbol(atom);
        }

        // Strings may carry UTF-8 either as is or as C escapes (\320\241…): both end up as bytes.
        private static string ReadString(string s, ref int i)
        {
            i++; // opening quote
            var bytes = new List<byte>();
            Span<byte> utf8 = stackalloc byte[4];
            while (i < s.Length && s[i] != '"')
            {
                char c = s[i++];
                if (c == '\\' && i < s.Length)
                {
                    char e = s[i++];
                    switch (e)
                    {
                        case 'n': bytes.Add(10); break;
                        case 't': bytes.Add(9); break;
                        case 'r': bytes.Add(13); break;
                        case 'b': bytes.Add(8); break;
                        case 'f': bytes.Add(12); break;
                        case 'v': bytes.Add(11); break;
                        case 'a': bytes.Add(7); break;
                        case >= '0' and <= '7':
                            int value = e - '0';
                            for (int k = 0; k < 2 && i < s.Length && s[i] is >= '0' and <= '7'; k++)
                                value = value * 8 + (s[i++] - '0');
                            bytes.Add((byte)value);
                            break;
                        case 'x':
                            int hex = 0, digits = 0;
                            while (digits < 2 && i < s.Length && Uri.IsHexDigit(s[i]))
                            {
                                hex = hex * 16 + Convert.ToInt32(s[i++].ToString(), 16);
                                digits++;
                            }
                            bytes.Add((byte)hex);
                            break;
                        default:
                            AddChar(bytes, e.ToString(), utf8); // \" \\ and the like
                            break;
                    }
                    continue;
                }

                // Keep surrogate pairs together.
                string ch = char.IsHighSurrogate(c) && i < s.Length ? new string([c, s[i++]]) : c.ToString();
                AddChar(bytes, ch, utf8);
            }
            i++; // closing quote
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        private static void AddChar(List<byte> bytes, string ch, Span<byte> buffer)
        {
            int n = Encoding.UTF8.GetBytes(ch, buffer);
            for (int k = 0; k < n; k++)
                bytes.Add(buffer[k]);
        }

        private static void SkipSpace(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
        }
    }
}
