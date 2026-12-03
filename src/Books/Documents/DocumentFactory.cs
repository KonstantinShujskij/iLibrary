using Books.Documents.Djvu;
using Books.Documents.Pdf;
using Books.Models;

namespace Books.Documents;

public static class DocumentFactory
{
    public static async Task<IBookDocument> OpenAsync(string path, BookFormat format, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
            throw new BookDocumentException("Файл книги не найден в папке библиотеки.");

        try
        {
            return format switch
            {
                BookFormat.Djvu => await DjvuDocument.OpenAsync(path, cancellationToken),
                BookFormat.Pdf => await PdfBookDocument.OpenAsync(path, cancellationToken),
                _ => throw new BookDocumentException($"Формат {BookFormats.Label(format)} пока не поддерживается."),
            };
        }
        catch (DllNotFoundException ex)
        {
            throw new BookDocumentException(
                "Не найден модуль чтения DjVu (libdjvulibre.dll). Соберите его скриптом native\\build-djvulibre.ps1.", ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new BookDocumentException("Модуль чтения DjVu (libdjvulibre.dll) устарел или повреждён.", ex);
        }
    }
}
