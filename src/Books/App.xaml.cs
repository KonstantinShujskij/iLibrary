using Books.Services;
using Microsoft.UI.Xaml;

namespace Books;

public partial class App : Application
{
    public static MainWindow MainWindow { get; private set; } = null!;

    public static LibraryService Library { get; } = new();

    /// <summary>Book files passed on the command line ("Open with", file associations).</summary>
    public static List<string> PendingImports { get; } = [];

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // WebView2 would otherwise keep its cache next to the exe, which may be read-only.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(AppPaths.Root, "WebView2"));

        Library.Load();
        PendingImports.AddRange(Environment.GetCommandLineArgs().Skip(1).Where(File.Exists));

        MainWindow = new MainWindow();
        MainWindow.Closed += (_, _) =>
        {
            Library.SaveNow();
            ReaderSettings.Current.Save();
        };
        MainWindow.Activate();
    }
}
