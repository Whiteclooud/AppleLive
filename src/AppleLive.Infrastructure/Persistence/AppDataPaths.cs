using System.IO;
using AppleLive.Core.Models;

namespace AppleLive.Infrastructure.Persistence;

public sealed class AppDataPaths
{
    public string BaseDirectory { get; }

    public AppDataPaths(string? baseDirectoryOverride = null)
    {
        BaseDirectory = string.IsNullOrWhiteSpace(baseDirectoryOverride)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AppleLive")
            : baseDirectoryOverride;
    }

    public string SettingsFilePath => Path.Combine(BaseDirectory, "settings.json");
    public string LibrariesRegistryPath => Path.Combine(BaseDirectory, "libraries.json");
    public string LogsDirectory => Path.Combine(BaseDirectory, "logs");
    public string ToolsDirectory => Path.Combine(BaseDirectory, "tools");

    public string GetLibraryDirectory(LibraryId libraryId) =>
        Path.Combine(BaseDirectory, "libraries", libraryId.Value.ToString("D"));

    public string GetCatalogDbPath(LibraryId libraryId) =>
        Path.Combine(GetLibraryDirectory(libraryId), "catalog.sqlite");

    public string GetDefaultCacheDirectory(LibraryId libraryId, string? customCacheRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(customCacheRoot))
        {
            return Path.Combine(customCacheRoot, libraryId.Value.ToString("D"), "cache");
        }

        return Path.Combine(GetLibraryDirectory(libraryId), "cache");
    }
}
