using System.Runtime.InteropServices;

namespace Books.Documents.Djvu;

/// <summary>P/Invoke declarations for the DjVuLibre "ddjvuapi" (libdjvu/ddjvuapi.h).</summary>
internal static unsafe partial class DjvuNative
{
    private const string Lib = "libdjvulibre";

    // ddjvu_status_t
    public const int JOB_NOTSTARTED = 0;
    public const int JOB_STARTED = 1;
    public const int JOB_OK = 2;
    public const int JOB_FAILED = 3;
    public const int JOB_STOPPED = 4;

    // ddjvu_message_tag_t
    public const int MSG_ERROR = 0;

    // ddjvu_render_mode_t
    public const int RENDER_COLOR = 0;

    // ddjvu_format_style_t
    public const int FORMAT_RGBMASK32 = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct MessageAny
    {
        public int Tag;
        public nint Context;
        public nint Document;
        public nint Page;
        public nint Job;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MessageError
    {
        public MessageAny Any;
        public nint Message;
        public nint Function;
        public nint Filename;
        public int Lineno;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PageInfo
    {
        public int Width;
        public int Height;
        public int Dpi;
        public int Rotation;
        public int Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int X;
        public int Y;
        public uint W;
        public uint H;
    }

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint ddjvu_context_create(string programname);

    [LibraryImport(Lib)]
    public static partial void ddjvu_context_release(nint context);

    // C "unsigned long" is 32-bit on Windows.
    [LibraryImport(Lib)]
    public static partial void ddjvu_cache_set_size(nint context, uint cachesize);

    [LibraryImport(Lib)]
    public static partial nint ddjvu_message_peek(nint context);

    [LibraryImport(Lib)]
    public static partial void ddjvu_message_pop(nint context);

    [LibraryImport(Lib)]
    public static partial void ddjvu_message_set_callback(
        nint context, delegate* unmanaged[Cdecl]<nint, nint, void> callback, nint closure);

    [LibraryImport(Lib)]
    public static partial int ddjvu_job_status(nint job);

    [LibraryImport(Lib)]
    public static partial void ddjvu_job_release(nint job);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint ddjvu_document_create_by_filename_utf8(nint context, string filename, int cache);

    [LibraryImport(Lib)]
    public static partial nint ddjvu_document_job(nint document);

    [LibraryImport(Lib)]
    public static partial int ddjvu_document_get_pagenum(nint document);

    [LibraryImport(Lib)]
    public static partial int ddjvu_document_get_pageinfo_imp(nint document, int pageno, PageInfo* info, uint infosz);

    [LibraryImport(Lib)]
    public static partial nint ddjvu_page_create_by_pageno(nint document, int pageno);

    [LibraryImport(Lib)]
    public static partial nint ddjvu_page_job(nint page);

    [LibraryImport(Lib)]
    public static partial int ddjvu_page_get_width(nint page);

    [LibraryImport(Lib)]
    public static partial int ddjvu_page_get_height(nint page);

    [LibraryImport(Lib)]
    public static partial int ddjvu_page_render(
        nint page, int mode, Rect* pagerect, Rect* renderrect, nint pixelformat, uint rowsize, byte* imagebuffer);

    [LibraryImport(Lib)]
    public static partial nint ddjvu_format_create(int style, int nargs, uint* args);

    [LibraryImport(Lib)]
    public static partial void ddjvu_format_set_row_order(nint format, int topToBottom);

    [LibraryImport(Lib)]
    public static partial void ddjvu_format_set_y_direction(nint format, int topToBottom);

    [LibraryImport(Lib)]
    public static partial void ddjvu_format_release(nint format);

    // Hidden text (miniexp S-expressions)
    public const nint MiniexpNil = 0;
    public const nint MiniexpDummy = 2;

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint ddjvu_document_get_pagetext(nint document, int pageno, string maxdetail);

    [LibraryImport(Lib)]
    public static partial void ddjvu_miniexp_release(nint document, nint expr);

    [LibraryImport(Lib)]
    public static partial nint miniexp_pname(nint p, int width);

    [LibraryImport(Lib)]
    public static partial nint miniexp_to_str(nint p);

    [LibraryImport(Lib)]
    public static partial nint minivar_alloc();

    [LibraryImport(Lib)]
    public static partial void minivar_free(nint v);

    [LibraryImport(Lib)]
    public static partial nint* minivar_pointer(nint v);

    // Macros in ddjvuapi.h
    public static void ddjvu_document_release(nint document) => ddjvu_job_release(ddjvu_document_job(document));

    public static void ddjvu_page_release(nint page) => ddjvu_job_release(ddjvu_page_job(page));

    public static int ddjvu_document_get_pageinfo(nint document, int pageno, out PageInfo info)
    {
        PageInfo result;
        int status = ddjvu_document_get_pageinfo_imp(document, pageno, &result, (uint)sizeof(PageInfo));
        info = result;
        return status;
    }
}
