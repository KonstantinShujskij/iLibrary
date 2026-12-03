using System.Collections.Specialized;
using Books.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Books.Views;

/// <summary>What a reader tells the bookmarks control about where the reader is and how to get somewhere.</summary>
public interface IBookmarkNavigator
{
    /// <summary>Points the bookmark at the current reading position.</summary>
    Task SetToCurrentPositionAsync(Bookmark bookmark);

    /// <summary>The current position, to come back to after jumping to <paramref name="target"/>; null when already there.</summary>
    Task<ReturnPoint?> CaptureReturnPointAsync(Bookmark target);

    void GoTo(Bookmark bookmark);

    void GoTo(ReturnPoint point);
}

/// <summary>A position to return to. <paramref name="State"/> belongs to the reader that made it.</summary>
public sealed record ReturnPoint(object State, string Label, string Description);

/// <summary>
/// The bookmarks button with its list, plus the "return" button that appears after jumping to a
/// bookmark. Shared by the page reader (DjVu, PDF) and the text reader (FB2).
/// </summary>
public sealed partial class BookmarksControl : UserControl
{
    private Book? _book;
    private IBookmarkNavigator? _navigator;
    private ReturnPoint? _returnPoint;
    private TextBox? _editingNameBox;

    public BookmarksControl()
    {
        InitializeComponent();
    }

    public void Attach(Book book, IBookmarkNavigator navigator)
    {
        Detach();
        _book = book;
        _navigator = navigator;
        BookmarkList.ItemsSource = book.Bookmarks;
        book.Bookmarks.CollectionChanged += OnBookmarksChanged;
        UpdateEmptyState();
    }

    public void Detach()
    {
        if (_book is null)
            return;
        _book.Bookmarks.CollectionChanged -= OnBookmarksChanged;
        foreach (var bookmark in _book.Bookmarks)
            bookmark.CancelEdit();
        _book = null;
        _navigator = null;
    }

    private void OnBookmarksChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    private void UpdateEmptyState() =>
        NoBookmarksText.Visibility = _book is { Bookmarks.Count: > 0 } ? Visibility.Collapsed : Visibility.Visible;

    private static Task SaveAsync() => App.Library.SaveAsync();

    // ---------- Add, jump, return ----------

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        if (_book is null || _navigator is null)
            return;
        var bookmark = new Bookmark { Name = Bookmark.NextDefaultName(_book.Bookmarks) };
        await _navigator.SetToCurrentPositionAsync(bookmark);
        _book.Bookmarks.Add(bookmark);
        BookmarkList.ScrollIntoView(bookmark);
        await SaveAsync();
    }

    private async void OnBookmarkClick(object sender, ItemClickEventArgs e)
    {
        if (_navigator is null || e.ClickedItem is not Bookmark { IsEditing: false } bookmark)
            return;
        BookmarksFlyout.Hide();

        // Only the first jump sets the way back: after several jumps it still leads to where reading stopped.
        _returnPoint ??= await _navigator.CaptureReturnPointAsync(bookmark);
        UpdateReturnButton();
        _navigator.GoTo(bookmark);
    }

    private void OnReturnClick(object sender, RoutedEventArgs e)
    {
        if (_navigator is null || _returnPoint is not { } point)
            return;
        _returnPoint = null;
        UpdateReturnButton();
        _navigator.GoTo(point);
    }

    private void UpdateReturnButton()
    {
        if (_returnPoint is not { } point)
        {
            ReturnButton.Visibility = Visibility.Collapsed;
            return;
        }
        ReturnText.Text = point.Label;
        ToolTipService.SetToolTip(ReturnButton, point.Description);
        AutomationProperties.SetName(ReturnButton, point.Description);
        ReturnButton.Visibility = Visibility.Visible;
    }

    // ---------- Row buttons ----------

    private async void OnPinClick(object sender, RoutedEventArgs e)
    {
        if (_navigator is null || sender is not FrameworkElement { DataContext: Bookmark bookmark })
            return;
        await _navigator.SetToCurrentPositionAsync(bookmark);
        await SaveAsync();
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_book is null || sender is not FrameworkElement { DataContext: Bookmark bookmark })
            return;
        _book.Bookmarks.Remove(bookmark);
        await SaveAsync();
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (_book is null || sender is not FrameworkElement { DataContext: Bookmark bookmark })
            return;
        foreach (var other in _book.Bookmarks.Where(b => b != bookmark))
            other.CancelEdit();
        bookmark.BeginEdit();

        if (NameBoxOf(sender) is { } box)
        {
            _editingNameBox = box;
            // The box only becomes visible with this layout pass; focus it right after.
            DispatcherQueue.TryEnqueue(() =>
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            });
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Bookmark bookmark })
            return;
        bookmark.CommitEdit(NameBoxOf(sender)?.Text ?? bookmark.Name);
        await SaveAsync();
    }

    // ---------- Editing the name ----------

    private async void OnNameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: Bookmark bookmark } box)
            return;
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            bookmark.CommitEdit(box.Text);
            await SaveAsync();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            bookmark.CancelEdit();
        }
    }

    private async void OnNameLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: Bookmark { IsEditing: true } bookmark } box)
            return;
        // A click on the row's save button takes focus first: let that button finish,
        // otherwise the edit would end here and the button would vanish under the pointer.
        if (FocusManager.GetFocusedElement(XamlRoot) is Button { DataContext: var target } && target == bookmark)
            return;
        bookmark.CommitEdit(box.Text);
        await SaveAsync();
    }

    private async void OnFlyoutClosed(object sender, object e)
    {
        // Closing the list keeps a name that was being typed, as clicking elsewhere would.
        if (_editingNameBox is { DataContext: Bookmark { IsEditing: true } bookmark } box)
        {
            bookmark.CommitEdit(box.Text);
            await SaveAsync();
        }
        _editingNameBox = null;
    }

    /// <summary>The name box in the same bookmark row as a row button.</summary>
    private static TextBox? NameBoxOf(object rowButton) =>
        ((rowButton as FrameworkElement)?.Parent as Panel)?.Children.OfType<TextBox>().FirstOrDefault();
}
