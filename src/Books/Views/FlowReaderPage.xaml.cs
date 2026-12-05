using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Books.Documents;
using Books.Documents.Fb2;
using Books.Models;
using Books.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Web.WebView2.Core;
using Windows.System;
using Windows.UI;

namespace Books.Views;

/// <summary>
/// Reader for reflowable books. The book is converted to HTML and shown in WebView2; pages,
/// styles and images are served from memory under a private origin that never touches the network.
/// </summary>
public sealed partial class FlowReaderPage : Page, IBookmarkNavigator
{
    private const string Origin = "https://book.invalid";
    private const double FontStep = 2;

    private readonly CancellationTokenSource _lifetime = new();
    private Book? _book;
    private IFlowDocument? _document;
    private byte[] _pageHtml = [];
    private bool _ready;
    private bool _syncingControls = true; // sliders fire ValueChanged while the page is being built

    public FlowReaderPage()
    {
        InitializeComponent();
        FontBox.ItemsSource = ReaderSettings.Fonts;
        SyncControls();

        AddShortcut(VirtualKey.Add, VirtualKeyModifiers.Control, () => ChangeFontSize(FontStep));
        AddShortcut((VirtualKey)187, VirtualKeyModifiers.Control, () => ChangeFontSize(FontStep));
        AddShortcut(VirtualKey.Subtract, VirtualKeyModifiers.Control, () => ChangeFontSize(-FontStep));
        AddShortcut((VirtualKey)189, VirtualKeyModifiers.Control, () => ChangeFontSize(-FontStep));
        AddShortcut(VirtualKey.Escape, VirtualKeyModifiers.None, () => App.MainWindow.GoBack());

        ActualThemeChanged += (_, _) =>
        {
            if (Settings.Theme == ReaderTheme.System)
                ApplySettings();
        };
    }

    private static ReaderSettings Settings => ReaderSettings.Current;

    public static Thickness TocIndent(int level) => new((level - 1) * 20, 0, 0, 0);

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
        View.DefaultBackgroundColor = ThemeBackground();

        try
        {
            var loading = OpenDocumentAsync(book);
            await InitializeWebViewAsync();
            _document = await loading;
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
        catch (System.Runtime.InteropServices.COMException)
        {
            // EnsureCoreWebView2Async fails this way when the WebView2 runtime is missing.
            ShowError("Для чтения FB2 нужен компонент Microsoft Edge WebView2. Установите его с сайта Microsoft и откройте книгу снова.");
            return;
        }
        if (_lifetime.IsCancellationRequested)
            return;

        _pageHtml = Encoding.UTF8.GetBytes(BuildPage(_document, book.LastBlock));
        TocList.ItemsSource = _document.Toc;
        TocButton.Visibility = _document.Toc.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Bookmarks.Attach(book, this);
        View.CoreWebView2.Navigate(Origin + "/index.html");

        await App.Library.MarkOpenedAsync(book);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _lifetime.Cancel();
        Bookmarks.Detach();
        Settings.Save();
        _ = App.Library.SaveAsync();
        View.Close(); // frees the browser processes right away
    }

    private Task<IFlowDocument> OpenDocumentAsync(Book book)
    {
        if (!File.Exists(book.FilePath))
            throw new BookDocumentException("Файл книги не найден в папке библиотеки.");
        return book.Format switch
        {
            BookFormat.Fb2 => LoadFb2Async(book.FilePath),
            _ => throw new BookDocumentException($"Формат {BookFormats.Label(book.Format)} не поддерживается этим режимом чтения."),
        };
    }

    private async Task<IFlowDocument> LoadFb2Async(string path) => await Fb2Book.LoadAsync(path, _lifetime.Token);

