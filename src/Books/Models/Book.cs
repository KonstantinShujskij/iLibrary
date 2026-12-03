using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Serialization;
using Books.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace Books.Models;

public sealed class Book : ObservableObject
{
    private string _title = "";
    private string? _author;
    private string? _coverFileName;
    private int _pageCount;
    private int _lastPage;
    private int _lastBlock;
    private double _readProgress;
    private DateTimeOffset? _lastOpenedAt;
    private DateTimeOffset? _finishedAt;

    private ObservableCollection<Bookmark> _bookmarks = [];

    private BitmapImage? _coverImage;
    private bool _coverLoading;
    private Brush? _placeholderBrush;

    public string Id { get; set; } = "";

    public BookFormat Format { get; set; }

    /// <summary>File name inside the library's Books folder.</summary>
    public string FileName { get; set; } = "";

    public string OriginalFileName { get; set; } = "";

    public long FileSize { get; set; }

    public string? Hash { get; set; }

    public DateTimeOffset AddedAt { get; set; }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string? Author
    {
        get => _author;
        set
        {
            if (SetProperty(ref _author, value))
                OnPropertyChanged(nameof(AuthorDisplay));
        }
    }

    /// <summary>File name inside the library's Covers folder, or null for the generated placeholder.</summary>
    public string? CoverFileName
    {
        get => _coverFileName;
        set
        {
            if (!SetProperty(ref _coverFileName, value))
                return;
            _coverImage = null;
            OnPropertyChanged(nameof(CoverImage));
            OnPropertyChanged(nameof(HasCover));
            OnPropertyChanged(nameof(ShowPlaceholder));
        }
    }

    /// <summary>True when the user picked the cover image; false when it was taken from the book.</summary>
    public bool IsCustomCover { get; set; }

    public int PageCount
    {
        get => _pageCount;
        set
        {
            if (SetProperty(ref _pageCount, value))
                OnProgressChanged();
        }
    }

    /// <summary>Zero-based index of the page the reader was on.</summary>
    public int LastPage
    {
        get => _lastPage;
        set
        {
            if (SetProperty(ref _lastPage, value))
                OnProgressChanged();
        }
    }

    /// <summary>Reflowable books: index of the text block at the top of the screen.</summary>
    public int LastBlock
    {
        get => _lastBlock;
        set => SetProperty(ref _lastBlock, value);
    }

    /// <summary>Reflowable books: how far the reader has scrolled, 0..1.</summary>
    public double ReadProgress
    {
        get => _readProgress;
        set
        {
            if (SetProperty(ref _readProgress, value))
                OnProgressChanged();
        }
    }

    /// <summary>When the reader marked the book as read; null while it is still being read.</summary>
    public DateTimeOffset? FinishedAt
    {
        get => _finishedAt;
        set
        {
            if (!SetProperty(ref _finishedAt, value))
                return;
            OnPropertyChanged(nameof(IsFinished));
            OnProgressChanged();
        }
    }

    /// <summary>Read books live in their own section of the catalog.</summary>
    [JsonIgnore]
    public bool IsFinished => FinishedAt is not null;

    /// <summary>Paged books: user bookmarks, in the order they were added.</summary>
    public ObservableCollection<Bookmark> Bookmarks
    {
        get => _bookmarks;
        set => _bookmarks = value ?? []; // older catalogs have no bookmarks
    }

    public DateTimeOffset? LastOpenedAt
    {
        get => _lastOpenedAt;
        set
        {
            if (SetProperty(ref _lastOpenedAt, value))
                OnProgressChanged();
        }
    }

    [JsonIgnore]
    public string FilePath => Path.Combine(AppPaths.BooksFolder, FileName);

    [JsonIgnore]
    public string? CoverPath => CoverFileName is null ? null : Path.Combine(AppPaths.CoversFolder, CoverFileName);

    [JsonIgnore]
    public bool HasCover => CoverFileName is not null;

    [JsonIgnore]
    public bool ShowPlaceholder => !HasCover;

    [JsonIgnore]
    public string AuthorDisplay => string.IsNullOrWhiteSpace(Author) ? "Автор не указан" : Author;

    [JsonIgnore]
    public string FormatLabel => BookFormats.Label(Format);

