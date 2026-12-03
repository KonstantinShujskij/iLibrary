namespace Books.Services;

/// <summary>Where the app keeps its library: copied book files, covers and the catalog.</summary>
public static class AppPaths
{
    public static string Root { get; } = ResolveRoot();

    public static string BooksFolder { get; } = Path.Combine(Root, "Books");

    public static string CoversFolder { get; } = Path.Combine(Root, "Covers");

    public static string LibraryFile { get; } = Path.Combine(Root, "library.json");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(BooksFolder);
        Directory.CreateDirectory(CoversFolder);
    }

    private static string ResolveRoot()
    {
        // Development and testing: a separate library, so a test copy never touches the real one.
        if (Environment.GetEnvironmentVariable("BOOKS_DATA_DIR") is { Length: > 0 } custom)
            return custom;

        try
        {
            // Packaged (MSIX / Store) build: the app's own data folder.
            return Windows.Storage.ApplicationData.Current.LocalFolder.Path;
        }
        catch (InvalidOperationException)
        {
            // Unpackaged build: no package identity.
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Books");
        }
    }
}
