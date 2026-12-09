using System.Text.Json;

namespace HqLive.Core;

public enum AppTheme { System, Light, Dark }

public sealed record MainWindowPlacement(int X, int Y, int Width, int Height, bool Maximized);
public sealed record CanvasPosition(string Id, float X, float Y)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Numerics.Vector2 Point => new(X, Y);
}

public sealed record AppSettings
{
    public static string DefaultDataFolder => System.IO.Path.Combine(
        DefaultAppDataFolder, "data");

    public static string LocalAppDataFolder
    {
        get
        {
            string? localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            return localAppData is not null && System.IO.Path.IsPathFullyQualified(localAppData)
                ? localAppData
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
    }

    public static string DefaultAppDataFolder => System.IO.Path.Combine(LocalAppDataFolder, "HQLivePublic");

    public int RefreshIntervalSeconds { get; init; } = 15;
    public string DataFolder { get; init; } = DefaultDataFolder;
    public AppTheme Theme { get; init; }
    public bool ReduceTransparency { get; init; }
    public bool Refraction { get; init; } = true;
    public CanvasSizeBy CanvasSizeBy { get; init; }
    public bool CanvasShowFinished { get; init; } = true;
    public bool CanvasLegendCollapsed { get; init; }
    public IReadOnlyList<CanvasPosition>? CanvasPositions { get; init; }
    public bool StartWithWindows { get; init; }
    public bool NotifyFinished { get; init; } = true;
    public bool NotifyFailed { get; init; } = true;
    public bool NotifyLimit60 { get; init; } = true;
    public bool NotifyLimit85 { get; init; } = true;
    public bool PauseNotifications { get; init; }
    public int? PillX { get; init; }
    public int? PillY { get; init; }
    public MainWindowPlacement? MainWindow { get; init; }
    public DateTimeOffset? NotifiedLimit60Reset { get; init; }
    public DateTimeOffset? NotifiedLimit85Reset { get; init; }
}

public sealed class SettingsStore(string? path = null)
{
    public string Path { get; } = path ?? System.IO.Path.Combine(AppSettings.DefaultAppDataFolder, "settings.json");

    public async Task<AppSettings> LoadAsync(CancellationToken cancellation = default) =>
        await LocalJson.ReadAsync<AppSettings>(Path, cancellation) ?? new();

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellation = default)
    {
        var options = new JsonSerializerOptions(LiveJson.Options) { WriteIndented = true };
        await WriteTextAsync(Path, JsonSerializer.Serialize(settings, options), cancellation);
    }

    public static async Task WriteTextAsync(string path, string content, CancellationToken cancellation = default)
    {
        string fullPath = System.IO.Path.GetFullPath(path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
        string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, content, cancellation);
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
