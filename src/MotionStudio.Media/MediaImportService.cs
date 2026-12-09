using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Media;

namespace MotionStudio.Media;

public sealed class MediaImportService : IMediaImportService
{
    private readonly IMediaProbe _probe;
    private readonly IMediaMetadataStore _metadataStore;
    private readonly ThumbnailAndWaveformGenerator _thumbnailGenerator;
    private readonly IMediaDiagnosticsLogger _logger;

    public MediaImportService(
        IMediaProbe probe,
        IMediaMetadataStore metadataStore,
        ThumbnailAndWaveformGenerator thumbnailGenerator,
        IMediaDiagnosticsLogger? logger = null)
    {
        _probe = probe;
        _metadataStore = metadataStore;
        _thumbnailGenerator = thumbnailGenerator;
        _logger = logger ?? MediaDiagnosticsLogger.Shared;
    }

    public async Task<MediaImportOutcome> ImportAsync(
        Project project,
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        if (string.IsNullOrWhiteSpace(filePath))
        {
            _logger.LogWarning("MediaImport", "Import rejected: empty file path.");
            return new MediaImportOutcome(false, false, null, "File path is empty.");
        }

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError("MediaImport", $"Invalid file path '{filePath}'.", ex);
            return new MediaImportOutcome(false, false, null, $"Invalid file path: {ex.Message}");
        }

        if (!File.Exists(normalizedPath))
        {
            _logger.LogWarning("MediaImport", $"Import failed — file not found: '{normalizedPath}'.");
            return new MediaImportOutcome(false, false, null, $"File not found: {Path.GetFileName(normalizedPath)}");
        }

        if (!SupportedMediaFormats.TryResolveMediaType(normalizedPath, out var mediaType))
        {
            var ext = Path.GetExtension(normalizedPath);
            _logger.LogWarning("MediaImport", $"Unsupported format '{ext}' for '{normalizedPath}'.");
            return new MediaImportOutcome(
                false,
                false,
                null,
                $"Unsupported file format '{ext}'.");
        }

        _logger.LogInfo("MediaImport", $"Starting import of '{normalizedPath}' (MediaType={mediaType}).");

