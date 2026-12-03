using System.Text.Json.Serialization;

namespace Books.Models;

/// <summary>
/// A named place in a book: a page in DjVu/PDF, or a text block (paragraph, heading…) in FB2.
/// </summary>
public sealed class Bookmark : ObservableObject
{
    public const string DefaultNamePrefix = "Закладка ";

    private string _name = "";
    private int _page;
    private int? _block;
    private double _progress;
    private string? _section;
    private bool _isEditing;
    private string _nameBeforeEdit = "";

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    /// <summary>Paged books: zero-based page index.</summary>
    public int Page
    {
        get => _page;
        set
        {
            if (SetProperty(ref _page, value))
                OnPropertyChanged(nameof(LocationText));
        }
    }

    /// <summary>Reflowable books: index of the text block at the top of the screen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Block
    {
        get => _block;
        set
        {
            if (SetProperty(ref _block, value))
                OnPropertyChanged(nameof(LocationText));
        }
    }

    /// <summary>Reflowable books: how far into the book, 0..1 (pages do not exist there).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double Progress
    {
        get => _progress;
        set
        {
            if (SetProperty(ref _progress, value))
                OnPropertyChanged(nameof(LocationText));
        }
    }

    /// <summary>Reflowable books: the chapter heading above the bookmark, if any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Section
    {
        get => _section;
        set
        {
            if (SetProperty(ref _section, value))
                OnPropertyChanged(nameof(LocationText));
        }
    }

    /// <summary>"Стр. 150" for pages, "23% · Глава 3" for text.</summary>
    [JsonIgnore]
    public string LocationText
    {
        get
        {
            if (Block is null)
                return $"Стр. {Page + 1}";
            string percent = $"{Math.Round(Progress * 100)}%";
            return string.IsNullOrWhiteSpace(Section) ? percent : $"{percent} · {Section}";
        }
    }

    /// <summary>True while the name is being edited in place.</summary>
    [JsonIgnore]
    public bool IsEditing
    {
        get => _isEditing;
        private set
        {
            if (SetProperty(ref _isEditing, value))
                OnPropertyChanged(nameof(IsNotEditing));
        }
    }

    [JsonIgnore]
    public bool IsNotEditing => !IsEditing;

    public void BeginEdit()
    {
        _nameBeforeEdit = Name;
        IsEditing = true;
    }

    /// <summary>Keeps the new name; an empty one restores the old.</summary>
    public void CommitEdit(string name)
    {
        if (!IsEditing)
            return;
        Name = string.IsNullOrWhiteSpace(name) ? _nameBeforeEdit : name.Trim();
        IsEditing = false;
    }

    public void CancelEdit()
    {
        if (!IsEditing)
            return;
        Name = _nameBeforeEdit;
        IsEditing = false;
    }

    /// <summary>"Закладка N" with the smallest N not taken yet.</summary>
    public static string NextDefaultName(IEnumerable<Bookmark> existing)
    {
        var taken = existing.Select(b => b.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        int n = 1;
        while (taken.Contains(DefaultNamePrefix + n))
            n++;
        return DefaultNamePrefix + n;
    }
}
