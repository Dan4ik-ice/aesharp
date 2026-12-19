using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using MotionStudio.Core;

namespace MotionStudio.UI.Services;

public interface IFileDialogService
{
    Task<string?> ShowOpenProjectDialogAsync();
    Task<string?> ShowSaveProjectDialogAsync(string suggestedFileName);
    Task<IReadOnlyList<string>> ShowImportMediaDialogAsync();
    Task<string?> ShowExportSaveFileDialogAsync(string suggestedFileName, ExportFormat format, Window? owner = null)
        => Task.FromResult<string?>(null);
    Task<string?> ShowExportFolderPickerDialogAsync(string? title = null, Window? owner = null)
        => Task.FromResult<string?>(null);
}

public sealed class AvaloniaFileDialogService : IFileDialogService
{
    private static readonly FilePickerFileType MotionStudioFileType = new("MotCut Project")
    {
        Patterns = ["*.motionstudio"],
        MimeTypes = ["application/json"]
    };

    private static readonly FilePickerFileType AllMediaFileType = new("All Supported Media")
    {
        Patterns =
        [
            "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.tif", "*.tiff",
            "*.mp4", "*.mov", "*.avi", "*.mkv", "*.webm",
            "*.wav", "*.mp3", "*.aac", "*.flac", "*.ogg"
        ]
    };

    private static readonly FilePickerFileType ImageFileType = new("Images")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.tif", "*.tiff"]
    };

    private static readonly FilePickerFileType VideoFileType = new("Videos")
    {
        Patterns = ["*.mp4", "*.mov", "*.avi", "*.mkv", "*.webm"]
    };

    private static readonly FilePickerFileType AudioFileType = new("Audio")
    {
        Patterns = ["*.wav", "*.mp3", "*.aac", "*.flac", "*.ogg"]
    };

    public async Task<string?> ShowOpenProjectDialogAsync()
    {
        var topLevel = GetMainWindow();
        if (topLevel?.StorageProvider is null)
        {
            return null;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open MotCut Project",
            AllowMultiple = false,
            FileTypeFilter = [MotionStudioFileType]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> ShowSaveProjectDialogAsync(string suggestedFileName)
    {
        var topLevel = GetMainWindow();
        if (topLevel?.StorageProvider is null)
        {
            return null;
        }

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save MotCut Project",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "motionstudio",
            FileTypeChoices = [MotionStudioFileType]
        });

        return file?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> ShowImportMediaDialogAsync()
    {
        var topLevel = GetMainWindow();
        if (topLevel?.StorageProvider is null)
        {
            return [];
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Media",
            AllowMultiple = true,
            FileTypeFilter = [AllMediaFileType, ImageFileType, VideoFileType, AudioFileType]
        });

        return files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();
    }

    private static Window? GetMainWindow()
        => (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public async Task<string?> ShowExportSaveFileDialogAsync(string suggestedFileName, ExportFormat format, Window? owner = null)
    {
        var topLevel = owner ?? GetMainWindow();
        if (topLevel?.StorageProvider is null)
        {
            return null;
        }

        var (label, ext) = format == ExportFormat.Wav
            ? ("WAV Audio (PCM)", "wav")
            : ("MP4 Video", "mp4");

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = format == ExportFormat.Wav ? "Export WAV Audio" : "Export MP4 Video",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = ext,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(label) { Patterns = [$"*.{ext}"] }]
        });

        return file?.TryGetLocalPath();
    }

    public async Task<string?> ShowExportFolderPickerDialogAsync(string? title = null, Window? owner = null)
    {
        var topLevel = owner ?? GetMainWindow();
        if (topLevel?.StorageProvider is null)
        {
            return null;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title ?? "Select Output Folder",
            AllowMultiple = false
        });

        return folders.FirstOrDefault()?.TryGetLocalPath();
    }
}