        try
        {
            var existing = project.FindMediaAssetByPath(normalizedPath);
            if (existing is not null)
            {
                _logger.LogInfo("MediaImport", $"Duplicate import skipped for '{normalizedPath}' (AssetId={existing.AssetId}).");
                return new MediaImportOutcome(
                    false,
                    true,
                    existing,
                    $"Duplicate import skipped: '{existing.FileName}' is already in the project.");
            }

            progress?.Report(0.15);

            // Run probing, cache check, and thumbnail/waveform generation off the UI thread
            return await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                MediaAsset? cached = null;
                try
                {
                    cached = await _metadataStore.TryGetCachedAsync(normalizedPath, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception cacheEx)
                {
                    _logger.LogError("MediaCache", $"SQLite cache lookup failed for '{normalizedPath}'; falling back to fresh probe.", cacheEx);
                }

                if (cached is not null)
                {
                    var cachedAsset = new MediaAsset(
                        Guid.NewGuid(),
                        normalizedPath,
                        Path.GetFileName(normalizedPath),
                        cached.MediaType,
                        cached.Duration,
                        cached.Width,
                        cached.Height,
                        cached.FrameRate,
                        cached.AudioSampleRate,
                        cached.AudioChannels,
                        cached.ThumbnailPath,
                        MediaImportStatus.Ready,
                        null,
                        cached.WaveformPeaks,
                        cached.VideoCodec,
                        cached.AudioCodec);

                    progress?.Report(1.0);
                    _logger.LogInfo("MediaImport", $"Completed import from SQLite cache for '{normalizedPath}' (AssetId={cachedAsset.AssetId}).");
                    return new MediaImportOutcome(true, false, cachedAsset);
                }

                progress?.Report(0.35);

                var probe = await _probe.ProbeAsync(normalizedPath, cancellationToken).ConfigureAwait(false);
                if (!probe.IsSuccess)
                {
                    var reason = probe.ErrorMessage ?? "Media probe failed.";
                    _logger.LogWarning("MediaImport", $"Metadata probe failed for '{normalizedPath}': {reason}");
                    return new MediaImportOutcome(false, false, null, reason);
                }

                progress?.Report(0.65);

                var assetId = Guid.NewGuid();
                string? thumbnailPath = null;
                float[]? waveformPeaks = null;

                try
                {
                    switch (mediaType)
                    {
                        case MediaType.Image:
                            thumbnailPath = await _thumbnailGenerator
                                .GenerateImageThumbnailAsync(assetId, normalizedPath, cancellationToken)
                                .ConfigureAwait(false);
                            break;

                        case MediaType.Video:
                            thumbnailPath = await _thumbnailGenerator
                                .GenerateVideoThumbnailAsync(assetId, normalizedPath, probe.Duration, cancellationToken)
                                .ConfigureAwait(false);
                            if (probe.AudioChannels is > 0 && FFmpegNativeRuntime.IsAvailable)
                            {
                                waveformPeaks = FFmpegMediaBackend.ExtractAudioPeaks(normalizedPath, logger: _logger);
                            }
                            break;

                        case MediaType.Audio:
                            (thumbnailPath, waveformPeaks) = await _thumbnailGenerator
                                .GenerateAudioWaveformAsync(assetId, normalizedPath, cancellationToken)
                                .ConfigureAwait(false);
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception thumbEx)
                {
                    // Non-fatal: asset can still be imported even if thumbnail/waveform generation encountered an issue
                    _logger.LogError("Thumbnail", $"Thumbnail/waveform generation failed for '{normalizedPath}'; importing without preview thumbnail.", thumbEx);
                }

                progress?.Report(0.9);

                var asset = new MediaAsset(
                    assetId,
                    normalizedPath,
                    Path.GetFileName(normalizedPath),
                    mediaType,
                    probe.Duration,
                    probe.Width,
                    probe.Height,
                    probe.FrameRate,
                    probe.AudioSampleRate,
                    probe.AudioChannels,
                    thumbnailPath,
                    MediaImportStatus.Ready,
                    null,
                    waveformPeaks,
                    probe.VideoCodec,
                    probe.AudioCodec);

                try
                {
                    await _metadataStore.SaveAsync(asset, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception saveCacheEx)
                {
                    _logger.LogError("MediaCache", $"SQLite cache save failed for '{normalizedPath}' (non-fatal).", saveCacheEx);
                }

                progress?.Report(1.0);
                _logger.LogInfo("MediaImport", $"Completed import of '{normalizedPath}' ({asset.FormatDetails()}, AssetId={asset.AssetId}).");
                return new MediaImportOutcome(true, false, asset);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("MediaImport", $"Import cancelled for '{normalizedPath}'.");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("MediaImport", $"Unhandled exception importing '{normalizedPath}'.", ex);
            return new MediaImportOutcome(
                false,
                false,
                null,
                $"Failed to import '{Path.GetFileName(normalizedPath)}': {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<MediaImportOutcome>> ImportManyAsync(
        Project project,
        IEnumerable<string> filePaths,
        IProgress<(int Completed, int Total, string CurrentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);

        var paths = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var results = new List<MediaImportOutcome>(paths.Count);
        var batchSeenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _logger.LogInfo("MediaImport", $"Batch import started ({paths.Count} file(s)).");

        for (var i = 0; i < paths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawPath = paths[i];
            var fileName = Path.GetFileName(rawPath);
            progress?.Report((i, paths.Count, fileName));

            string normalized = rawPath;
            try
            {
                normalized = Path.GetFullPath(rawPath);
            }
            catch
            {
                // Handled inside ImportAsync
            }

            if (!batchSeenPaths.Add(normalized))
            {
                _logger.LogInfo("MediaImport", $"Duplicate path in same batch skipped: '{normalized}'.");
                results.Add(new MediaImportOutcome(
                    false,
                    true,
                    project.FindMediaAssetByPath(normalized),
                    $"Duplicate selection skipped: '{fileName}'."));
                progress?.Report((i + 1, paths.Count, fileName));
                continue;
            }

            var outcome = await ImportAsync(project, rawPath, null, cancellationToken).ConfigureAwait(false);
            results.Add(outcome);

            progress?.Report((i + 1, paths.Count, fileName));
        }

        var okCount = results.Count(r => r.IsSuccess);
        var dupCount = results.Count(r => r.IsDuplicate);
        var failCount = results.Count - okCount - dupCount;
        _logger.LogInfo("MediaImport", $"Batch import finished: {okCount} succeeded, {dupCount} duplicate(s), {failCount} failed.");

        return results;
    }
}
