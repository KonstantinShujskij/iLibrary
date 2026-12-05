using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace Books.Documents.Pdf;

/// <summary>A PDF rendered by the PDF engine built into Windows (Windows.Data.Pdf).</summary>
public sealed class PdfBookDocument : IBookDocument
{
    private const int WrongPassword = unchecked((int)0x8007052B);
    private const int BmpHeaderSize = 54;
    private const uint ProbeWidth = 200;

    // Output pixels the engine produces per requested unit: DestinationWidth is in "DIPs" that it
    // scales by a factor of its own choosing (seen: 1.8 on a 200% display). A property of the system
    // rather than the file, so it is measured once with a tiny render and shared by all documents.
    private static double? _pixelsPerUnit;

    private readonly FileStream _file;
    private readonly IRandomAccessStream _stream;
    private readonly PdfDocument _pdf;
    private readonly PageSize[] _pageSizes;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PdfTextLayer _text;
    private byte[] _rows = [];
    private bool _disposed;

    private PdfBookDocument(string path, FileStream file, IRandomAccessStream stream, PdfDocument pdf, PageSize[] pageSizes)
    {
        _file = file;
        _stream = stream;
        _pdf = pdf;
        _pageSizes = pageSizes;
        _text = new PdfTextLayer(path);
    }

    public int PageCount => _pageSizes.Length;

    public Task<PageText> GetPageTextAsync(int pageIndex, CancellationToken cancellationToken = default) =>
        _text.ReadAsync(pageIndex, cancellationToken);

    public static async Task<PdfBookDocument> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        // Our own stream (rather than StorageFile) so the file is released on Dispose
        // and can still be deleted from the library while open.
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var stream = file.AsRandomAccessStream();
        try
        {
            var pdf = await PdfDocument.LoadFromStreamAsync(stream).AsTask(cancellationToken);
            if (pdf.PageCount == 0)
                throw new BookDocumentException("В документе нет страниц.");
            var sizes = await Task.Run(() => ReadPageSizes(pdf), cancellationToken);
            _pixelsPerUnit ??= await MeasurePixelsPerUnitAsync(pdf);
            return new PdfBookDocument(path, file, stream, pdf, sizes);
        }
        catch (Exception ex) when (ex.HResult == WrongPassword)
        {
            Close(file, stream);
            throw new BookDocumentException("PDF защищён паролем — такие файлы пока не открываются.", ex);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            Close(file, stream);
            throw new BookDocumentException("Файл PDF повреждён или не поддерживается.", ex);
        }
        catch
        {
            Close(file, stream);
            throw;
        }
    }

    private static PageSize[] ReadPageSizes(PdfDocument pdf)
    {
        var sizes = new PageSize[pdf.PageCount];
        for (uint i = 0; i < pdf.PageCount; i++)
        {
            using var page = pdf.GetPage(i);
            sizes[i] = new PageSize(Math.Max(1, (int)Math.Round(page.Size.Width)), Math.Max(1, (int)Math.Round(page.Size.Height)));
        }
        return sizes;
    }

    private static async Task<double> MeasurePixelsPerUnitAsync(PdfDocument pdf)
    {
        using var page = pdf.GetPage(0);
        using var output = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(output, Options(ProbeWidth, ProbeWidth));
        using var reader = new DataReader(output.GetInputStreamAt(0)) { ByteOrder = ByteOrder.LittleEndian };
        await reader.LoadAsync(BmpHeaderSize);
        var header = new byte[BmpHeaderSize];
        reader.ReadBytes(header);
        int width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(18));
        return width > 0 ? (double)width / ProbeWidth : 1;
    }

    public PageSize GetPageSize(int pageIndex) => _pageSizes[pageIndex];

    public async Task<RenderedPage> RenderPageAsync(int pageIndex, int width, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
        width = Math.Max(1, width);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => RenderAsync(pageIndex, width), cancellationToken);
        }
        catch (COMException ex)
        {
            throw new BookDocumentException($"Не удалось показать страницу {pageIndex + 1}.", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RenderedPage> RenderAsync(int pageIndex, int width)
    {
        using var page = _pdf.GetPage((uint)pageIndex);
        var size = _pageSizes[pageIndex];
        double scale = _pixelsPerUnit ?? 1;
        uint destWidth = (uint)Math.Max(1, Math.Round(width / scale));
        uint destHeight = (uint)Math.Max(1, Math.Round((double)destWidth * size.Height / size.Width));

        // Vector rendering straight at the target size, as uncompressed BMP to keep reading cheap.
        using var output = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(output, Options(destWidth, destHeight));
        return await ReadBmpAsync(output);
    }

    private static PdfPageRenderOptions Options(uint width, uint height) => new()
    {
        DestinationWidth = width,
        DestinationHeight = height,
        BackgroundColor = Color.FromArgb(255, 255, 255, 255),
        IsIgnoringHighContrast = true,
        BitmapEncoderId = BitmapEncoder.BmpEncoderId,
    };

    /// <summary>
    /// Reads the engine's uncompressed 32-bit BMP into a page, flipping rows into place.
    /// DataReader's buffer is native and freed on Dispose, so no large garbage is left behind.
    /// </summary>
    private async Task<RenderedPage> ReadBmpAsync(IRandomAccessStream output)
    {
        using var reader = new DataReader(output.GetInputStreamAt(0));
        uint total = await reader.LoadAsync((uint)output.Size);
        if (total < BmpHeaderSize)
            throw new BookDocumentException("Пустое изображение страницы PDF.");

        var header = new byte[BmpHeaderSize];
        reader.ReadBytes(header);
        int pixelOffset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(10));
        int width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(18));
        int height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(22));
        short bitsPerPixel = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(28));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(30));
        if (header[0] != 'B' || header[1] != 'M' || bitsPerPixel != 32 || compression is not (0 or 3) ||
            width <= 0 || height == 0 || pixelOffset < BmpHeaderSize)
            throw new BookDocumentException("Неожиданный формат изображения страницы PDF.");

        if (pixelOffset > BmpHeaderSize)
            reader.ReadBuffer((uint)(pixelOffset - BmpHeaderSize)); // extended header

        bool bottomUp = height > 0;
        height = Math.Abs(height);
        var page = new RenderedPage(width, height);
        int stride = page.Stride;

        // A block of rows at a time: few interop calls, small reusable buffer.
        int rowsPerBlock = Math.Max(1, (256 * 1024) / stride);
        if (_rows.Length != rowsPerBlock * stride)
            _rows = new byte[rowsPerBlock * stride];

        for (int row = 0; row < height; row += rowsPerBlock)
        {
            int count = Math.Min(rowsPerBlock, height - row);
            byte[] block = count == rowsPerBlock ? _rows : new byte[count * stride];
            reader.ReadBytes(block);
            for (int k = 0; k < count; k++)
            {
                int fileRow = row + k;
                int targetRow = bottomUp ? height - 1 - fileRow : fileRow;
                var source = block.AsSpan(k * stride, stride);
                var target = page.Pixels.AsSpan(targetRow * stride, stride);
                source.CopyTo(target);
                // BMP alpha is undefined (often 0); the page is opaque.
                for (int i = 3; i < stride; i += 4)
                    target[i] = 255;
            }
        }
        return page;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // Wait for a render in progress; the reader disposes documents off the UI thread.
        _gate.Wait();
        Close(_file, _stream);
        _gate.Release();
        _text.Dispose();
    }

    private static void Close(FileStream file, IRandomAccessStream stream)
    {
        stream.Dispose();
        file.Dispose();
    }
}