    [JsonIgnore]
    public DateTimeOffset RecentAt => LastOpenedAt > AddedAt ? LastOpenedAt.Value : AddedAt;

    [JsonIgnore]
    public bool IsReflowable => BookFormats.IsReflowable(Format);

    [JsonIgnore]
    public double Progress
    {
        get
        {
            if (LastOpenedAt is null)
                return 0;
            if (IsReflowable)
                return Math.Clamp(ReadProgress * 100, 0, 100);
            return PageCount > 0 ? Math.Clamp((LastPage + 1) * 100.0 / PageCount, 0, 100) : 0;
        }
    }

    [JsonIgnore]
    public bool HasProgress => !IsFinished && Progress > 0;

    [JsonIgnore]
    public string ProgressText
    {
        get
        {
            if (IsFinished)
                return "Прочитана";
            if (IsReflowable)
                return LastOpenedAt is null ? "Не начата" : $"Прочитано {Math.Round(ReadProgress * 100)}%";
            if (PageCount <= 0)
                return FormatLabel;
            if (LastOpenedAt is null)
                return $"{PageCount} {Ru.Plural(PageCount, "страница", "страницы", "страниц")}";
            return $"Стр. {LastPage + 1} из {PageCount}";
        }
    }

    [JsonIgnore]
    public Brush PlaceholderBrush => _placeholderBrush ??= CreatePlaceholderBrush();

    [JsonIgnore]
    public ImageSource? CoverImage
    {
        get
        {
            if (_coverImage is null && CoverPath is not null && !_coverLoading)
                _ = LoadCoverAsync(CoverPath);
            return _coverImage;
        }
    }

    /// <summary>Screen readers announce catalog cards by the item's text.</summary>
    public override string ToString() => string.IsNullOrWhiteSpace(Author) ? Title : $"{Title}, {Author}";

    private void OnProgressChanged()
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(ProgressText));
    }

    private async Task LoadCoverAsync(string path)
    {
        _coverLoading = true;
        try
        {
            // Load through a stream: no file lock, no stale URI cache when the cover changes.
            byte[] bytes = await File.ReadAllBytesAsync(path);
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);

            var image = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = 200,
            };
            await image.SetSourceAsync(stream);

            if (CoverPath == path)
            {
                _coverImage = image;
                OnPropertyChanged(nameof(CoverImage));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // Missing or broken cover file: the placeholder stays visible.
        }
        finally
        {
            _coverLoading = false;
        }
    }

    private static readonly (Color From, Color To)[] Palette =
    [
        (Color.FromArgb(255, 0x4F, 0x46, 0xE5), Color.FromArgb(255, 0x8B, 0x5C, 0xF6)),
        (Color.FromArgb(255, 0x0F, 0x76, 0x6E), Color.FromArgb(255, 0x2D, 0xB3, 0x9C)),
        (Color.FromArgb(255, 0xB4, 0x45, 0x0F), Color.FromArgb(255, 0xE8, 0x8E, 0x3A)),
        (Color.FromArgb(255, 0x9D, 0x17, 0x4D), Color.FromArgb(255, 0xDB, 0x5B, 0x8A)),
        (Color.FromArgb(255, 0x1E, 0x40, 0xAF), Color.FromArgb(255, 0x4F, 0x86, 0xE6)),
        (Color.FromArgb(255, 0x3F, 0x62, 0x12), Color.FromArgb(255, 0x84, 0xA9, 0x3A)),
        (Color.FromArgb(255, 0x5B, 0x43, 0x30), Color.FromArgb(255, 0xA4, 0x7E, 0x5E)),
        (Color.FromArgb(255, 0x33, 0x41, 0x55), Color.FromArgb(255, 0x6B, 0x78, 0x8C)),
    ];

    private Brush CreatePlaceholderBrush()
    {
        // FNV-1a: stable across runs, unlike string.GetHashCode.
        uint hash = 2166136261;
        foreach (char c in Id)
            hash = (hash ^ c) * 16777619;
        hash ^= hash >> 16; // FNV's low bits are poorly mixed
        var (from, to) = Palette[hash % (uint)Palette.Length];

        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop { Color = from, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = to, Offset = 1 });
        return brush;
    }
}
