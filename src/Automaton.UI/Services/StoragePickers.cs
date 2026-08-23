using Automaton.Core.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace Automaton.UI.Services;

/// <summary>
/// File and folder pickers, for view models that have no view.
///
/// Avalonia reaches the platform picker through a <see cref="TopLevel"/>, which a view
/// model does not have. Rather than plumb a control reference through every model-studio
/// command, this resolves the main window once per call and returns a plain path - the
/// only thing the callers actually want.
/// </summary>
public static class StoragePickers
{
    /// <summary>Returns the chosen folder's path, or null when the user cancelled.</summary>
    public static async Task<string?> PickFolderAsync(string title, string? startAt = null)
    {
        AutomatonDebug.LogInfo($"StoragePickers.PickFolderAsync: Entry - title='{title}'");

        var provider = GetStorageProvider();
        if (provider == null)
        {
            AutomatonDebug.LogError("StoragePickers.PickFolderAsync: Exit - no storage provider");
            return null;
        }

        try
        {
            var results = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = await TryGetStartFolderAsync(provider, startAt)
            });

            var path = results.Count > 0 ? results[0].TryGetLocalPath() : null;

            AutomatonDebug.LogInfo($"StoragePickers.PickFolderAsync: Exit - '{path}'");
            return path;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"StoragePickers.PickFolderAsync: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Returns the chosen file's path, or null when the user cancelled.</summary>
    public static async Task<string?> PickFileAsync(string title, string filterName, string extension, string? startAt = null)
    {
        AutomatonDebug.LogInfo($"StoragePickers.PickFileAsync: Entry - title='{title}', extension='{extension}'");

        var provider = GetStorageProvider();
        if (provider == null)
        {
            AutomatonDebug.LogError("StoragePickers.PickFileAsync: Exit - no storage provider");
            return null;
        }

        try
        {
            var results = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = await TryGetStartFolderAsync(provider, startAt),
                FileTypeFilter =
                [
                    new FilePickerFileType(filterName) { Patterns = [$"*{extension}"] },
                    new FilePickerFileType("All files") { Patterns = ["*"] }
                ]
            });

            var path = results.Count > 0 ? results[0].TryGetLocalPath() : null;

            AutomatonDebug.LogInfo($"StoragePickers.PickFileAsync: Exit - '{path}'");
            return path;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"StoragePickers.PickFileAsync: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Returns every file the user chose, or an empty list when they cancelled.
    ///
    /// Unfiltered on purpose: chat attachments are not restricted to a format list -
    /// anything we cannot decode is still useful to the agent as a file on disk.
    /// </summary>
    public static async Task<IReadOnlyList<string>> PickFilesAsync(string title, string? startAt = null)
    {
        AutomatonDebug.LogInfo($"StoragePickers.PickFilesAsync: Entry - title='{title}'");

        var provider = GetStorageProvider();
        if (provider == null)
        {
            AutomatonDebug.LogError("StoragePickers.PickFilesAsync: Exit - no storage provider");
            return [];
        }

        try
        {
            var results = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = true,
                SuggestedStartLocation = await TryGetStartFolderAsync(provider, startAt),
                FileTypeFilter =
                [
                    new FilePickerFileType("All files") { Patterns = ["*"] },
                    new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp"] },
                    new FilePickerFileType("Documents") { Patterns = ["*.pdf", "*.doc", "*.docx", "*.xls", "*.xlsx", "*.ppt", "*.pptx", "*.txt", "*.md", "*.csv"] }
                ]
            });

            var paths = results
                .Select(file => file.TryGetLocalPath())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!)
                .ToList();

            AutomatonDebug.LogInfo($"StoragePickers.PickFilesAsync: Exit - {paths.Count} file(s)");
            return paths;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"StoragePickers.PickFilesAsync: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Opens the picker where the setting already points, so changing a path does not
    /// start from the user's home folder every time.
    /// </summary>
    private static async Task<IStorageFolder?> TryGetStartFolderAsync(IStorageProvider provider, string? startAt)
    {
        if (string.IsNullOrWhiteSpace(startAt))
        {
            return null;
        }

        try
        {
            // A file path is useful too - its folder is where the user wants to be.
            var folder = Directory.Exists(startAt) ? startAt : Path.GetDirectoryName(startAt);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                return null;
            }

            return await provider.TryGetFolderFromPathAsync(folder);
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"StoragePickers.TryGetStartFolderAsync: {ex.Message}");
            return null;
        }
    }

    private static IStorageProvider? GetStorageProvider()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow != null)
        {
            return desktop.MainWindow.StorageProvider;
        }

        if (Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime singleView &&
            singleView.MainView != null)
        {
            return TopLevel.GetTopLevel(singleView.MainView)?.StorageProvider;
        }

        return null;
    }
}
