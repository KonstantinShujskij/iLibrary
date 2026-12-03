namespace Books.Models;

/// <summary>Russian text helpers.</summary>
public static class Ru
{
    /// <summary>Picks the noun form for a number: 1 книга, 2 книги, 5 книг.</summary>
    public static string Plural(long n, string one, string few, string many)
    {
        n = Math.Abs(n);
        long mod100 = n % 100;
        long mod10 = n % 10;
        if (mod100 is >= 11 and <= 14)
            return many;
        return mod10 switch
        {
            1 => one,
            >= 2 and <= 4 => few,
            _ => many,
        };
    }

    public static string FileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} КБ",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} МБ",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} ГБ",
    };
}
