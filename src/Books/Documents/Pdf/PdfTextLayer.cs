using UglyToad.PdfPig.Content;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace Books.Documents.Pdf;

/// <summary>
/// Words of PDF pages, read with PdfPig: Windows.Data.Pdf only renders. The file is opened on the
/// first request, so reading without selecting costs nothing.
/// </summary>
internal sealed class PdfTextLayer(string path) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private FileStream? _file;
    private PigDocument? _document;
    private bool _unreadable;
    private bool _disposed;

    public async Task<PageText> ReadAsync(int pageIndex, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed || _unreadable)
                return PageText.Empty;
            return await Task.Run(() => Read(pageIndex), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private PageText Read(int pageIndex)
    {
        try
        {
            if (_document is null)
            {
                _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                _document = PigDocument.Open(_file);
            }
            return FromPage(_document.GetPage(pageIndex + 1));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // PdfPig does not read every PDF that Windows can show: then there is just no text to select.
            if (_document is null)
                _unreadable = true;
            return PageText.Empty;
        }
    }

    private static PageText FromPage(Page page)
    {
        var crop = page.CropBox.Bounds;
        if (crop.Width <= 0 || crop.Height <= 0)
            return PageText.Empty;
        int rotation = ((page.Rotation.Value % 360) + 360) % 360;

        var words = new List<TextWord>();
        int line = 0;
        (double Center, double Height)? previous = null;
        foreach (var word in page.GetWords())
        {
            if (string.IsNullOrWhiteSpace(word.Text))
                continue;

            // Page fractions with the origin at the top left, before the page's own rotation.
            var b = word.BoundingBox;
            double left = (b.Left - crop.Left) / crop.Width;
            double right = (b.Right - crop.Left) / crop.Width;
            double top = 1 - (b.Top - crop.Bottom) / crop.Height;
            double bottom = 1 - (b.Bottom - crop.Bottom) / crop.Height;

            // PDF has no lines: a word whose middle is off the previous one's by half a line starts a new one.
            double center = (top + bottom) / 2, height = bottom - top;
            if (previous is var (prevCenter, prevHeight) && Math.Abs(center - prevCenter) > Math.Max(height, prevHeight) * 0.5)
                line++;
            previous = (center, height);

            var (l, t, r, bt) = Rotate(left, top, right, bottom, rotation);
            words.Add(new TextWord(word.Text, l, t, r, bt, line));
        }
        return new PageText(words);
    }

    /// <summary>Maps a rectangle on the unrotated page to the page as displayed (rotated clockwise).</summary>
    private static (double Left, double Top, double Right, double Bottom) Rotate(double l, double t, double r, double b, int rotation) => rotation switch
    {
        90 => (1 - b, l, 1 - t, r),
        180 => (1 - r, 1 - b, 1 - l, 1 - t),
        270 => (t, 1 - r, b, 1 - l),
        _ => (l, t, r, b),
    };

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            _disposed = true;
            _document?.Dispose();
            _file?.Dispose();
            _document = null;
            _file = null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
