using Books.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;

namespace Books.Views;

/// <summary>Edits title, author and cover of a book.</summary>
public sealed partial class EditBookDialog : ContentDialog
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff"];

    private readonly Book _book;
    private string? _pickedCoverPath;
    private bool _resetCover;

    public EditBookDialog(Book book)
    {
        InitializeComponent();
        _book = book;

        TitleBox.Text = book.Title;
        AuthorBox.Text = book.Author ?? "";
        CoverFrame.Background = book.PlaceholderBrush;
        PlaceholderTitle.Text = book.Title;
        CoverPreview.Source = book.CoverImage;
        ResetCoverButton.Visibility = book.IsCustomCover ? Visibility.Visible : Visibility.Collapsed;

        string details = Ru.FileSize(book.FileSize);
        if (book.PageCount > 0)
            details += $" · {book.PageCount} {Ru.Plural(book.PageCount, "страница", "страницы", "страниц")}";
        FileInfoText.Text = $"{book.OriginalFileName}\n{details}";
    }

    private async void OnPickCoverClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            ViewMode = PickerViewMode.Thumbnail,
        };
        foreach (string extension in ImageExtensions)
            picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindow.Handle);

        var file = await picker.PickSingleFileAsync();
        if (file is null)
            return;

        try
        {
            var preview = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 140 };
            using (var stream = await file.OpenReadAsync())
                await preview.SetSourceAsync(stream);

            CoverPreview.Source = preview;
            _pickedCoverPath = file.Path;
            _resetCover = false;
            ResetCoverButton.Visibility = Visibility.Visible;
            ShowError(null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            ShowError("Не удалось открыть это изображение.");
        }
    }

    private void OnResetCoverClick(object sender, RoutedEventArgs e)
    {
        _pickedCoverPath = null;
        _resetCover = _book.IsCustomCover;
        CoverPreview.Source = _book.IsCustomCover ? null : _book.CoverImage;
        ResetCoverButton.Visibility = Visibility.Collapsed;
    }

    private async void OnSaveClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            await App.Library.UpdateInfoAsync(_book, TitleBox.Text, AuthorBox.Text);
            if (_pickedCoverPath is not null)
                await App.Library.SetCustomCoverAsync(_book, _pickedCoverPath);
            else if (_resetCover)
                await App.Library.ResetCoverAsync(_book);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            ShowError("Не удалось сохранить обложку. Попробуйте другое изображение.");
            args.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void ShowError(string? message)
    {
        ErrorText.Text = message ?? "";
        ErrorText.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
