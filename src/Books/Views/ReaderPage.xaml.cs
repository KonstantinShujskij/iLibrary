using System.Runtime.InteropServices.WindowsRuntime;
using Books.Documents;
using Books.Models;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WinRT;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace Books.Views;

/// <summary>
/// Continuous vertical reader for paged books. Pages are laid out on a canvas at exact positions
/// (sizes are known up front) and only the pages near the viewport get elements and bitmaps.
/// </summary>
public sealed partial class ReaderPage : Page, IBookmarkNavigator
{
    private const double Gutter = 24;
    private const double PageGap = 16;
    private const double MinZoom = 0.2;
    private const double MaxZoom = 5;
    private const int MaxRenderWidth = 3600;
    private static readonly TimeSpan RenderDelayAfterZoom = TimeSpan.FromMilliseconds(120);
    private static readonly double[] ZoomSteps = [0.25, 0.33, 0.5, 0.67, 0.75, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5];

    private enum FitMode { Width, Page, Custom }

    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _renderSignal = new(0);
    private readonly Dictionary<int, PageView> _realized = [];
    private readonly Stack<PageView> _pool = new();
    private readonly BitmapPool _bitmaps = new();

    private Book? _book;
    private IBookDocument? _document;
    private PageSize[] _sizes = [];
    private double[] _tops = [];
    private double[] _widths = [];
    private double[] _heights = [];
    private double _referenceWidth = 1;
    private double _contentWidth;
    private double _zoom = 1;
    private FitMode _fitMode = FitMode.Width;
    private bool _layoutReady;
    private int _currentPage = -1;
    private bool _updatingPageBox;
    private double? _pendingOffsetY;
    private DateTime _renderNotBefore;

    public ReaderPage()
    {
        InitializeComponent();
        AddZoomShortcut(VirtualKey.Add, ZoomIn);
        AddZoomShortcut((VirtualKey)187, ZoomIn);   // '=' / '+' key
        AddZoomShortcut(VirtualKey.Subtract, ZoomOut);
        AddZoomShortcut((VirtualKey)189, ZoomOut);  // '-' key
        AddZoomShortcut(VirtualKey.Number0, () => SetZoom(1, FitMode.Width));
        AddZoomShortcut(VirtualKey.NumberPad0, () => SetZoom(1, FitMode.Width));
        AddNavigationShortcuts();
        AddTextShortcut(VirtualKey.C, CopySelection);
        AddTextShortcut(VirtualKey.Insert, CopySelection);
        AddTextShortcut(VirtualKey.A, () => SelectPage(_currentPage));
    }

    private int PageCount => _sizes.Length;

    private double ViewportWidth => Scroller.ViewportWidth > 0 ? Scroller.ViewportWidth : Scroller.ActualWidth;

    private double ViewportHeight => Scroller.ViewportHeight > 0 ? Scroller.ViewportHeight : Scroller.ActualHeight;

    private double OffsetY => AnchorOffset ?? _pendingOffsetY ?? Scroller.VerticalOffset;