    private async Task InitializeWebViewAsync()
    {
        await View.EnsureCoreWebView2Async();
        var core = View.CoreWebView2;

        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = true; // trimmed to "Copy" in OnContextMenuRequested
        settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;

        core.AddWebResourceRequestedFilter(Origin + "/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationStarting += OnNavigationStarting;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.ContextMenuRequested += OnContextMenuRequested;
        core.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind != CoreWebView2ProcessFailedKind.FrameRenderProcessExited)
                ShowError("Отображение книги прервалось. Откройте её снова.");
        };
    }

    // A book is not a web page: of the browser's right-click menu only copying stays
    // (selected text, or an illustration). With nothing to copy there is no menu at all.
    private static readonly string[] ContextMenuItemsKept = ["copy", "copyImage"];

    private static void OnContextMenuRequested(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        var kept = args.MenuItems.Where(item => ContextMenuItemsKept.Contains(item.Name)).ToList();
        args.MenuItems.Clear();
        foreach (var item in kept)
            args.MenuItems.Add(item);
        if (kept.Count == 0)
            args.Handled = true;
    }

    private void ShowError(string message)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;
        View.Visibility = Visibility.Collapsed;
        Tools.Visibility = Visibility.Collapsed;
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => App.MainWindow.GoBack();

    // ---------- Web content ----------

    private string BuildPage(IFlowDocument document, int startBlock)
    {
        string language = LanguageTag().IsMatch(document.Language) ? document.Language : "ru";
        return $"""
            <!doctype html>
            <html lang="{language}" data-theme="{ResolvedTheme()}" style="{CssVariables()}">
            <head>
            <meta charset="utf-8">
            <link rel="stylesheet" href="reader.css">
            <script>window.readerStart = {"{"} "block": {startBlock} {"}"};</script>
            </head>
            <body>
            <main>{document.BodyHtml}</main>
            <script src="reader.js"></script>
            </body>
            </html>
            """;
    }

    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        string path = Uri.UnescapeDataString(new Uri(args.Request.Uri).AbsolutePath).TrimStart('/');
        byte[]? data = null;
        string contentType = "";

        if (path == "index.html")
        {
            data = _pageHtml;
            contentType = "text/html; charset=utf-8";
        }
        else if (path is "reader.css" or "reader.js")
        {
            data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "Reader", path));
            contentType = path.EndsWith(".css", StringComparison.Ordinal) ? "text/css; charset=utf-8" : "text/javascript; charset=utf-8";
        }
        else if (_document is not null && _document.TryGetResource(path, out string type, out byte[] bytes))
        {
            data = bytes;
            contentType = type;
        }

        args.Response = data is null
            ? sender.Environment.CreateWebResourceResponse(null, 404, "Not Found", "")
            : sender.Environment.CreateWebResourceResponse(
                new MemoryStream(data, writable: false).AsRandomAccessStream(), 200, "OK", $"Content-Type: {contentType}");
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (args.Uri.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase))
            return;
        args.Cancel = true;
        OpenExternal(args.Uri);
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        using var json = JsonDocument.Parse(args.WebMessageAsJson);
        var message = json.RootElement;
        switch (message.GetProperty("type").GetString())
        {
            case "ready":
                _ready = true;
                LoadingPanel.Visibility = Visibility.Collapsed;
                Tools.Visibility = Visibility.Visible;
                View.Opacity = 1;
                View.Focus(FocusState.Programmatic);
                break;

            case "position" when _book is not null:
                _book.LastBlock = message.GetProperty("block").GetInt32();
                _book.ReadProgress = message.GetProperty("progress").GetDouble();
                _currentSection = SectionOf(message);
                ProgressText.Text = $"{Math.Round(_book.ReadProgress * 100)}%";
                break;

            case "command":
                switch (message.GetProperty("name").GetString())
                {
                    case "back":
                        App.MainWindow.GoBack();
                        break;
                    case "font-bigger":
                        ChangeFontSize(FontStep);
                        break;
                    case "font-smaller":
                        ChangeFontSize(-FontStep);
                        break;
                    case "font-reset":
                        Settings.FontSize = new ReaderSettings().FontSize;
                        ApplySettings();
                        break;
                }
                break;

            case "external":
                OpenExternal(message.GetProperty("href").GetString());
                break;
        }
    }

    private static void OpenExternal(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
            _ = Launcher.LaunchUriAsync(uri);
    }

    // ---------- Bookmarks (IBookmarkNavigator) ----------

    // Text has no pages: a bookmark is the block (paragraph, heading…) at the top of the screen,
    // shown with how far into the book it is and the chapter it belongs to.

    private string? _currentSection;

    private static string? SectionOf(JsonElement message) =>
        message.TryGetProperty("section", out var section) && section.ValueKind == JsonValueKind.String
            ? section.GetString()
            : null;

    /// <summary>The position right now; the reported one lags behind scrolling by a moment.</summary>
    private async Task<(int Block, double Progress, string? Section)> CurrentPositionAsync()
    {
        if (_ready && !_lifetime.IsCancellationRequested)
        {
            try
            {
                string json = await View.CoreWebView2.ExecuteScriptAsync("reader.position()");
                using var result = JsonDocument.Parse(json);
                var position = result.RootElement;
                if (position.ValueKind == JsonValueKind.Object)
                    return (position.GetProperty("block").GetInt32(), position.GetProperty("progress").GetDouble(), SectionOf(position));
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Fall back to the last reported position.
            }
        }
        return (_book?.LastBlock ?? 0, _book?.ReadProgress ?? 0, _currentSection);
    }

    async Task IBookmarkNavigator.SetToCurrentPositionAsync(Bookmark bookmark)
    {
        var (block, progress, section) = await CurrentPositionAsync();
        bookmark.Block = block;
        bookmark.Progress = progress;
        bookmark.Section = section;
    }

    async Task<ReturnPoint?> IBookmarkNavigator.CaptureReturnPointAsync(Bookmark target)
    {
        var (block, progress, _) = await CurrentPositionAsync();
        if (target.Block == block)
            return null;
        string percent = $"{Math.Round(progress * 100)}%";
        return new ReturnPoint(block, percent, $"Вернуться к месту чтения ({percent})");
    }

    void IBookmarkNavigator.GoTo(Bookmark bookmark)
    {
        if (bookmark.Block is int block)
            GoToBlock(block);
    }

    void IBookmarkNavigator.GoTo(ReturnPoint point)
    {
        if (point.State is int block)
            GoToBlock(block);
    }

    private void GoToBlock(int block)
    {
        if (!_ready)
            return;
        _ = View.CoreWebView2.ExecuteScriptAsync(string.Create(CultureInfo.InvariantCulture, $"reader.goToBlock({block})"));
        View.Focus(FocusState.Programmatic);
    }

    private void OnTocItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not TocEntry entry || !_ready)
            return;
        TocFlyout.Hide();
        _ = View.CoreWebView2.ExecuteScriptAsync($"reader.goTo({JsonString(entry.Anchor)})");
        View.Focus(FocusState.Programmatic);
    }

    // ---------- Appearance ----------

    private void ApplySettings()
    {
        View.DefaultBackgroundColor = ThemeBackground();
        SyncControls();
        if (!_ready)
            return;

        var s = Settings;
        string script = string.Create(CultureInfo.InvariantCulture,
            $"reader.applySettings({{\"theme\":\"{ResolvedTheme()}\",\"font\":{JsonString(CssFont(s.FontFamily))}," +
            $"\"size\":{s.FontSize},\"lineHeight\":{s.LineHeight},\"width\":{s.TextWidth},\"justify\":{(s.Justify ? "true" : "false")}}})");
        _ = View.CoreWebView2.ExecuteScriptAsync(script);
    }

    private void SyncControls()
    {
        _syncingControls = true;
        var s = Settings;
        FontBox.SelectedItem = ReaderSettings.Fonts.Contains(s.FontFamily) ? s.FontFamily : ReaderSettings.Fonts[0];
        FontSizeText.Text = $"{s.FontSize:0}";
        LineHeightSlider.Value = s.LineHeight;
        WidthSlider.Value = s.TextWidth;
        JustifySwitch.IsOn = s.Justify;

        var selected = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        var normal = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"];
        foreach (var button in ThemeChoices.Children.OfType<Button>())
        {
            if (button.Content is StackPanel { Children: [Border swatch, ..] })
                swatch.BorderBrush = (string)button.Tag == s.Theme.ToString() ? selected : normal;
        }
        _syncingControls = false;
    }

    private void ChangeFontSize(double delta)
    {
        Settings.FontSize = Math.Clamp(Settings.FontSize + delta, ReaderSettings.MinFontSize, ReaderSettings.MaxFontSize);
        ApplySettings();
    }

    private void OnThemeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse(tag, out ReaderTheme theme))
        {
            Settings.Theme = theme;
            ApplySettings();
        }
    }

    private void OnFontSmallerClick(object sender, RoutedEventArgs e) => ChangeFontSize(-FontStep);

    private void OnFontBiggerClick(object sender, RoutedEventArgs e) => ChangeFontSize(FontStep);

    private void OnFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || FontBox.SelectedItem is not string font)
            return;
        Settings.FontFamily = font;
        ApplySettings();
    }

    private void OnLayoutSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncingControls)
            return;
        Settings.LineHeight = Math.Round(LineHeightSlider.Value, 1);
        Settings.TextWidth = Math.Round(WidthSlider.Value);
        ApplySettings();
    }

    private void OnJustifyToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
            return;
        Settings.Justify = JustifySwitch.IsOn;
        ApplySettings();
    }

    private string ResolvedTheme() => Settings.Theme switch
    {
        ReaderTheme.Light => "light",
        ReaderTheme.Sepia => "sepia",
        ReaderTheme.Dark => "dark",
        _ => ActualTheme == ElementTheme.Dark ? "dark" : "light",
    };

    // Same colors as --bg in reader.css, so there is no flash before the page paints.
    private Color ThemeBackground() => ResolvedTheme() switch
    {
        "sepia" => Color.FromArgb(255, 0xF4, 0xEC, 0xD8),
        "dark" => Color.FromArgb(255, 0x1C, 0x1C, 0x1E),
        _ => Color.FromArgb(255, 0xFD, 0xFC, 0xF9),
    };

    private static string CssVariables()
    {
        var s = Settings;
        return string.Create(CultureInfo.InvariantCulture,
            $"--font:{CssFont(s.FontFamily)};--size:{s.FontSize}px;--line:{s.LineHeight};--width:{s.TextWidth}em;--align:{(s.Justify ? "justify" : "left")}");
    }

    private static string CssFont(string family)
    {
        string generic = family is "Segoe UI" or "Calibri" or "Verdana" ? "sans-serif" : "serif";
        return $"'{family}', {generic}";
    }

    private static string JsonString(string value) => "\"" + JsonEncodedText.Encode(value) + "\"";

    private void AddShortcut(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            action();
            args.Handled = true;
        };
        KeyboardAccelerators.Add(accelerator);
    }

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguageTag();
}
