using Microsoft.Data.Sqlite;
using MotionStudio.Core;
using MotionStudio.Domain.Media;
using SQLitePCL;

namespace MotionStudio.Media;

public static class MediaCachePaths
{
    public static string GetCacheRoot()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = string.IsNullOrEmpty(localAppData)
            ? Path.Combine(Path.GetTempPath(), "MotionStudio", "Cache")
            : Path.Combine(localAppData, "MotionStudio", "Cache");
        Directory.CreateDirectory(root);
        return root;
    }

    public static string GetThumbnailsDirectory()
    {
        var dir = Path.Combine(GetCacheRoot(), "Thumbnails");
        Directory.CreateDirectory(dir);
        return dir;
    }
}

public sealed class SqliteMediaMetadataStore : IMediaMetadataStore
{
    private static int _sqliteInitialized;
    private readonly string _connectionString;
    private bool _schemaInitialized;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SqliteMediaMetadataStore(string? databasePath = null)
    {
        if (Interlocked.Exchange(ref _sqliteInitialized, 1) == 0)
        {
            Batteries_V2.Init();
        }

        var path = databasePath ?? Path.Combine(MediaCachePaths.GetCacheRoot(), "media_index.db");
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    public async Task<MediaAsset?> TryGetCachedAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        var info = new FileInfo(filePath);
        var normalizedPath = Path.GetFullPath(filePath);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT asset_id, file_name, media_type, file_size, last_write_utc,
                       duration_ticks, width, height, frame_rate, sample_rate, channels,
                       thumbnail_path, waveform_peaks, video_codec, audio_codec
                FROM media_assets
                WHERE normalized_path = $path
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$path", normalizedPath);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var cachedSize = reader.GetInt64(3);
            var cachedWrite = reader.GetInt64(4);
            if (cachedSize != info.Length || cachedWrite != info.LastWriteTimeUtc.Ticks)
            {
                return null;
            }

            var assetId = Guid.Parse(reader.GetString(0));
            var fileName = reader.GetString(1);
            var mediaType = Enum.Parse<MediaType>(reader.GetString(2));
            TimeSpan? duration = reader.IsDBNull(5) ? null : TimeSpan.FromTicks(reader.GetInt64(5));
            int? width = reader.IsDBNull(6) ? null : reader.GetInt32(6);
            int? height = reader.IsDBNull(7) ? null : reader.GetInt32(7);
            double? fps = reader.IsDBNull(8) ? null : reader.GetDouble(8);
            int? sampleRate = reader.IsDBNull(9) ? null : reader.GetInt32(9);
            int? channels = reader.IsDBNull(10) ? null : reader.GetInt32(10);
            var thumbPath = reader.IsDBNull(11) ? null : reader.GetString(11);
            float[]? peaks = reader.IsDBNull(12) ? null : DeserializePeaks((byte[])reader.GetValue(12));
            var videoCodec = reader.IsDBNull(13) ? null : reader.GetString(13);
            var audioCodec = reader.IsDBNull(14) ? null : reader.GetString(14);

            if (!string.IsNullOrEmpty(thumbPath) && !File.Exists(thumbPath))
            {
                thumbPath = null;
            }

            return new MediaAsset(
                assetId,
                normalizedPath,
                fileName,
                mediaType,
                duration,
                width,
                height,
                fps,
                sampleRate,
                channels,
                thumbPath,
                MediaImportStatus.Ready,
                null,
                peaks,
                videoCodec,
                audioCodec);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(MediaAsset asset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!File.Exists(asset.FilePath))
        {
            return;
        }

        var info = new FileInfo(asset.FilePath);
        var normalizedPath = Path.GetFullPath(asset.FilePath);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO media_assets (
                    normalized_path, asset_id, file_name, media_type, file_size, last_write_utc,
                    duration_ticks, width, height, frame_rate, sample_rate, channels,
                    thumbnail_path, waveform_peaks, video_codec, audio_codec
                ) VALUES (
                    $path, $asset_id, $file_name, $media_type, $file_size, $last_write_utc,
                    $duration_ticks, $width, $height, $frame_rate, $sample_rate, $channels,
                    $thumbnail_path, $waveform_peaks, $video_codec, $audio_codec
                )
                ON CONFLICT(normalized_path) DO UPDATE SET
                    asset_id = excluded.asset_id,
                    file_name = excluded.file_name,
                    media_type = excluded.media_type,
                    file_size = excluded.file_size,
                    last_write_utc = excluded.last_write_utc,
                    duration_ticks = excluded.duration_ticks,
                    width = excluded.width,
                    height = excluded.height,
                    frame_rate = excluded.frame_rate,
                    sample_rate = excluded.sample_rate,
                    channels = excluded.channels,
                    thumbnail_path = excluded.thumbnail_path,
                    waveform_peaks = excluded.waveform_peaks,
                    video_codec = excluded.video_codec,
                    audio_codec = excluded.audio_codec;
                """;
            cmd.Parameters.AddWithValue("$path", normalizedPath);
            cmd.Parameters.AddWithValue("$asset_id", asset.AssetId.ToString());
            cmd.Parameters.AddWithValue("$file_name", asset.FileName);
            cmd.Parameters.AddWithValue("$media_type", asset.MediaType.ToString());
            cmd.Parameters.AddWithValue("$file_size", info.Length);
            cmd.Parameters.AddWithValue("$last_write_utc", info.LastWriteTimeUtc.Ticks);
            cmd.Parameters.AddWithValue("$duration_ticks", (object?)asset.Duration?.Ticks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$width", (object?)asset.Width ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$height", (object?)asset.Height ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$frame_rate", (object?)asset.FrameRate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sample_rate", (object?)asset.AudioSampleRate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$channels", (object?)asset.AudioChannels ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$thumbnail_path", (object?)asset.ThumbnailPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$waveform_peaks", asset.WaveformPeaks is null ? DBNull.Value : SerializePeaks(asset.WaveformPeaks));
            cmd.Parameters.AddWithValue("$video_codec", (object?)asset.VideoCodec ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$audio_codec", (object?)asset.AudioCodec ?? DBNull.Value);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(Guid assetId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM media_assets WHERE asset_id = $id;";
            cmd.Parameters.AddWithValue("$id", assetId.ToString());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaInitialized)
        {
            return;
        }

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS media_assets (
                normalized_path TEXT PRIMARY KEY,
                asset_id TEXT NOT NULL,
                file_name TEXT NOT NULL,
                media_type TEXT NOT NULL,
                file_size INTEGER NOT NULL,
                last_write_utc INTEGER NOT NULL,
                duration_ticks INTEGER NULL,
                width INTEGER NULL,
                height INTEGER NULL,
                frame_rate REAL NULL,
                sample_rate INTEGER NULL,
                channels INTEGER NULL,
                thumbnail_path TEXT NULL,
                waveform_peaks BLOB NULL,
                video_codec TEXT NULL,
                audio_codec TEXT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await EnsureColumnExistsAsync(conn, "video_codec", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(conn, "audio_codec", "TEXT NULL", cancellationToken).ConfigureAwait(false);
        _schemaInitialized = true;
    }

    private static async Task EnsureColumnExistsAsync(
        SqliteConnection conn,
        string columnName,
        string columnDef,
        CancellationToken cancellationToken)
    {
        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "PRAGMA table_info(media_assets);";
        await using var reader = await checkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        await reader.CloseAsync().ConfigureAwait(false);

        await using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE media_assets ADD COLUMN {columnName} {columnDef};";
        await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static byte[] SerializePeaks(float[] peaks)
    {
        var bytes = new byte[peaks.Length * sizeof(float)];
        Buffer.BlockCopy(peaks, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] DeserializePeaks(byte[] bytes)
    {
        var peaks = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, peaks, 0, peaks.Length * sizeof(float));
        return peaks;
    }
}
