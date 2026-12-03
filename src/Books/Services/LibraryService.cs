using System.Buffers;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Books.Documents;
using Books.Documents.Fb2;
using Books.Documents.Pdf;
using Books.Models;

namespace Books.Services;

/// <summary>
/// The catalog: book files are copied into the app's own folder, metadata lives in library.json.
/// Must be used from the UI thread (it owns the observable collection).
/// </summary>
public sealed partial class LibraryService
{
    private const int CoverRenderWidth = 480;
    private const uint CustomCoverMaxWidth = 600;

    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly Lock _fileGate = new();

    public ObservableCollection<Book> Books { get; } = [];

    public void Load()
    {
        AppPaths.EnsureCreated();
        if (!File.Exists(AppPaths.LibraryFile))
            return;

        try
        {
            string json = File.ReadAllText(AppPaths.LibraryFile);
            var data = JsonSerializer.Deserialize(json, LibraryJsonContext.Default.LibraryData);
            foreach (var book in (data?.Books ?? []).OrderByDescending(b => b.RecentAt))
                Books.Add(book);
        }
        catch (JsonException)
        {
            // Keep the damaged catalog for manual recovery and start with an empty one.
            File.Move(AppPaths.LibraryFile, $"{AppPaths.LibraryFile}.broken-{DateTime.Now:yyyyMMdd-HHmmss}");
        }
    }

