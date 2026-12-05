using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Books.Documents.Djvu.DjvuNative;

namespace Books.Documents.Djvu;

/// <summary>
/// A DjVu document decoded by DjVuLibre. All native calls for one document are serialized
/// on a lock and run on thread-pool threads; DjVuLibre decodes in its own threads and reports
/// progress through the context's message queue.
/// </summary>
public sealed unsafe class DjvuDocument : IBookDocument
{
    private static readonly TimeSpan MessagePollInterval = TimeSpan.FromMilliseconds(100);

    private readonly Lock _gate = new();
    private readonly AutoResetEvent _messageSignal = new(false);
    private GCHandle _self;
    private nint _context;
    private nint _document;
    private nint _format;
    private PageSize[] _pageSizes = [];
    private string? _lastError;
    private bool _disposed;

    private DjvuDocument()
    {
    }

    public int PageCount => _pageSizes.Length;

    public static Task<DjvuDocument> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => Open(path), cancellationToken);

    private static DjvuDocument Open(string path)
    {
        var doc = new DjvuDocument();
        try
        {
            doc.Initialize(path);
            return doc;
        }
        catch
        {
            doc.Dispose();
            throw;
        }
    }

    private void Initialize(string path)
    {
        lock (_gate)
        {
            _context = ddjvu_context_create("Books");
            if (_context == 0)
                throw new BookDocumentException("Не удалось инициализировать декодер DjVu.");

            _self = GCHandle.Alloc(this, GCHandleType.Weak);
            ddjvu_message_set_callback(_context, &OnMessagePosted, GCHandle.ToIntPtr(_self));
            ddjvu_cache_set_size(_context, 24 * 1024 * 1024);

            _document = ddjvu_document_create_by_filename_utf8(_context, path, 1);
            if (_document == 0)
                throw new BookDocumentException("Не удалось открыть файл DjVu.");

            if (WaitForJob(ddjvu_document_job(_document)) != JOB_OK)
                throw new BookDocumentException(ErrorText("Файл повреждён или не является документом DjVu."));

            int count = ddjvu_document_get_pagenum(_document);
            if (count <= 0)
                throw new BookDocumentException("В документе нет страниц.");

            _pageSizes = new PageSize[count];
            for (int i = 0; i < count; i++)
                _pageSizes[i] = ReadPageSize(i);

            // 32-bit pixels laid out in memory as B, G, R, A (A forced to 255 by the xor mask).
            uint* masks = stackalloc uint[] { 0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000 };
            _format = ddjvu_format_create(FORMAT_RGBMASK32, 4, masks);
            ddjvu_format_set_row_order(_format, 1);
            ddjvu_format_set_y_direction(_format, 1);
        }
    }

    private PageSize ReadPageSize(int pageIndex)
    {
        int status;
        PageInfo info;
        while ((status = ddjvu_document_get_pageinfo(_document, pageIndex, out info)) < JOB_OK)
            WaitForMessage();

        if (status != JOB_OK || info.Width <= 0 || info.Height <= 0)
        {
            // A broken page should not make the whole book unreadable.
            return pageIndex > 0 ? _pageSizes[pageIndex - 1] : new PageSize(1000, 1414);
        }
        return new PageSize(info.Width, info.Height);
    }

    public PageSize GetPageSize(int pageIndex) => _pageSizes[pageIndex];

    public Task<RenderedPage> RenderPageAsync(int pageIndex, int width, CancellationToken cancellationToken = default) =>
        Task.Run(() => RenderPage(pageIndex, width, cancellationToken), cancellationToken);

    private RenderedPage RenderPage(int pageIndex, int width, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
        width = Math.Max(1, width);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            nint page = ddjvu_page_create_by_pageno(_document, pageIndex);
            if (page == 0)
                throw new BookDocumentException($"Не удалось открыть страницу {pageIndex + 1}.");
            try
            {
                int status = WaitForJob(ddjvu_page_job(page));

                int pageWidth = ddjvu_page_get_width(page);
                int pageHeight = ddjvu_page_get_height(page);
                if (pageWidth <= 0 || pageHeight <= 0)
                    (pageWidth, pageHeight) = (_pageSizes[pageIndex].Width, _pageSizes[pageIndex].Height);

                int height = Math.Max(1, (int)Math.Round((double)width * pageHeight / pageWidth));
                var result = new RenderedPage(width, height);

                bool rendered = false;
                if (status == JOB_OK)
                {
                    var rect = new Rect { X = 0, Y = 0, W = (uint)width, H = (uint)height };
                    fixed (byte* pixels = result.Pixels)
                        rendered = ddjvu_page_render(page, RENDER_COLOR, &rect, &rect, _format, (uint)result.Stride, pixels) != 0;
                }
                if (!rendered)
                    result.Pixels.AsSpan(0, result.Length).Fill(0xFF); // blank white page

                return result;
            }
            finally
            {
                ddjvu_page_release(page);
            }
        }
    }

    public Task<PageText> GetPageTextAsync(int pageIndex, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadPageText(pageIndex), cancellationToken);

    private PageText ReadPageText(int pageIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            nint text;
            while ((text = ddjvu_document_get_pagetext(_document, pageIndex, "word")) == MiniexpDummy)
                WaitForMessage();
            if (text == MiniexpNil)
                return PageText.Empty; // a scan without recognized text

            try
            {
                // Printed form of the expression; held in a GC root while we copy it out.
                nint root = minivar_alloc();
                try
                {
                    nint printed = miniexp_pname(text, 0);
                    *minivar_pointer(root) = printed;
                    string? sexp = Marshal.PtrToStringUTF8(miniexp_to_str(printed));
                    var size = _pageSizes[pageIndex];
                    return sexp is null ? PageText.Empty : DjvuTextLayer.Parse(sexp, size.Width, size.Height);
                }
                finally
                {
                    minivar_free(root);
                }
            }
            finally
            {
                ddjvu_miniexp_release(_document, text);
            }
        }
    }

    private int WaitForJob(nint job)
    {
        int status;
        while ((status = ddjvu_job_status(job)) < JOB_OK)
            WaitForMessage();
        DrainMessages();
        return status;
    }

    private void WaitForMessage()
    {
        // The callback signals new messages; the timeout is a safety net against a missed signal.
        if (ddjvu_message_peek(_context) == 0)
            _messageSignal.WaitOne(MessagePollInterval);
        DrainMessages();
    }

    private void DrainMessages()
    {
        nint message;
        while ((message = ddjvu_message_peek(_context)) != 0)
        {
            var any = Marshal.PtrToStructure<MessageAny>(message);
            if (any.Tag == MSG_ERROR)
            {
                var error = Marshal.PtrToStructure<MessageError>(message);
                _lastError = Marshal.PtrToStringUTF8(error.Message);
            }
            ddjvu_message_pop(_context);
        }
    }

    private string ErrorText(string fallback) =>
        string.IsNullOrWhiteSpace(_lastError) ? fallback : $"{fallback} ({_lastError})";

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMessagePosted(nint context, nint closure)
    {
        // Runs on a DjVuLibre thread: an exception escaping here would crash the process.
        try
        {
            if (closure != 0 && GCHandle.FromIntPtr(closure).Target is DjvuDocument doc)
                doc._messageSignal.Set();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_context != 0)
                ddjvu_message_set_callback(_context, null, 0);
            if (_format != 0)
                ddjvu_format_release(_format);
            if (_document != 0)
                ddjvu_document_release(_document);
            if (_context != 0)
                ddjvu_context_release(_context);
            _format = _document = _context = 0;

            if (_self.IsAllocated)
                _self.Free();
            _messageSignal.Dispose();
        }
    }
}