    // ---------- Lifetime ----------

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not Book book)
            return;
        _book = book;

        TitleText.Text = book.Title;
        AuthorText.Text = book.Author ?? "";
        AuthorText.Visibility = string.IsNullOrWhiteSpace(book.Author) ? Visibility.Collapsed : Visibility.Visible;

        IBookDocument document;
        try
        {
            document = await DocumentFactory.OpenAsync(book.FilePath, book.Format, _lifetime.Token);
        }
        catch (BookDocumentException ex)
        {
            ShowError(ex.Message);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_lifetime.IsCancellationRequested)
        {
            document.Dispose();
            return;
        }

        _document = document;
        _sizes = Enumerable.Range(0, document.PageCount).Select(document.GetPageSize).ToArray();
        _referenceWidth = _sizes.GroupBy(s => s.Width).MaxBy(g => g.Count())!.Key;

        book.PageCount = document.PageCount;
        await App.Library.MarkOpenedAsync(book);
        if (_lifetime.IsCancellationRequested)
            return;

        LoadingPanel.Visibility = Visibility.Collapsed;
        PageNavigation.Visibility = Visibility.Visible;
        ZoomControls.Visibility = Visibility.Visible;
        Bookmarks.Attach(book, this);
        Bookmarks.Visibility = Visibility.Visible;
        PageBox.Maximum = PageCount;
        PageCountText.Text = $"из {PageCount}";
        UpdateZoomText();

        XamlRoot.Changed += OnXamlRootChanged;
        TryStartReading();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _lifetime.Cancel();
        ReleaseHold();
        EndDrag();
        _hintTimer?.Stop();
        _selection = null;
        _texts.Clear();
        _textLoads.Clear();
        if (XamlRoot is not null)
            XamlRoot.Changed -= OnXamlRootChanged;
        Bookmarks.Detach();

        _ = App.Library.SaveAsync();

        foreach (var view in _realized.Values)
            view.Clear(_bitmaps);
        _realized.Clear();
        _bitmaps.Clear();
        // Page bitmaps are large native allocations behind small managed wrappers;
        // collect now so the memory goes back when the book is closed, not someday.
        GC.Collect();

        // A render may still be running on a pool thread; Dispose waits for it, so keep it off the UI thread.
        var document = _document;
        _document = null;
        if (document is not null)
            _ = Task.Run(document.Dispose);
    }

    private void TryStartReading()
    {
        if (_layoutReady || _document is null || ViewportWidth <= 0 || ViewportHeight <= 0)
            return;

        // Take the saved page before the first layout: laying out makes the scroller report
        // "top of the book", and that would already count as the current page.
        int savedPage = Math.Clamp(_book?.LastPage ?? 0, 0, PageCount - 1);
        if (savedPage > 0)
            HoldPosition(new Anchor(savedPage, 0, PageStart: true));

        _layoutReady = true;
        ComputeLayout();
        ApplyHold();
        UpdateVisiblePages();
        Scroller.Focus(FocusState.Programmatic);
        _ = RenderLoopAsync(_lifetime.Token);
    }

    // ---------- Holding the reading position ----------

    // The ScrollViewer learns the book's new height only after a layout pass. A scroll made right
    // after opening the book, or right after the window changed size (e.g. moved to a bigger
    // monitor, where pages grow), is cut short at the old height and lands many pages earlier.
    // So the position is held here as "page + how far into it" and applied on every layout pass
    // until the scroller really sits there. While held it counts as the current position, so
    // nothing overwrites the saved page with a wrong one.
    private static readonly TimeSpan HoldTimeout = TimeSpan.FromSeconds(3);
    private Anchor? _anchor;
    private DateTime _anchorSince;

    /// <summary>A reading position that survives relayout: a page and how far down into it (0..1).</summary>
    private readonly record struct Anchor(int Page, double Fraction, bool PageStart = false);

    private double? AnchorOffset => _anchor is { } anchor && anchor.Page < _tops.Length ? OffsetOf(anchor) : null;

    private double OffsetOf(Anchor anchor) => anchor.PageStart
        ? PageOffset(anchor.Page)
        : _tops[anchor.Page] + anchor.Fraction * _heights[anchor.Page];

    private Anchor AnchorAtCurrentPosition()
    {
        double y = OffsetY;
        int page = PageAt(y);
        return new Anchor(page, (y - _tops[page]) / _heights[page]);
    }

    private void HoldPosition(Anchor anchor)
    {
        if (_anchor is null)
            Scroller.LayoutUpdated += OnHoldLayoutUpdated;
        _anchor = anchor;
        _anchorSince = DateTime.UtcNow;
    }

    private void OnHoldLayoutUpdated(object? sender, object e) => ApplyHold();

    private void ApplyHold()
    {
        if (AnchorOffset is not double target)
            return;
        target = Math.Min(target, Math.Max(0, PageCanvas.Height - ViewportHeight));
        if (Math.Abs(Scroller.VerticalOffset - target) < 1)
        {
            ReleaseHold();
            UpdateVisiblePages();
            return;
        }
        if (DateTime.UtcNow - _anchorSince > HoldTimeout)
        {
            ReleaseHold(); // give up rather than fight the user
            return;
        }
        if (Scroller.ScrollableHeight + 1 >= target)
            Scroller.ChangeView(null, target, null, disableAnimation: true);
    }

    private void ReleaseHold()
    {
        if (_anchor is null)
            return;
        _anchor = null;
        Scroller.LayoutUpdated -= OnHoldLayoutUpdated;
    }

    private void ShowError(string message)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => App.MainWindow.GoBack();

    // ---------- Layout ----------

    private void ComputeLayout()
    {
        int count = PageCount;
        if (_tops.Length != count)
        {
            _tops = new double[count];
            _widths = new double[count];
            _heights = new double[count];
        }

        double viewportWidth = ViewportWidth;
        double columnWidth = Math.Max(100, viewportWidth - 2 * Gutter) * _zoom;
        double scale = columnWidth / _referenceWidth;

        double y = Gutter;
        double widest = 0;
        for (int i = 0; i < count; i++)
        {
            // Oversized pages (spreads, inserts) are shrunk to the column width.
            double pageScale = Math.Min(scale, columnWidth / _sizes[i].Width);
            _widths[i] = _sizes[i].Width * pageScale;
            _heights[i] = _sizes[i].Height * pageScale;
            _tops[i] = y;
            y += _heights[i] + PageGap;
            widest = Math.Max(widest, _widths[i]);
        }

        _contentWidth = Math.Max(viewportWidth, widest + 2 * Gutter);
        PageCanvas.Width = _contentWidth;
        PageCanvas.Height = y - PageGap + Gutter;

        foreach (var view in _realized.Values)
            PlaceView(view);

        // Let the ScrollViewer pick up the new extent before anyone scrolls to a new offset.
        Scroller.UpdateLayout();
    }

    private double PageLeft(int index) => (_contentWidth - _widths[index]) / 2;

    private int PageAt(double y)
    {
        int index = Array.BinarySearch(_tops, y);
        if (index < 0)
            index = ~index - 1;
        return Math.Clamp(index, 0, PageCount - 1);
    }

    private void PlaceView(PageView view)
    {
        int i = view.Index;
        Canvas.SetLeft(view.Root, PageLeft(i));
        Canvas.SetTop(view.Root, _tops[i]);
        view.Root.Width = _widths[i];
        view.Root.Height = _heights[i];
        double rasterScale = XamlRoot?.RasterizationScale ?? 1;
        view.TargetPixelWidth = (int)Math.Min(MaxRenderWidth, Math.Ceiling(_widths[i] * rasterScale));
    }

    private void UpdateVisiblePages()
    {
        if (!_layoutReady)
            return;

        // Keep a third of a screen above and half a screen below ready.
        double top = OffsetY;
        int first = PageAt(top - ViewportHeight * 0.33);
        int last = PageAt(top + ViewportHeight * 1.5);

        foreach (int index in _realized.Keys.Where(i => i < first || i > last).ToList())
        {
            var view = _realized[index];
            _realized.Remove(index);
            view.Clear(_bitmaps);
            _pool.Push(view);
        }

        for (int i = first; i <= last; i++)
        {
            if (_realized.ContainsKey(i))
                continue;
            var view = _pool.Count > 0 ? _pool.Pop() : CreateView();
            view.Show(i);
            _realized[i] = view;
            PlaceView(view);
            view.SetHighlights(HighlightsOn(i));
        }

        UpdateCurrentPage();
        SignalRender();
    }

    private PageView CreateView()
    {
        var view = new PageView();
        PageCanvas.Children.Add(view.Root);
        return view;
    }

    private void UpdateCurrentPage()
    {
        if (!_layoutReady)
            return;

        double top = OffsetY;
        int page = top >= Scroller.ScrollableHeight - 2 && Scroller.ScrollableHeight > 0
            ? PageAt(top + ViewportHeight - Gutter - 1)   // at the very end, the last visible page counts
            : PageAt(top + ViewportHeight * 0.3);
        if (page == _currentPage)
            return;

        _currentPage = page;
        _updatingPageBox = true;
        PageBox.Value = page + 1;
        _updatingPageBox = false;
        PreviousButton.IsEnabled = page > 0;
        NextButton.IsEnabled = page < PageCount - 1;
        if (_book is not null)
            _book.LastPage = page;
    }

    // ---------- Scrolling ----------

    private double PageOffset(int index) => index == 0 ? 0 : _tops[index] - PageGap / 2;

    private void ScrollToPage(int index) => ScrollTo(null, PageOffset(Math.Clamp(index, 0, PageCount - 1)));

    private void ScrollTo(double? x, double y)
    {
        ReleaseHold(); // an explicit scroll wins over a held position
        y = Math.Clamp(y, 0, Math.Max(0, Scroller.ScrollableHeight));
        _pendingOffsetY = y;
        if (x is double h)
            x = Math.Clamp(h, 0, Math.Max(0, Scroller.ScrollableWidth));
        if (!Scroller.ChangeView(x, y, null, disableAnimation: true) || Math.Abs(y - Scroller.VerticalOffset) < 0.5)
            _pendingOffsetY = null;
    }

    private void OnScrollerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!e.IsIntermediate)
            _pendingOffsetY = null;
        UpdateVisiblePages();
        // Scrolling under a mouse that holds a selection drags the selection along.
        if (_drag is { Moved: true } drag)
            UpdateDrag(ViewToDocument(drag.ViewPoint));
    }

    private void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_layoutReady)
        {
            TryStartReading();
            return;
        }

        // Keep the line at the top of the screen in place. Several size changes come in a row when
        // the window moves to another monitor; while a position is already held (or the saved page
        // is still being restored), keep that one rather than re-reading a half-updated offset.
        var anchor = _anchor ?? AnchorAtCurrentPosition();
        HoldPosition(anchor);
        if (_fitMode == FitMode.Page)
            _zoom = FitPageZoom(anchor.Page);
        ComputeLayout();
        ApplyHold();
        UpdateVisiblePages();
        UpdateZoomText();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        // The window may have moved to a monitor with a different scale: re-render sharp.
        if (!_layoutReady)
            return;
        foreach (var view in _realized.Values)
            PlaceView(view);
        SignalRender();
    }

    // ---------- Keyboard ----------

    private static readonly VirtualKey[] NavigationKeys =
    [
        VirtualKey.PageDown, VirtualKey.PageUp, VirtualKey.Space, VirtualKey.Home, VirtualKey.End,
        VirtualKey.Up, VirtualKey.Down, VirtualKey.Left, VirtualKey.Right, VirtualKey.Escape,
    ];

    // Page-level accelerators work even when nothing has keyboard focus (e.g. right after opening).
    private void AddNavigationShortcuts()
    {
        foreach (var key in NavigationKeys)
        {
            foreach (var modifiers in key == VirtualKey.Space
                         ? new[] { VirtualKeyModifiers.None, VirtualKeyModifiers.Shift }
                         : new[] { VirtualKeyModifiers.None })
            {
                var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
                accelerator.Invoked += (_, args) =>
                {
                    // Leave keys to the page number box while the user types in it.
                    if (FocusManager.GetFocusedElement(XamlRoot) is TextBox)
                        return;
                    args.Handled = HandleNavigationKey(key, modifiers == VirtualKeyModifiers.Shift);
                };
                KeyboardAccelerators.Add(accelerator);
            }
        }
    }

    // When the reading area has focus, take the keys before the ScrollViewer does.
    private void OnScrollerPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Up or VirtualKey.Down)
            return; // native fine scrolling
        bool shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                      & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (NavigationKeys.Contains(e.Key))
            e.Handled = HandleNavigationKey(e.Key, shift);
    }

    private bool HandleNavigationKey(VirtualKey key, bool shift)
    {
        if (key == VirtualKey.Escape)
        {
            // The first Escape drops the selection, the next one closes the book.
            if (_selection is not null)
            {
                ClearSelection();
                return true;
            }
            return App.MainWindow.GoBack();
        }
        if (!_layoutReady)
            return false;

        bool noHorizontalScroll = Scroller.ScrollableWidth < 1;
        switch (key)
        {
            case VirtualKey.PageDown:
                ScrollBy(ViewportHeight * 0.9);
                return true;
            case VirtualKey.PageUp:
                ScrollBy(-ViewportHeight * 0.9);
                return true;
            case VirtualKey.Space:
                ScrollBy((shift ? -1 : 1) * ViewportHeight * 0.9);
                return true;
            case VirtualKey.Down:
                ScrollBy(64);
                return true;
            case VirtualKey.Up:
                ScrollBy(-64);
                return true;
            case VirtualKey.Home:
                GoToPage(0);
                return true;
            case VirtualKey.End:
                GoToPage(PageCount - 1);
                return true;
            case VirtualKey.Left when noHorizontalScroll:
                GoToPage(_currentPage - 1);
                return true;
            case VirtualKey.Right when noHorizontalScroll:
                GoToPage(_currentPage + 1);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Smooth scroll; repeated presses add up instead of restarting from the animated position.</summary>
    private void ScrollBy(double delta)
    {
        double target = Math.Clamp(OffsetY + delta, 0, Math.Max(0, Scroller.ScrollableHeight));
        _pendingOffsetY = target;
        Scroller.ChangeView(null, target, null);
        UpdateVisiblePages();
    }

    // ---------- Page navigation ----------

    private void GoToPage(int index)
    {
        if (!_layoutReady)
            return;
        ScrollToPage(index);
        UpdateVisiblePages();
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e) => GoToPage(_currentPage - 1);

    private void OnNextClick(object sender, RoutedEventArgs e) => GoToPage(_currentPage + 1);

    private void OnPageBoxValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updatingPageBox || !_layoutReady)
            return;
        if (double.IsNaN(args.NewValue))
        {
            _updatingPageBox = true;
            sender.Value = _currentPage + 1;
            _updatingPageBox = false;
            return;
        }
        GoToPage((int)Math.Round(args.NewValue) - 1);
        Scroller.Focus(FocusState.Programmatic);
    }

    // ---------- Bookmarks (IBookmarkNavigator) ----------

    Task IBookmarkNavigator.SetToCurrentPositionAsync(Bookmark bookmark)
    {
        if (_layoutReady)
            bookmark.Page = _currentPage;
        return Task.CompletedTask;
    }

    Task<ReturnPoint?> IBookmarkNavigator.CaptureReturnPointAsync(Bookmark target)
    {
        if (!_layoutReady || Math.Clamp(target.Page, 0, PageCount - 1) == _currentPage)
            return Task.FromResult<ReturnPoint?>(null);
        // The anchor brings back the exact line; the label shows the page number as the counter does.
        string page = (_currentPage + 1).ToString();
        return Task.FromResult<ReturnPoint?>(new ReturnPoint(AnchorAtCurrentPosition(), page, $"Вернуться на стр. {page}"));
    }

    void IBookmarkNavigator.GoTo(Bookmark bookmark)
    {
        GoToPage(Math.Clamp(bookmark.Page, 0, PageCount - 1));
        Scroller.Focus(FocusState.Programmatic);
    }

    void IBookmarkNavigator.GoTo(ReturnPoint point)
    {
        if (!_layoutReady || point.State is not Anchor anchor)
            return;
        ScrollTo(null, OffsetOf(anchor));
        UpdateVisiblePages();
        Scroller.Focus(FocusState.Programmatic);
    }

    // ---------- Zoom ----------

    private void SetZoom(double zoom, FitMode mode = FitMode.Custom, Point? anchor = null)
    {
        if (!_layoutReady)
            return;
        _fitMode = mode;
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (Math.Abs(zoom - _zoom) < 0.0001)
        {
            UpdateZoomText();
            return;
        }

        // Keep the document point under the anchor (mouse or screen center) where it is.
        var a = anchor ?? new Point(ViewportWidth / 2, ViewportHeight / 2);
        double docX = Scroller.HorizontalOffset + a.X;
        double docY = OffsetY + a.Y;
        int page = PageAt(docY);
        double fx = (docX - PageLeft(page)) / _widths[page];
        double fy = (docY - _tops[page]) / _heights[page];

        _zoom = zoom;
        ComputeLayout();
        ScrollTo(PageLeft(page) + fx * _widths[page] - a.X, _tops[page] + fy * _heights[page] - a.Y);

        _renderNotBefore = DateTime.UtcNow + RenderDelayAfterZoom;
        UpdateZoomText();
        UpdateVisiblePages();
    }

    private void ZoomIn() => SetZoom(ZoomSteps.FirstOrDefault(z => z > _zoom + 0.001, MaxZoom));

    private void ZoomOut() => SetZoom(ZoomSteps.LastOrDefault(z => z < _zoom - 0.001, MinZoom));

    private double FitPageZoom(int page)
    {
        double columnWidth = Math.Max(100, ViewportWidth - 2 * Gutter);
        double pageHeightAtFitWidth = _sizes[page].Height * Math.Min(columnWidth / _referenceWidth, columnWidth / _sizes[page].Width);
        return Math.Min(1, (ViewportHeight - 2 * Gutter) / pageHeightAtFitWidth);
    }

    private void UpdateZoomText() => ZoomButton.Content = $"{Math.Round(_zoom * 100)}%";

    private void OnZoomInClick(object sender, RoutedEventArgs e) => ZoomIn();

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => ZoomOut();

    private void OnFitWidthClick(object sender, RoutedEventArgs e) => SetZoom(1, FitMode.Width);

    private void OnFitPageClick(object sender, RoutedEventArgs e)
    {
        if (!_layoutReady)
            return;
        int page = _currentPage;
        SetZoom(FitPageZoom(page), FitMode.Page);
        GoToPage(page);
    }

    private void OnZoomPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out double zoom))
            SetZoom(zoom, zoom == 1 ? FitMode.Width : FitMode.Custom);
    }

    private void OnCanvasPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) == 0)
            return;
        var point = e.GetCurrentPoint(Scroller);
        double steps = point.Properties.MouseWheelDelta / 120.0;
        SetZoom(_zoom * Math.Pow(1.1, steps), FitMode.Custom, point.Position);
        e.Handled = true;
    }

    private void AddZoomShortcut(VirtualKey key, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
        accelerator.Invoked += (_, args) =>
        {
            action();
            args.Handled = true;
        };
        KeyboardAccelerators.Add(accelerator);
    }

    // ---------- Selecting and copying text ----------

    // Scans and PDFs carry their text as a hidden layer of words with positions (OCR or the PDF's own
    // text). Dragging the mouse selects whole words over it, across pages, and Ctrl+C copies them.
    private const double DragThreshold = 4;
    private const double AutoScrollEdge = 28;
    private const int MaxCachedTexts = 40;
    private const string NoTextHint = "На этой странице нет текстового слоя — это просто картинка, выделить на ней текст нельзя.";

    private readonly Dictionary<int, PageText> _texts = [];
    private readonly Dictionary<int, Task<PageText>> _textLoads = [];
    private TextSelection? _selection;
    private DragState? _drag;
    private Point? _hoverPoint;
    private DispatcherQueueTimer? _autoScrollTimer;
    private DispatcherQueueTimer? _hintTimer;

    /// <summary>A left-button press on the pages, before and while it turns into a drag.</summary>
    private sealed class DragState(uint pointerId, Point start, bool extend)
    {
        public uint PointerId { get; } = pointerId;

        /// <summary>Where the button went down, in canvas coordinates.</summary>
        public Point Start { get; } = start;

        /// <summary>Shift+click: the press moves the end of the existing selection.</summary>
        public bool Extend { get; } = extend;

        /// <summary>Where the mouse is now, relative to the scroller (stays valid while the pages scroll).</summary>
        public Point ViewPoint { get; set; }

        public bool Moved { get; set; }

        public bool Anchored { get; set; }

        public bool Hinted { get; set; }
    }

    private void AddTextShortcut(VirtualKey key, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
        accelerator.Invoked += (_, args) =>
        {
            // Copying in the page number box is the box's own business.
            if (!_layoutReady || FocusManager.GetFocusedElement(XamlRoot) is TextBox)
                return;
            action();
            args.Handled = true;
        };
        KeyboardAccelerators.Add(accelerator);
    }

    private PageText? LoadedText(int page) => _texts.GetValueOrDefault(page);

    /// <summary>The words of a page, read once and kept for the pages around the reading position.</summary>
    private Task<PageText> TextOf(int page)
    {
        if (_texts.TryGetValue(page, out var text))
            return Task.FromResult(text);
        if (_document is null || page < 0 || page >= PageCount)
            return Task.FromResult(PageText.Empty);
        if (!_textLoads.TryGetValue(page, out var load))
        {
            load = LoadTextAsync(_document, page);
            if (!load.IsCompleted)
                _textLoads[page] = load;
        }
        return load;
    }

    private async Task<PageText> LoadTextAsync(IBookDocument document, int page)
    {
        PageText text;
        try
        {
            text = await document.GetPageTextAsync(page, _lifetime.Token);
        }
        catch (Exception) when (_lifetime.IsCancellationRequested)
        {
            return PageText.Empty; // the book is being closed
        }
        catch (Exception)
        {
            text = PageText.Empty; // a page whose text layer cannot be read has no text to select
        }

        _textLoads.Remove(page);
        if (_lifetime.IsCancellationRequested)
            return text;
        _texts[page] = text;
        TrimTexts();

        if (_realized.TryGetValue(page, out var view))
            view.SetHighlights(HighlightsOn(page));
        if (_drag is { Moved: true } drag)
            UpdateDrag(ViewToDocument(drag.ViewPoint));
        else
            UpdateCursor();
        return text;
    }

    private void TrimTexts()
    {
        if (_texts.Count <= MaxCachedTexts)
            return;
        var far = _texts.Keys
            .Where(p => !_realized.ContainsKey(p) && !InSelection(p))
            .OrderByDescending(p => Math.Abs(p - _currentPage))
            .Take(_texts.Count - MaxCachedTexts / 2)
            .ToList();
        foreach (int page in far)
            _texts.Remove(page);
    }

    private bool InSelection(int page) => _selection is { } s && page >= s.Start.Page && page <= s.End.Page;

    /// <summary>A canvas point as a page and a position on it in page fractions (may lie outside 0..1).</summary>
    private (int Page, double X, double Y) HitTest(Point point)
    {
        int page = PageAt(point.Y);
        return (page, (point.X - PageLeft(page)) / _widths[page], (point.Y - _tops[page]) / _heights[page]);
    }

    private Point ViewToDocument(Point viewPoint) => Scroller.TransformToVisual(PageCanvas).TransformPoint(viewPoint);

    private IReadOnlyList<(double Left, double Top, double Right, double Bottom)> HighlightsOn(int page)
    {
        if (!InSelection(page))
            return [];
        if (LoadedText(page) is not { } text)
        {
            _ = TextOf(page); // highlighted once it arrives
            return [];
        }
        return _selection!.Highlights(page, text);
    }

    private void RefreshHighlights()
    {
        foreach (var view in _realized.Values)
            view.SetHighlights(HighlightsOn(view.Index));
    }

    private void ClearSelection()
    {
        if (_selection is null)
            return;
        _selection = null;
        RefreshHighlights();
    }

    private void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Touch and pen scroll the pages; selecting is for the mouse.
        if (!_layoutReady || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
            return;
        var point = e.GetCurrentPoint(PageCanvas);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        EndDrag();
        bool extend = _selection is not null && (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0;
        _drag = new DragState(e.Pointer.PointerId, point.Position, extend) { ViewPoint = e.GetCurrentPoint(Scroller).Position };
        PageCanvas.CapturePointer(e.Pointer);
        _ = TextOf(HitTest(point.Position).Page);

        if (extend)
        {
            _drag.Moved = true;
            _drag.Anchored = true;
            UpdateDrag(point.Position);
        }
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_layoutReady)
            return;
        var position = e.GetCurrentPoint(PageCanvas).Position;

        if (_drag is { } drag && drag.PointerId == e.Pointer.PointerId)
        {
            drag.ViewPoint = e.GetCurrentPoint(Scroller).Position;
            if (!drag.Moved)
            {
                if (Math.Abs(position.X - drag.Start.X) < DragThreshold && Math.Abs(position.Y - drag.Start.Y) < DragThreshold)
                    return;
                drag.Moved = true;
                ClearSelection(); // a new drag starts a new selection
            }
            UpdateDrag(position);
            UpdateAutoScroll();
            return;
        }

        _hoverPoint = position;
        UpdateCursor();
    }

    private void OnCanvasPointerExited(object sender, PointerRoutedEventArgs e) => _hoverPoint = null;

    private void UpdateCursor()
    {
        if (_hoverPoint is not { } position || _drag is not null)
            return;
        var hit = HitTest(position);
        if (LoadedText(hit.Page) is { } text)
            PageCanvas.SetTextCursor(text.IsOnWord(hit.X, hit.Y));
        else
        {
            PageCanvas.SetTextCursor(false);
            _ = TextOf(hit.Page); // the cursor is updated when the words arrive
        }
    }

    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag || drag.PointerId != e.Pointer.PointerId)
            return;
        EndDrag();
        if (!drag.Moved)
            ClearSelection(); // a click without a drag puts the selection away
    }

    private void OnCanvasPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is { } drag && drag.PointerId == e.Pointer.PointerId)
            EndDrag();
    }

    private void EndDrag()
    {
        _autoScrollTimer?.Stop();
        if (_drag is null)
            return;
        _drag = null;
        PageCanvas.ReleasePointerCaptures();
    }

    /// <summary>Moves the end of the selection to the word at a canvas point.</summary>
    private void UpdateDrag(Point position)
    {
        if (_drag is not { } drag || !_layoutReady)
            return;

        bool changed = false;
        if (!drag.Anchored)
        {
            var start = HitTest(drag.Start);
            if (LoadedText(start.Page) is not { } startText)
                return; // still reading the page; called again when its words arrive
            if (startText.IsEmpty)
            {
                if (!drag.Hinted)
                    ShowHint(NoTextHint);
                drag.Hinted = true;
                return;
            }
            _selection = new TextSelection(new TextPosition(start.Page, startText.WordAt(start.X, start.Y)));
            drag.Anchored = true;
            changed = true;
        }

        var hit = HitTest(position);
        if (LoadedText(hit.Page) is { } text)
        {
            PageCanvas.SetTextCursor(true);
            // A page without text in the middle keeps the selection where it was.
            if (!text.IsEmpty && _selection is not null)
            {
                var focus = new TextPosition(hit.Page, text.WordAt(hit.X, hit.Y));
                changed |= focus != _selection.Focus;
                _selection.Focus = focus;
            }
        }
        else
        {
            _ = TextOf(hit.Page);
        }
        if (changed)
            RefreshHighlights();
    }

    // Holding the mouse near or past the top or bottom edge scrolls on, faster the further out it is.
    private void UpdateAutoScroll()
    {
        if (_drag is { Moved: true } && AutoScrollStep() is not (0, 0))
        {
            if (_autoScrollTimer is null)
            {
                _autoScrollTimer = DispatcherQueue.CreateTimer();
                _autoScrollTimer.Interval = TimeSpan.FromMilliseconds(16);
                _autoScrollTimer.Tick += OnAutoScrollTick;
            }
            if (!_autoScrollTimer.IsRunning)
                _autoScrollTimer.Start();
        }
        else
        {
            _autoScrollTimer?.Stop();
        }
    }

    private (double X, double Y) AutoScrollStep()
    {
        if (_drag is not { } drag)
            return (0, 0);
        double y = Step(drag.ViewPoint.Y, ViewportHeight);
        double x = Scroller.ScrollableWidth > 0 ? Step(drag.ViewPoint.X, ViewportWidth) : 0;
        return (x, y);

        static double Step(double at, double size)
        {
            double depth = at < AutoScrollEdge ? AutoScrollEdge - at : at > size - AutoScrollEdge ? at - (size - AutoScrollEdge) : 0;
            if (depth <= 0)
                return 0;
            // Gentle inside the window, quick once the mouse is out of it.
            double speed = depth <= AutoScrollEdge ? 1 + depth * 0.2 : 7 + (depth - AutoScrollEdge) * 0.5;
            return Math.Min(speed, 60) * (at < AutoScrollEdge ? -1 : 1);
        }
    }

    private void OnAutoScrollTick(DispatcherQueueTimer timer, object args)
    {
        var (dx, dy) = AutoScrollStep();
        if (_drag is not { Moved: true } || (dx == 0 && dy == 0))
        {
            timer.Stop();
            return;
        }
        ScrollTo(dx != 0 ? Scroller.HorizontalOffset + dx : null, OffsetY + dy);
        UpdateVisiblePages();
    }

    private async void OnCanvasDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // A double click selects the word under the mouse.
        if (!_layoutReady || e.PointerDeviceType != PointerDeviceType.Mouse)
            return;
        EndDrag(); // the second click's release must not clear the word again
        var hit = HitTest(e.GetPosition(PageCanvas));
        var text = await TextOf(hit.Page);
        if (!_layoutReady || !text.IsOnWord(hit.X, hit.Y))
            return;
        int word = text.NearestWord(hit.X, hit.Y);
        _selection = new TextSelection(new TextPosition(hit.Page, word));
        RefreshHighlights();
    }

    private async void SelectPage(int page)
    {
        if (!_layoutReady || page < 0)
            return;
        var text = await TextOf(page);
        if (!_layoutReady)
            return;
        if (text.IsEmpty)
        {
            ShowHint(NoTextHint);
            return;
        }
        _selection = new TextSelection(new TextPosition(page, 0)) { Focus = new TextPosition(page, text.Words.Count - 1) };
        RefreshHighlights();
    }

    private async void CopySelection()
    {
        if (_selection is not { } selection)
            return;
        var texts = new Dictionary<int, PageText>();
        for (int page = selection.Start.Page; page <= selection.End.Page; page++)
            texts[page] = await TextOf(page);
        string text = selection.Text(page => texts.GetValueOrDefault(page) ?? PageText.Empty);
        if (text.Length == 0)
            return;

        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
            Clipboard.Flush(); // keep the text after the app is closed
        }
        catch (Exception)
        {
            // Another app may hold the clipboard for a moment; nothing to do but try again later.
        }
    }

    private void OnScrollerContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (!_layoutReady || _drag is { Moved: true })
            return;
        if (!args.TryGetPosition(Scroller, out var point))
            point = new Point(ViewportWidth / 2, ViewportHeight / 2); // from the keyboard
        else if (point.X > ViewportWidth || point.Y > ViewportHeight)
            return; // on a scroll bar
        int page = HitTest(ViewToDocument(point)).Page;

        var copy = new MenuFlyoutItem
        {
            Text = "Копировать",
            Icon = new FontIcon { Glyph = "" },
            KeyboardAcceleratorTextOverride = "Ctrl+C",
            IsEnabled = _selection is not null,
        };
        copy.Click += (_, _) => CopySelection();
        var selectPage = new MenuFlyoutItem
        {
            Text = "Выделить всю страницу",
            Icon = new FontIcon { Glyph = "" },
        };
        selectPage.Click += (_, _) => SelectPage(page);

        var menu = new MenuFlyout { Items = { copy, selectPage } };
        menu.ShowAt(Scroller, new FlyoutShowOptions { Position = point });
        args.Handled = true;
    }

    private void ShowHint(string text)
    {
        HintText.Text = text;
        HintBar.Visibility = Visibility.Visible;
        if (_hintTimer is null)
        {
            _hintTimer = DispatcherQueue.CreateTimer();
            _hintTimer.Interval = TimeSpan.FromSeconds(4);
            _hintTimer.IsRepeating = false;
            _hintTimer.Tick += (_, _) => HintBar.Visibility = Visibility.Collapsed;
        }
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    // ---------- Rendering ----------

    private void SignalRender()
    {
        if (_renderSignal.CurrentCount == 0)
            _renderSignal.Release();
    }

    /// <summary>
    /// Renders one page at a time, always the one closest to the middle of the screen that is
    /// missing or blurry. Runs on the UI thread; the decoding itself happens on the thread pool.
    /// </summary>
    private async Task RenderLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var wait = _renderNotBefore - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cancellationToken);

                var view = NextViewToRender();
                if (view is null || _document is null)
                {
                    await _renderSignal.WaitAsync(cancellationToken);
                    continue;
                }

                int index = view.Index;
                int width = view.TargetPixelWidth;
                RenderedPage page;
                try
                {
                    page = await _document.RenderPageAsync(index, width, cancellationToken);
                }
                catch (BookDocumentException)
                {
                    if (view.Index == index)
                        view.Failed = true;
                    continue;
                }

                using (page)
                {
                    if (view.Index == index) // the element may have been recycled meanwhile
                        view.SetImage(page, width, _bitmaps);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private PageView? NextViewToRender()
    {
        double center = OffsetY + ViewportHeight / 2;
        PageView? best = null;
        double bestDistance = double.MaxValue;
        foreach (var view in _realized.Values)
        {
            if (view.Failed || view.RenderedWidth == view.TargetPixelWidth)
                continue;
            double distance = Math.Abs(_tops[view.Index] + _heights[view.Index] / 2 - center);
            if (distance < bestDistance)
            {
                best = view;
                bestDistance = distance;
            }
        }
        return best;
    }

    /// <summary>One page on the canvas: a white sheet with a page number until the image arrives.</summary>
    private sealed class PageView
    {
        private static readonly Brush PaperBrush = new SolidColorBrush(Colors.White);
        private static readonly Brush EdgeBrush = new SolidColorBrush(Color.FromArgb(0x26, 0, 0, 0));
        private static readonly Brush NumberBrush = new SolidColorBrush(Color.FromArgb(0x59, 0, 0, 0));
        private static readonly Brush SelectionBrush = new SolidColorBrush(SelectionColor());

        // Highlights are drawn on a fixed-size sheet stretched over the page, so page fractions map
        // straight onto it and zooming needs no redraw.
        private const double SheetSize = 1000;
        private const double PadX = 0.002, PadY = 0.002;
        private readonly Canvas _sheet = new() { Width = SheetSize, Height = SheetSize };
        private readonly List<Rectangle> _marks = [];

        private readonly Image _image = new() { Stretch = Stretch.Fill };
        private readonly TextBlock _number = new()
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 20,
            Foreground = NumberBrush,
        };
        private PageBitmap? _bitmap;

        public PageView()
        {
            Root = new Grid
            {
                Background = PaperBrush,
                BorderBrush = EdgeBrush,
                BorderThickness = new Thickness(1),
                Children =
                {
                    _number,
                    _image,
                    new Viewbox { Stretch = Stretch.Fill, IsHitTestVisible = false, Child = _sheet },
                },
            };
        }

        private static Color SelectionColor()
        {
            var accent = Application.Current.Resources.TryGetValue("SystemAccentColor", out var value) && value is Color color
                ? color
                : Color.FromArgb(0xFF, 0x00, 0x78, 0xD4);
            return Color.FromArgb(0x55, accent.R, accent.G, accent.B);
        }

        /// <summary>Shows selection bands, given as page fractions; an empty list hides them.</summary>
        public void SetHighlights(IReadOnlyList<(double Left, double Top, double Right, double Bottom)> bands)
        {
            double previousBottom = double.MinValue;
            for (int i = 0; i < bands.Count; i++)
            {
                if (i == _marks.Count)
                {
                    var mark = new Rectangle { Fill = SelectionBrush };
                    _marks.Add(mark);
                    _sheet.Children.Add(mark);
                }
                var (left, top, right, bottom) = bands[i];
                left -= PadX;
                right += PadX;
                bottom += PadY;
                // Bands of neighbouring lines meet rather than overlap: no darker stripes between them.
                top = Math.Max(top - PadY, Math.Min(previousBottom, top));
                previousBottom = bottom;

                var rect = _marks[i];
                Canvas.SetLeft(rect, left * SheetSize);
                Canvas.SetTop(rect, top * SheetSize);
                rect.Width = Math.Max(0, right - left) * SheetSize;
                rect.Height = Math.Max(0, bottom - top) * SheetSize;
                rect.Visibility = Visibility.Visible;
            }
            for (int i = bands.Count; i < _marks.Count; i++)
                _marks[i].Visibility = Visibility.Collapsed;
        }

        public Grid Root { get; }

        public int Index { get; private set; } = -1;

        public int TargetPixelWidth { get; set; }

        public int RenderedWidth { get; private set; }

        public bool Failed { get; set; }

        public void Show(int index)
        {
            Index = index;
            _number.Text = (index + 1).ToString();
            Root.Visibility = Visibility.Visible;
        }

        public void SetImage(RenderedPage page, int requestedWidth, BitmapPool pool)
        {
            if (_bitmap is null || _bitmap.Width != page.Width || _bitmap.Height != page.Height)
            {
                _image.Source = null;
                pool.Return(_bitmap);
                _bitmap = pool.Rent(page.Width, page.Height);
            }

            page.Pixels.CopyTo(0, _bitmap.Pixels, 0, page.Length);
            _bitmap.Bitmap.Invalidate();

            _image.Source = _bitmap.Bitmap;
            RenderedWidth = requestedWidth;
        }

        public void Clear(BitmapPool pool)
        {
            Index = -1;
            RenderedWidth = 0;
            Failed = false;
            _image.Source = null;
            pool.Return(_bitmap);
            _bitmap = null;
            SetHighlights([]);
            Root.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// A page bitmap and its pixel buffer, taken once: every PixelBuffer call makes a new wrapper
    /// that keeps the whole native bitmap alive until the GC finalizes it.
    /// </summary>
    private sealed class PageBitmap
    {
        public PageBitmap(int width, int height)
        {
            Width = width;
            Height = height;
            Bitmap = new WriteableBitmap(width, height);
            Pixels = Bitmap.PixelBuffer;
        }

        public int Width { get; }

        public int Height { get; }

        public WriteableBitmap Bitmap { get; }

        public IBuffer Pixels { get; }

        /// <summary>
        /// Drops our references to the native bitmap now instead of at some future GC: each is
        /// tens of megabytes the GC cannot see. The bitmap must not be shown or used afterwards.
        /// </summary>
        public void Release()
        {
            ((IWinRTObject)Pixels).NativeObject.Dispose();
            ((IWinRTObject)Bitmap).NativeObject.Dispose();
        }
    }

    /// <summary>Reuses page bitmaps of the same size; the rest are released right away.</summary>
    private sealed class BitmapPool
    {
        private const int Capacity = 2;
        private readonly List<PageBitmap> _free = [];

        public PageBitmap Rent(int width, int height)
        {
            int index = _free.FindIndex(b => b.Width == width && b.Height == height);
            if (index < 0)
                return new PageBitmap(width, height);
            var bitmap = _free[index];
            _free.RemoveAt(index);
            return bitmap;
        }

        /// <summary>Takes back a bitmap that is no longer shown by any Image.</summary>
        public void Return(PageBitmap? bitmap)
        {
            if (bitmap is null)
                return;
            if (_free.Count >= Capacity)
            {
                _free[0].Release();
                _free.RemoveAt(0);
            }
            _free.Add(bitmap);
        }

        public void Clear()
        {
            foreach (var bitmap in _free)
                bitmap.Release();
            _free.Clear();
        }
    }
}
