using System.Collections.ObjectModel;
using Books.Models;
using Books.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Books.Views;

public sealed partial class LibraryPage : Page
{
    private readonly BookGroup _reading = new(null);
    private readonly BookGroup _finished = new("Прочитанные");
    private readonly ObservableCollection<BookGroup> _sections = [];
    private Book? _menuBook;
    private bool _detailsChecked;
    private bool _importing;

    public LibraryPage()
    {
        InitializeComponent();
        SupportedFormatsText.Text = "Поддерживаемые форматы: " + BookFormats.SupportedList;

        _sections.Add(_reading);
        BookSections.Source = _sections;
        SyncSections();

        Library.Books.CollectionChanged += (_, _) =>
        {
            UpdateState();
            SyncSections();
        };
        UpdateState();
        Loaded += OnLoaded;
    }

    public LibraryService Library => App.Library;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (App.PendingImports.Count > 0)
        {
            var paths = App.PendingImports.ToList();
            App.PendingImports.Clear();
            await ImportAsync(paths);
        }

        if (_detailsChecked)
            return;
        _detailsChecked = true;
        await Library.CompleteMissingDetailsAsync();
    }

    private void UpdateState()
    {
        int count = Library.Books.Count;
        EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BooksGrid.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CountText.Text = count == 0
            ? "Добавьте первую книгу"
            : $"{count} {Ru.Plural(count, "книга", "книги", "книг")}";
    }

    // ---------- Adding books ----------

    private async void OnOpenClick(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<StorageFile> files;
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List,
            };
            foreach (string extension in BookFormats.PickerExtensions)
                picker.FileTypeFilter.Add(extension);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindow.Handle);
            files = await picker.PickMultipleFilesAsync();
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, "Не удалось открыть окно выбора файла", ex.Message);
            return;
        }

        if (files.Count > 0)
            await ImportAsync(files.Select(f => f.Path).ToList());
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_importing || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Добавить в библиотеку";
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        // DragLeave also fires when moving between child elements; hide only when really leaving the page.
        var point = e.GetPosition(this);
        if (point.X <= 1 || point.Y <= 1 || point.X >= ActualWidth - 1 || point.Y >= ActualHeight - 1)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (_importing || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        IReadOnlyList<IStorageItem> items;
        var deferral = e.GetDeferral();
        try
        {
            items = await e.DataView.GetStorageItemsAsync();
        }
        finally
        {
            deferral.Complete();
        }

        var paths = new List<string>();
        foreach (var item in items)
        {
            if (item is StorageFile file && !string.IsNullOrEmpty(file.Path))
                paths.Add(file.Path);
            else if (item is StorageFolder folder && !string.IsNullOrEmpty(folder.Path))
                paths.AddRange(FindBooksInFolder(folder.Path));
        }
        await ImportAsync(paths);
    }

    private static IEnumerable<string> FindBooksInFolder(string folder)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            return Directory.EnumerateFiles(folder, "*", options).Where(LibraryService.IsSupported).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task ImportAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            ShowMessage(InfoBarSeverity.Warning, "Книги не найдены", "В выбранной папке нет файлов поддерживаемых форматов.");
            return;
        }

        _importing = true;
        OpenButton.IsEnabled = false;
        MessageBar.IsOpen = false;
        ImportBar.IsOpen = true;

        var results = new List<ImportResult>();
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                ImportBar.Title = paths.Count == 1 ? "Добавляем книгу" : $"Добавляем книги: {i + 1} из {paths.Count}";
                ImportBar.Message = Path.GetFileName(paths[i]);
                results.Add(await Library.ImportAsync(paths[i]));
            }
        }
        finally
        {
            ImportBar.IsOpen = false;
            OpenButton.IsEnabled = true;
            _importing = false;
        }

        ReportImport(results);

        var shown = results.LastOrDefault(r => r.Status is ImportStatus.Added or ImportStatus.Duplicate)?.Book;
        if (shown is not null)
            BooksGrid.ScrollIntoView(shown);
    }

    private void ReportImport(List<ImportResult> results)
    {
        var problems = results.Where(r => r.Status != ImportStatus.Added).ToList();
        if (problems.Count == 0)
            return; // the new books are right there in the grid

        int added = results.Count - problems.Count;
        bool onlyDuplicates = problems.All(r => r.Status == ImportStatus.Duplicate);

        var lines = problems.Select(r => r.Status switch
        {
            ImportStatus.Duplicate => $"«{r.FileName}» уже есть в библиотеке.",
            ImportStatus.Unsupported => $"«{r.FileName}»: этот формат пока не поддерживается.",
            _ => $"«{r.FileName}»: {r.Message}",
        });

        string title = added > 0
            ? $"Добавлено: {added} {Ru.Plural(added, "книга", "книги", "книг")}"
            : onlyDuplicates ? "Ничего нового" : "Не удалось добавить";
        ShowMessage(onlyDuplicates ? InfoBarSeverity.Informational : InfoBarSeverity.Warning, title, string.Join("\n", lines));
    }

    private void ShowMessage(InfoBarSeverity severity, string title, string message)
    {
        MessageBar.Severity = severity;
        MessageBar.Title = title;
        MessageBar.Message = message;
        MessageBar.IsOpen = true;
    }

    // ---------- Book actions ----------

    private void OnBookClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is Book book)
            OpenBook(book);
    }

    private void OpenBook(Book book) =>
        Frame.Navigate(book.IsReflowable ? typeof(FlowReaderPage) : typeof(ReaderPage), book, new DrillInNavigationTransitionInfo());

    private void OnBookMenuOpening(object sender, object e)
    {
        _menuBook = (sender as FlyoutBase)?.Target?.DataContext as Book;
        bool finished = _menuBook?.IsFinished == true;
        FinishedMenuItem.Text = finished ? "Вернуть в читаемые" : "Отметить как прочитанную";
        FinishedMenuIcon.Glyph = finished ? "" : ""; // undo arrow : check mark
    }

    private async void OnToggleFinishedClick(object sender, RoutedEventArgs e)
    {
        if (_menuBook is not { } book)
            return;
        await Library.SetFinishedAsync(book, !book.IsFinished);
        SyncSections();
    }

    // ---------- Sections ----------

    /// <summary>
    /// Books being read keep the catalog order (recently opened first); read books follow under
    /// their own header, most recently finished first. The header shows only when there are any.
    /// </summary>
    private void SyncSections()
    {
        _reading.SyncTo(Library.Books.Where(b => !b.IsFinished).ToList());
        _finished.SyncTo(Library.Books.Where(b => b.IsFinished).OrderByDescending(b => b.FinishedAt).ToList());

        bool shown = _sections.Contains(_finished);
        if (_finished.Count > 0 && !shown)
            _sections.Add(_finished);
        else if (_finished.Count == 0 && shown)
            _sections.Remove(_finished);
    }

    private void OnReadBookClick(object sender, RoutedEventArgs e)
    {
        if (_menuBook is not null)
            OpenBook(_menuBook);
    }

    private async void OnEditBookClick(object sender, RoutedEventArgs e)
    {
        if (_menuBook is not null)
            await new EditBookDialog(_menuBook) { XamlRoot = XamlRoot }.ShowAsync();
    }

    private async void OnRemoveBookClick(object sender, RoutedEventArgs e)
    {
        if (_menuBook is not { } book)
            return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Удалить книгу?",
            Content = $"«{book.Title}» будет удалена из библиотеки вместе с копией файла в папке приложения. " +
                      "Исходный файл на компьютере останется на месте.",
            PrimaryButtonText = "Удалить",
            CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await Library.RemoveAsync(book);
    }
}
