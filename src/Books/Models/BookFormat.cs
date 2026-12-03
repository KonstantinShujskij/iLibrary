namespace Books.Models;

public enum BookFormat
{
    Djvu,
    Fb2,
    Pdf,
}

public static class BookFormats
{
    private static readonly Dictionary<string, BookFormat> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".djvu"] = BookFormat.Djvu,
        [".djv"] = BookFormat.Djvu,
        [".fb2"] = BookFormat.Fb2,
        [".fbz"] = BookFormat.Fb2,
        [".pdf"] = BookFormat.Pdf,
    };

    /// <summary>Extensions for the file picker. ".zip" lets users pick "book.fb2.zip".</summary>
    public static IEnumerable<string> PickerExtensions => ByExtension.Keys.Append(".zip");

    public static string SupportedList => "DjVu, FB2, PDF";

    /// <summary>Format by file name; any .zip is treated as a zipped FB2 and checked on import.</summary>
    public static bool TryGetFormat(string path, out BookFormat format)
    {
        if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            format = BookFormat.Fb2;
            return true;
        }
        return ByExtension.TryGetValue(Path.GetExtension(path), out format);
    }

    /// <summary>Stricter check for scanning dropped folders: skips unrelated .zip files.</summary>
    public static bool IsBookFile(string path) =>
        ByExtension.ContainsKey(Path.GetExtension(path)) ||
        path.EndsWith(".fb2.zip", StringComparison.OrdinalIgnoreCase);

    public static bool IsArchive(string path) =>
        Path.GetExtension(path) is { } ext &&
        (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) || ext.Equals(".fbz", StringComparison.OrdinalIgnoreCase));

    /// <summary>Reflowable text (FB2, later EPUB) as opposed to fixed pages (DjVu, PDF).</summary>
    public static bool IsReflowable(BookFormat format) => format is BookFormat.Fb2;

    public static string Label(BookFormat format) => format switch
    {
        BookFormat.Djvu => "DJVU",
        BookFormat.Fb2 => "FB2",
        BookFormat.Pdf => "PDF",
        _ => format.ToString().ToUpperInvariant(),
    };

    /// <summary>Extension of the copy kept in the library (archives are stored unpacked).</summary>
    public static string Extension(BookFormat format) => format switch
    {
        BookFormat.Djvu => ".djvu",
        BookFormat.Fb2 => ".fb2",
        BookFormat.Pdf => ".pdf",
        _ => "." + format.ToString().ToLowerInvariant(),
    };
}
