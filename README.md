# iLibrary

**English** · [Русский](README.ru.md)

A lightweight, modern e-book reader for Windows 10/11, built with WinUI 3 and .NET 10.
It reads DjVu, FB2 (including `.fb2.zip` and `.fbz`) and PDF; EPUB is next.

The interface is currently in Russian.

## Features

- **Library.** Add books with the Open button (Ctrl+O), by dragging files or whole folders onto
  the window, or by starting `Books.exe path\to\book`. The file is copied into the app's own folder
  (FB2 archives are unpacked); the original stays where it was. Adding the same file twice is detected.
- **Read books.** "Mark as read" in a book's "…" menu moves it below a divider into the
  "Read" section (most recently finished first); "Back to reading" moves it back.
- **Cover, title, author.** FB2 books bring their own; PDF title and author come from the
  metadata when present; DjVu and PDF covers are rendered from the first page. Edit them in
  "…" → "Edit…", including a cover image of your own.
- **Reading DjVu and PDF.** Continuous scrolling, go to page, zoom (Ctrl+wheel, Ctrl+/−,
  Ctrl+0 for fit width, "Whole page"), ←/→ to turn pages, Esc to go back. PDF is rendered as
  vectors at the exact display size by the PDF engine built into Windows (`Windows.Data.Pdf`).
  Password-protected PDFs are not supported yet.
- **Reading FB2.** Text laid out for the window with hyphenation (an own algorithm for Russian),
  table of contents, pop-up footnotes, epigraphs, poems, tables and images. The "Aa" button sets
  the theme (auto, light, sepia, dark), font and size (Ctrl+/−, Ctrl+wheel), line spacing, column
  width and justification; settings are shared by all books.
- **Bookmarks (DjVu, PDF and FB2).** The ribbon button opens the list: "Add bookmark" places
  "Bookmark N" at the current position; click a bookmark to go there, the pencil renames it in place,
  the pin moves it to the current position, the cross deletes it. DjVu/PDF bookmarks remember a page,
  FB2 bookmarks a place in the text ("23% · Chapter 3"). After a jump, the "↶" button takes you back
  to where you were reading before the first jump.
- **Selecting and copying text.** In DjVu and PDF, drag over the page to select words of the hidden
  text layer (the OCR text of a scan, or the PDF's own text), also across pages: holding the mouse at
  the window edge scrolls on. Double-click selects a word; Ctrl+C or right-click → "Copy" copies.
  Copied text reads on: words broken at a line end are joined, paragraphs stay apart, running headers
  of the pages in between are left out. A scan without a text layer has nothing to select. In FB2,
  select as in a browser and copy with Ctrl+C or the right-click menu.
- **Reading position** is remembered for every book, also when the window moves between monitors.

Data lives in `%LOCALAPPDATA%\Books`: `library.json`, `settings.json`, `Books\`, `Covers\` and
`WebView2\` (cache of the FB2 engine).

## Building

You need the .NET 10 SDK and Visual Studio Build Tools with the C++ (MSVC) workload.
FB2 is shown through Microsoft Edge WebView2, which comes with Windows 11 and updated Windows 10.

1. Build the DjVu decoder (once):

   ```powershell
   powershell -ExecutionPolicy Bypass -File native\build-djvulibre.ps1
   ```

   This produces `native\bin\x64\libdjvulibre.dll`, which the app build copies next to the exe.

2. Build and run the app:

   ```powershell
   dotnet run --project src\Books\Books.csproj -p:Platform=x64
   ```

3. Run the tests (FB2 parsing, PDF metadata, hyphenation, text layer and selection):

   ```powershell
   dotnet test tests\Books.Tests
   ```

For development, the `BOOKS_DATA_DIR` environment variable points the app at another library
folder, so a test copy never touches your real library.

## Project layout

| Folder | Contents |
|---|---|
| `src/Books/Views` | Library, page reader (DjVu, PDF), text reader (FB2), bookmarks, book dialog |
| `src/Books/Services` | Library (copying, `library.json`, covers), reader settings, paths, images |
| `src/Books/Documents` | `IBookDocument` for paged formats, `IFlowDocument` for text formats; `Djvu/`, `Fb2/`, `Pdf/`, hyphenation |
| `src/Books/Assets/Reader` | `reader.css` and `reader.js`: styling and logic of the text inside WebView2 |
| `native/djvulibre` | DjVuLibre 3.5.30.1 sources (`libdjvu` only) |
| `tests/Books.Tests` | Format tests (xUnit) |
| `tools/make-icon.py` | Draws the app icon (Pillow) |

A new paged format is an `IBookDocument` implementation; a text format (EPUB) is an
`IFlowDocument`, plus a line in `BookFormats`.

## License

iLibrary is free software: you can redistribute it and/or modify it under the terms of the
[GNU General Public License](LICENSE) as published by the Free Software Foundation, either
version 3 of the License, or (at your option) any later version. It is distributed WITHOUT ANY
WARRANTY.

DjVu support uses DjVuLibre (GPL v2 or later). Third-party components and their licenses are
listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
