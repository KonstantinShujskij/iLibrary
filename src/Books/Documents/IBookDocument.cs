namespace Books.Documents;

/// <summary>A paged (fixed-layout) book: DjVu now, PDF later.</summary>
public interface IBookDocument : IDisposable
{
    int PageCount { get; }

    /// <summary>Page size in the document's own pixels (only the aspect ratio matters).</summary>
    PageSize GetPageSize(int pageIndex);

    /// <summary>Renders a page scaled to <paramref name="width"/> pixels as BGRA8.</summary>
    Task<RenderedPage> RenderPageAsync(int pageIndex, int width, CancellationToken cancellationToken = default);

    /// <summary>The page's text layer for selecting and copying; empty for scans without recognized text.</summary>
    Task<PageText> GetPageTextAsync(int pageIndex, CancellationToken cancellationToken = default);
}

public readonly record struct PageSize(int Width, int Height);

/// <summary>BGRA8 pixels. Dispose hands the buffer back for the next page.</summary>
public sealed class RenderedPage : IDisposable
{
    // Page buffers are tens of megabytes, and every one dropped stays in memory until a full GC.
    // Pages of a book differ by a few rows, so sizes are rounded up and a couple of buffers are
    // kept for reuse. (ArrayPool would round to powers of two and keep many more.)
    private const int Granularity = 4 << 20;
    private const int MaxSpares = 2;
    private static readonly Lock SpareGate = new();
    private static readonly List<byte[]> Spares = [];

    private byte[]? _pixels;

    public RenderedPage(int width, int height)
    {
        Width = width;
        Height = height;
        _pixels = Rent(Length);
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride => Width * 4;

    public int Length => Stride * Height;

    public byte[] Pixels => _pixels ?? throw new ObjectDisposedException(nameof(RenderedPage));

    public void Dispose()
    {
        if (_pixels is null)
            return;
        lock (SpareGate)
        {
            Spares.Add(_pixels);
            if (Spares.Count > MaxSpares)
                Spares.RemoveAt(0);
        }
        _pixels = null;
    }

    private static byte[] Rent(int length)
    {
        lock (SpareGate)
        {
            // Reuse only buffers that are not wastefully large (e.g. a huge one from a zoomed-in page).
            int index = Spares.FindIndex(b => b.Length >= length && b.Length <= length + length / 4 + Granularity);
            if (index >= 0)
            {
                var spare = Spares[index];
                Spares.RemoveAt(index);
                return spare;
            }
        }
        return GC.AllocateUninitializedArray<byte>((length + Granularity - 1) / Granularity * Granularity);
    }
}

public sealed class BookDocumentException(string message, Exception? inner = null) : Exception(message, inner);
