namespace MotionStudio.Media;

public sealed class FFmpegLocator
{
    public string? FFmpegPath { get; }
    public string? FFprobePath { get; }
    public bool IsAvailable => !string.IsNullOrEmpty(FFmpegPath) && !string.IsNullOrEmpty(FFprobePath);

    public FFmpegLocator()
    {
        FFmpegPath = FindExecutable("ffmpeg.exe");
        FFprobePath = FindExecutable("ffprobe.exe");
    }

    public FFmpegLocator(string? ffmpegPath, string? ffprobePath)
    {
        FFmpegPath = File.Exists(ffmpegPath) ? ffmpegPath : null;
        FFprobePath = File.Exists(ffprobePath) ? ffprobePath : null;
    }

    private static string? FindExecutable(string fileName)
    {
        var envPath = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            if (File.Exists(envPath) && string.Equals(Path.GetFileName(envPath), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return envPath;
            }

            var candidate = Path.Combine(envPath, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var localDirs = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg"),
            @"C:\ffmpeg\bin"
        };

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            localDirs.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links"));
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            localDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        foreach (var dir in localDirs)
        {
            try
            {
                var full = Path.Combine(dir, fileName);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
                // Ignore malformed PATH entries
            }
        }

        return null;
    }
}
