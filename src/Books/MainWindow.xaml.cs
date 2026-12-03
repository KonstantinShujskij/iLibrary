using System.Runtime.InteropServices;
using Books.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;

namespace Books;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        Title = "Books";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ResizeAndCenter(1280, 840);

        RootFrame.Navigated += (_, _) => AppTitleBar.IsBackButtonVisible = RootFrame.CanGoBack;
        RootFrame.Navigate(typeof(LibraryPage));
    }

    public Frame Frame => RootFrame;

    public nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public bool GoBack()
    {
        if (!RootFrame.CanGoBack)
            return false;
        RootFrame.GoBack(new DrillInNavigationTransitionInfo());
        return true;
    }

    private void OnBackRequested(TitleBar sender, object args) => GoBack();

    private void ResizeAndCenter(int width, int height)
    {
        double scale = GetDpiForWindow(Handle) / 96.0;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int w = Math.Min((int)(width * scale), workArea.Width);
        int h = Math.Min((int)(height * scale), workArea.Height);
        AppWindow.MoveAndResize(new RectInt32(
            workArea.X + (workArea.Width - w) / 2,
            workArea.Y + (workArea.Height - h) / 2,
            w, h));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
