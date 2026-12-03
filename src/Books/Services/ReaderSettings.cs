using System.Text.Json;
using System.Text.Json.Serialization;

namespace Books.Services;

public enum ReaderTheme
{
    System,
    Light,
    Sepia,
    Dark,
}

/// <summary>Appearance of reflowable books, shared by all of them and kept in settings.json.</summary>
public sealed class ReaderSettings
{
    public const double MinFontSize = 12;
    public const double MaxFontSize = 40;

    public static readonly string[] Fonts =
    [
        "Georgia", "Cambria", "Constantia", "Palatino Linotype", "Times New Roman", "Segoe UI", "Calibri", "Verdana",
    ];

    private static readonly string FilePath = Path.Combine(AppPaths.Root, "settings.json");

    public static ReaderSettings Current { get; } = Load();

    public string FontFamily { get; set; } = "Georgia";

    public double FontSize { get; set; } = 20;

    public double LineHeight { get; set; } = 1.6;

    /// <summary>Maximum width of the text column, in em.</summary>
    public double TextWidth { get; set; } = 36;

    public bool Justify { get; set; } = true;

    public ReaderTheme Theme { get; set; } = ReaderTheme.System;

    public void Save()
    {
        try
        {
            AppPaths.EnsureCreated();
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJsonContext.Default.ReaderSettings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience; failing to save them must not break reading.
        }
    }

    private static ReaderSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJsonContext.Default.ReaderSettings) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new ReaderSettings();
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ReaderSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