    public async Task SaveAsync()
    {
        string json = Serialize();
        await _saveGate.WaitAsync();
        try
        {
            await Task.Run(() => WriteCatalog(json));
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public void SaveNow() => WriteCatalog(Serialize());

    /// <summary>For scanning dropped folders: book files only, no unrelated archives.</summary>
    public static bool IsSupported(string path) => BookFormats.IsBookFile(path);

    public async Task<ImportResult> ImportAsync(string sourcePath)
    {
        string displayName = Path.GetFileName(sourcePath);
        if (!BookFormats.TryGetFormat(sourcePath, out var format))
            return new ImportResult(ImportStatus.Unsupported, displayName);

        string id = Guid.NewGuid().ToString("N");
        string fileName = id + BookFormats.Extension(format);
        string destPath = Path.Combine(AppPaths.BooksFolder, fileName);

        string hash;
        long size;
        try
        {
            AppPaths.EnsureCreated();
            (hash, size) = await Task.Run(() => BookFormats.IsArchive(sourcePath)
                ? ExtractAndHash(sourcePath, destPath)
                : CopyAndHash(sourcePath, destPath));
        }
        catch (BookDocumentException ex)
        {
            TryDelete(destPath);
            return new ImportResult(ImportStatus.Failed, displayName, Message: ex.Message);
        }
        catch (InvalidDataException)
        {
            TryDelete(destPath);
            return new ImportResult(ImportStatus.Failed, displayName, Message: "архив повреждён");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(destPath);
            return new ImportResult(ImportStatus.Failed, displayName, Message: "не удалось скопировать файл");
        }

        var existing = Books.FirstOrDefault(b => b.Hash == hash);
        if (existing is not null)
        {
            TryDelete(destPath);
            return new ImportResult(ImportStatus.Duplicate, displayName, existing);
        }

        var book = new Book
        {
            Id = id,
            Format = format,
            FileName = fileName,
            OriginalFileName = displayName,
            FileSize = size,
            Hash = hash,
            AddedAt = DateTimeOffset.Now,
            Title = TitleFromFileName(sourcePath),
        };

        try
        {
            await ReadDetailsAsync(book, isImport: true);
        }
        catch (BookDocumentException ex) when (ex.InnerException is DllNotFoundException or EntryPointNotFoundException)
        {
            // No decoder yet: keep the book; cover and page count are filled in later.
        }
        catch (BookDocumentException ex)
        {
            TryDelete(destPath);
            return new ImportResult(ImportStatus.Failed, displayName, Message: ex.Message);
        }

        Books.Insert(0, book);
        await SaveAsync();
        return new ImportResult(ImportStatus.Added, displayName, book);
    }

    /// <summary>Fills page count and cover for DjVu books imported while the decoder was unavailable.</summary>
    public async Task CompleteMissingDetailsAsync()
    {
        bool changed = false;
        foreach (var book in Books.ToList())
        {
            if (book.Format != BookFormat.Djvu || (book.PageCount > 0 && book.HasCover))
                continue;
            try
            {
                await ReadDetailsAsync(book, isImport: false);
                changed = true;
            }
            catch (BookDocumentException)
            {
                // Still unreadable: try again next launch.
            }
        }
        if (changed)
            await SaveAsync();
    }

    public async Task UpdateInfoAsync(Book book, string title, string? author)
    {
        book.Title = string.IsNullOrWhiteSpace(title) ? TitleFromFileName(book.OriginalFileName) : title.Trim();
        book.Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim();
        await SaveAsync();
    }

    public async Task SetCustomCoverAsync(Book book, string imagePath)
    {
        string name = NewCoverName(book);
        await ImageCodec.SaveScaledJpegAsync(imagePath, Path.Combine(AppPaths.CoversFolder, name), CustomCoverMaxWidth);
        ReplaceCover(book, name);
        book.IsCustomCover = true;
        await SaveAsync();
    }

    /// <summary>Goes back to the cover that comes with the book (or its first page).</summary>
    public async Task ResetCoverAsync(Book book)
    {
        string? name = null;
        try
        {
            name = await CoverFromBookAsync(book);
        }
        catch (Exception ex) when (ex is BookDocumentException or IOException or System.Runtime.InteropServices.COMException)
        {
            // Fall back to the generated placeholder.
        }
        ReplaceCover(book, name);
        book.IsCustomCover = false;
        await SaveAsync();
    }

    /// <summary>Moves the book to the "read" section, or back to the books being read.</summary>
    public async Task SetFinishedAsync(Book book, bool finished)
    {
        book.FinishedAt = finished ? DateTimeOffset.Now : null;
        await SaveAsync();
    }

    public async Task MarkOpenedAsync(Book book)
    {
        book.LastOpenedAt = DateTimeOffset.Now;
        int index = Books.IndexOf(book);
        if (index > 0)
            Books.Move(index, 0);
        await SaveAsync();
    }

    public async Task RemoveAsync(Book book)
    {
        Books.Remove(book);
        await SaveAsync();
        TryDelete(book.FilePath);
        if (book.CoverPath is not null)
            TryDelete(book.CoverPath);
    }

    private static async Task ReadDetailsAsync(Book book, bool isImport)
    {
        if (book.Format == BookFormat.Fb2)
        {
            var info = await Fb2Book.ReadInfoAsync(book.FilePath);
            if (isImport)
            {
                book.Title = info.Title ?? book.Title;
                book.Author = info.Authors;
            }
            if (!book.HasCover && info.Cover is not null)
                book.CoverFileName = await SaveCoverImageAsync(info.Cover, book);
            return;
        }

        if (book.Format == BookFormat.Pdf && isImport)
        {
            var info = await PdfMetadata.ReadAsync(book.FilePath);
            book.Title = info.Title ?? book.Title;
            book.Author = info.Authors;
        }

        using var document = await DocumentFactory.OpenAsync(book.FilePath, book.Format);
        book.PageCount = document.PageCount;
        if (!book.HasCover)
            book.CoverFileName = await RenderCoverAsync(document, book);
    }

    private static async Task<string?> CoverFromBookAsync(Book book)
    {
        if (book.Format == BookFormat.Fb2)
        {
            var info = await Fb2Book.ReadInfoAsync(book.FilePath);
            return info.Cover is null ? null : await SaveCoverImageAsync(info.Cover, book);
        }
        using var document = await DocumentFactory.OpenAsync(book.FilePath, book.Format);
        return await RenderCoverAsync(document, book);
    }

    /// <summary>A cover image stored inside the book; a broken one just means no cover.</summary>
    private static async Task<string?> SaveCoverImageAsync(byte[] image, Book book)
    {
        string name = NewCoverName(book);
        try
        {
            await ImageCodec.SaveScaledJpegAsync(image, Path.Combine(AppPaths.CoversFolder, name), CustomCoverMaxWidth);
            return name;
        }
        catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            TryDelete(Path.Combine(AppPaths.CoversFolder, name));
            return null;
        }
    }

    private static async Task<string> RenderCoverAsync(IBookDocument document, Book book)
    {
        using var page = await document.RenderPageAsync(0, CoverRenderWidth);
        string name = NewCoverName(book);
        await ImageCodec.SaveJpegAsync(page, Path.Combine(AppPaths.CoversFolder, name));
        return name;
    }

    private static void ReplaceCover(Book book, string? newName)
    {
        string? oldPath = book.CoverPath;
        book.CoverFileName = newName;
        if (oldPath is not null && oldPath != book.CoverPath)
            TryDelete(oldPath);
    }

    // A fresh name per change, so an image already shown is never overwritten under the same name.
    private static string NewCoverName(Book book) => $"{book.Id}-{DateTime.UtcNow.Ticks:x}.jpg";

    private static (string Hash, long Size) CopyAndHash(string sourcePath, string destPath)
    {
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return CopyAndHash(source, destPath);
    }

    /// <summary>Unpacks the book from a .fb2.zip / .fbz archive (the largest .fb2 inside).</summary>
    private static (string Hash, long Size) ExtractAndHash(string archivePath, string destPath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = archive.Entries
            .Where(e => e.FullName.EndsWith(".fb2", StringComparison.OrdinalIgnoreCase))
            .MaxBy(e => e.Length)
            ?? throw new BookDocumentException("в архиве нет книги FB2");
        using var source = entry.Open();
        return CopyAndHash(source, destPath);
    }

    private static (string Hash, long Size) CopyAndHash(Stream source, string destPath)
    {
        using var dest = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                dest.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return (Convert.ToHexString(hash.GetHashAndReset()), dest.Length);
    }

    private static string TitleFromFileName(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (name.EndsWith(".fb2", StringComparison.OrdinalIgnoreCase)) // book.fb2.zip
            name = name[..^4];
        name = name.Replace('_', ' ');
        if (!name.Contains(' ') && name.Count(c => c == '-') >= 2) // "Kak-privesti-dela-v-poryadok"
            name = name.Replace('-', ' ');
        name = ExtraSpaces().Replace(name, " ").Trim();
        return name.Length > 0 ? name : "Без названия";
    }

    private string Serialize()
    {
        // Relaxed escaping keeps Cyrillic titles readable in library.json instead of \uXXXX.
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            JsonSerializer.Serialize(writer, new LibraryData { Books = [.. Books] }, LibraryJsonContext.Default.LibraryData);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private void WriteCatalog(string json)
    {
        lock (_fileGate)
        {
            AppPaths.EnsureCreated();
            string temp = AppPaths.LibraryFile + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, AppPaths.LibraryFile, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leftover files do no harm.
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex ExtraSpaces();
}

public enum ImportStatus
{
    Added,
    Duplicate,
    Unsupported,
    Failed,
}

public sealed record ImportResult(ImportStatus Status, string FileName, Book? Book = null, string? Message = null);

public sealed class LibraryData
{
    public int Version { get; set; } = 1;

    public List<Book> Books { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(LibraryData))]
internal sealed partial class LibraryJsonContext : JsonSerializerContext;
