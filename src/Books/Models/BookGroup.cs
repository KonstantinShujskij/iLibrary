using System.Collections.ObjectModel;

namespace Books.Models;

/// <summary>A section of the catalog: the books being read (no header) or the read ones.</summary>
public sealed class BookGroup(string? title) : ObservableCollection<Book>
{
    public string? Title { get; } = title;

    public bool HasHeader => Title is not null;

    /// <summary>Makes this group contain exactly <paramref name="books"/>, in order, moving rather than recreating items.</summary>
    public void SyncTo(IReadOnlyList<Book> books)
    {
        for (int i = 0; i < books.Count; i++)
        {
            int at = IndexOf(books[i]);
            if (at == i)
                continue;
            if (at >= 0)
                Move(at, i);
            else
                Insert(i, books[i]);
        }
        while (Count > books.Count)
            RemoveAt(Count - 1);
    }
}
