using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MotionStudio.Core;
using MotionStudio.Domain.Media;
using SkiaSharp;

namespace MotionStudio.Media;

/// <summary>
/// Asynchronous image and video frame decoder backed by a bounded LRU cache, pooled multithreaded
/// native FFmpeg stream sessions, and a dedicated per-asset background look-ahead prefetch worker.
/// Guarantees monotonic sequential decoding without ThreadPool seek races, drops stale frames
/// gracefully when decoding cannot keep up, and bounds RAM usage strictly.
/// </summary>
public sealed class MediaFrameDecoder : IMediaFrameDecoder
{
    private readonly record struct CacheKey(Guid AssetId, long SourceFrameIndex);

    private sealed record PrefetchRequest(
        MediaAsset Asset,
        long CompositionFrame,
        double CompositionFps,
        int MaxWidth,
        int MaxHeight,
        double LayerStartSeconds,
        int PrefetchFramesAhead);

    private const int MaxCacheEntries = 96;
    private const long MaxCacheBytes = 160L * 1024 * 1024;
    private const int MaxPrefetchAhead = 16;

    private readonly FFmpegLocator _locator;
    private readonly IMediaDiagnosticsLogger _logger;
    private readonly object _cacheLock = new();
    private readonly Dictionary<CacheKey, LinkedListNode<(CacheKey Key, DecodedFrameData Frame)>> _cacheMap = [];
    private readonly LinkedList<(CacheKey Key, DecodedFrameData Frame)> _lruOrder = [];
    private readonly ConcurrentDictionary<CacheKey, Task<DecodedFrameData?>> _inFlight = new();
    private readonly ConcurrentDictionary<Guid, NativeVideoDecoderSession> _videoSessions = new();
    private readonly ConcurrentDictionary<Guid, VideoAssetPlaybackWorker> _prefetchWorkers = new();
    private readonly ConcurrentDictionary<Guid, long> _assetEpochs = new();
    private readonly SemaphoreSlim _decodeGate = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

    private long _globalCacheEpoch;
    private long _currentCacheBytes;
    private int _totalDecodeCount;
    private bool _disposed;

    /// <summary>
    /// Diagnostic counter tracking actual underlying decode invocations (verifies cache reuse across differing FPS).
    /// </summary>
    public int TotalDecodeOperations => Volatile.Read(ref _totalDecodeCount);

    public int CachedFrameCount
    {
        get { lock (_cacheLock) { return _cacheMap.Count; } }
    }

    public long CachedBytes
    {
        get { lock (_cacheLock) { return _currentCacheBytes; } }
    }

    public event EventHandler<Guid>? FrameDecoded;

    public MediaFrameDecoder(FFmpegLocator locator, IMediaDiagnosticsLogger? logger = null)
    {
        _locator = locator;
        _logger = logger ?? MediaDiagnosticsLogger.Shared;
    }

    public DecodedFrameData? TryGetCachedFrame(
        MediaAsset asset,
        long compositionFrame,
        double compositionFps,
        double layerStartSeconds = 0.0)
    {
        var (key, _) = ResolveSourceFrame(asset, compositionFrame, compositionFps, layerStartSeconds);
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _lruOrder.Remove(node);
                _lruOrder.AddFirst(node);
                return node.Value.Frame;
            }
        }

        return null;
    }

    public void RequestPrefetch(
        MediaAsset asset,
        long compositionFrame,
        double compositionFps,
        int maxWidth = 960,
        int maxHeight = 540,
        double layerStartSeconds = 0.0,
        int prefetchFramesAhead = 8)
    {
        if (_disposed || asset.Status == MediaImportStatus.Missing || !File.Exists(asset.FilePath))
        {
            return;
        }

        if (asset.MediaType == MediaType.Image)
        {
            if (TryGetCachedFrame(asset, 0, compositionFps, 0.0) is null)
            {
                _ = DecodeFrameAsync(asset, 0, compositionFps, maxWidth, maxHeight, 0.0);
            }
            return;
        }

        if (asset.MediaType != MediaType.Video)
        {
            return;
        }

        var clampedAhead = Math.Clamp(prefetchFramesAhead, 0, MaxPrefetchAhead);
        var request = new PrefetchRequest(
            asset,
            Math.Max(0L, compositionFrame),
            compositionFps,
            maxWidth,
            maxHeight,
            layerStartSeconds,
            clampedAhead);

        var worker = _prefetchWorkers.GetOrAdd(asset.AssetId, id => new VideoAssetPlaybackWorker(this, id));
        if (_disposed)
        {
            if (_prefetchWorkers.TryRemove(asset.AssetId, out var orphan))
            {
                orphan.Dispose();
            }
            return;
        }

        worker.Submit(request);
    }

    public async Task<DecodedFrameData?> DecodeFrameAsync(
        MediaAsset asset,
        long compositionFrame,
        double compositionFps,
        int maxWidth = 960,
        int maxHeight = 540,
        double layerStartSeconds = 0.0,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || asset.Status == MediaImportStatus.Missing || !File.Exists(asset.FilePath))
        {
            return null;
        }

        var cached = TryGetCachedFrame(asset, compositionFrame, compositionFps, layerStartSeconds);
        if (cached is not null)
        {
            return cached;
        }

        var (key, targetSeconds) = ResolveSourceFrame(asset, compositionFrame, compositionFps, layerStartSeconds);
        var task = _inFlight.GetOrAdd(key, _ => DecodeAndCacheCoreAsync(
            key,
            asset,
            targetSeconds,
            maxWidth,
            maxHeight,
            cancellationToken));

        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError("FrameDecoder", $"DecodeFrameAsync failed for '{asset.FileName}' @ frame {compositionFrame}.", ex);
            return null;
        }
    }

    public void EvictAsset(Guid assetId)
    {
        _assetEpochs.AddOrUpdate(assetId, 1, (_, prev) => prev + 1);

        if (_prefetchWorkers.TryRemove(assetId, out var worker))
        {
            worker.Dispose();
        }

        lock (_cacheLock)
        {
            var keysToRemove = _cacheMap.Keys.Where(k => k.AssetId == assetId).ToList();
            foreach (var key in keysToRemove)
            {
                if (_cacheMap.Remove(key, out var node))
                {
                    _currentCacheBytes -= node.Value.Frame.BgraPixels.Length;
                    _lruOrder.Remove(node);
                }
            }
        }

        if (_videoSessions.TryRemove(assetId, out var session))
        {
            session.Dispose();
        }
    }

    public void ClearCache()
    {
        Interlocked.Increment(ref _globalCacheEpoch);
        _assetEpochs.Clear();

        foreach (var kvp in _prefetchWorkers)
        {
            if (_prefetchWorkers.TryRemove(kvp.Key, out var worker))
            {
                worker.Dispose();
            }
        }

        lock (_cacheLock)
        {
            _cacheMap.Clear();
            _lruOrder.Clear();
            _currentCacheBytes = 0;
        }

        foreach (var kvp in _videoSessions)
        {
            if (_videoSessions.TryRemove(kvp.Key, out var session))
            {
                session.Dispose();
            }
        }
    }

    private (long GlobalEpoch, long AssetEpoch) CaptureEpochs(Guid assetId)
        => (Interlocked.Read(ref _globalCacheEpoch), _assetEpochs.GetValueOrDefault(assetId, 0L));

    private bool AreEpochsCurrent(Guid assetId, (long GlobalEpoch, long AssetEpoch) snapshot)
        => !_disposed &&
           Interlocked.Read(ref _globalCacheEpoch) == snapshot.GlobalEpoch &&
           _assetEpochs.GetValueOrDefault(assetId, 0L) == snapshot.AssetEpoch;

    private bool HasCacheKey(CacheKey key)
    {
        lock (_cacheLock)
        {
            return _cacheMap.ContainsKey(key);
        }
    }

    private static (CacheKey Key, double TargetSourceSeconds) ResolveSourceFrame(
        MediaAsset asset,
        long compositionFrame,
        double compositionFps,
        double layerStartSeconds)
    {
        if (asset.MediaType == MediaType.Image)
        {
            return (new CacheKey(asset.AssetId, 0), 0.0);
        }

        var safeCompFps = compositionFps is > 0.5 and <= 240.0 ? compositionFps : 30.0;
        var sourceFps = asset.FrameRate is > 0.5 and <= 240.0 ? asset.FrameRate.Value : safeCompFps;

        var compSeconds = Math.Max(0.0, compositionFrame) / safeCompFps;
        var localSeconds = Math.Max(0.0, compSeconds - Math.Max(0.0, layerStartSeconds));

        if (asset.Duration.HasValue && asset.Duration.Value.TotalSeconds > 0)
        {
            var totalSourceFrames = Math.Max(1L, (long)Math.Round(asset.Duration.Value.TotalSeconds * sourceFps));
            var rawFrame = (long)Math.Floor((localSeconds * sourceFps) + 1e-5);
            var clampedFrame = Math.Clamp(rawFrame, 0L, totalSourceFrames - 1);
            return (new CacheKey(asset.AssetId, clampedFrame), clampedFrame / sourceFps);
        }

        var frameIdx = Math.Max(0L, (long)Math.Floor((localSeconds * sourceFps) + 1e-5));
        return (new CacheKey(asset.AssetId, frameIdx), frameIdx / sourceFps);
    }

    private async Task<DecodedFrameData?> DecodeAndCacheCoreAsync(
        CacheKey key,
        MediaAsset asset,
        double targetSeconds,
        int maxWidth,
        int maxHeight,
        CancellationToken cancellationToken)
    {
        var epochSnapshot = CaptureEpochs(asset.AssetId);
        await _decodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!AreEpochsCurrent(asset.AssetId, epochSnapshot))
            {
                return null;
            }

            // Re-check cache in case a sibling task or prefetch worker populated it while awaiting gate
            lock (_cacheLock)
            {
                if (_cacheMap.TryGetValue(key, out var existing))
                {
                    return existing.Value.Frame;
                }
            }

            DecodedFrameData? decoded = asset.MediaType switch
            {
                MediaType.Image => await DecodeImageAsync(asset.FilePath, maxWidth, maxHeight, cancellationToken).ConfigureAwait(false),
                MediaType.Video => await DecodeVideoFrameAsync(asset, targetSeconds, maxWidth, maxHeight, epochSnapshot, cancellationToken).ConfigureAwait(false),
                _ => null
            };

            if (decoded is not null && AreEpochsCurrent(asset.AssetId, epochSnapshot))
            {
                Interlocked.Increment(ref _totalDecodeCount);
                InsertCacheEntry(key, decoded);
                FrameDecoded?.Invoke(this, asset.AssetId);
            }

            return decoded;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
            if (!_disposed)
            {
                try
                {
                    _decodeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently
                }
            }
        }
    }

    private DecodedFrameData? DecodeVideoFrameSync(
        MediaAsset asset,
        double targetSeconds,
        int maxWidth,
        int maxHeight,
        (long GlobalEpoch, long AssetEpoch) epochSnapshot)
    {
        if (!AreEpochsCurrent(asset.AssetId, epochSnapshot) || !FFmpegNativeRuntime.IsAvailable)
        {
            return null;
        }

        if (!_videoSessions.TryGetValue(asset.AssetId, out var session))
        {
            var opened = NativeVideoDecoderSession.TryOpen(asset.FilePath, _logger, enableMultithreading: true);
            if (opened is null)
            {
                return null;
            }

            if (!AreEpochsCurrent(asset.AssetId, epochSnapshot))
            {
                opened.Dispose();
                return null;
            }

            session = _videoSessions.GetOrAdd(asset.AssetId, opened);
            if (!ReferenceEquals(session, opened))
            {
                opened.Dispose();
            }

            if (!AreEpochsCurrent(asset.AssetId, epochSnapshot) && _videoSessions.TryRemove(asset.AssetId, out var orphan))
            {
                orphan.Dispose();
                return null;
            }
        }

        return session.DecodeFrameAtTime(targetSeconds, maxWidth, maxHeight);
    }

    private async Task<DecodedFrameData?> DecodeImageAsync(
        string filePath,
        int maxWidth,
        int maxHeight,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var original = SKBitmap.Decode(fs);
                if (original is null || original.Width <= 0 || original.Height <= 0)
                {
                    return null;
                }

                var scale = Math.Min(1.0, Math.Min((double)maxWidth / original.Width, (double)maxHeight / original.Height));
                var targetW = Math.Max(1, (int)Math.Round(original.Width * scale));
                var targetH = Math.Max(1, (int)Math.Round(original.Height * scale));

                var targetInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var bgraBitmap = new SKBitmap(targetInfo);
                using var canvas = new SKCanvas(bgraBitmap);
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(original, new SKRect(0, 0, targetW, targetH));
                canvas.Flush();

                var bytes = bgraBitmap.Bytes;
                return new DecodedFrameData(targetW, targetH, bytes);
            }, cancellationToken).ConfigureAwait(false);

            if (result is not null)
            {
                return result;
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // Fallback to FFmpeg for compressed TIFF variants unsupported by SkiaSharp
        }

        if (FFmpegNativeRuntime.IsAvailable)
        {
            return await Task.Run(
                () => FFmpegMediaBackend.DecodeSingleFrame(filePath, 0.0, maxWidth, maxHeight, _logger),
                cancellationToken).ConfigureAwait(false);
        }

        if (_locator.IsAvailable)
        {
            return await DecodeViaFFmpegCliRawBgraAsync(filePath, null, null, 0.0, maxWidth, maxHeight, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<DecodedFrameData?> DecodeVideoFrameAsync(
        MediaAsset asset,
        double targetSeconds,
        int maxWidth,
        int maxHeight,
        (long GlobalEpoch, long AssetEpoch) epochSnapshot,
        CancellationToken cancellationToken)
    {
        if (FFmpegNativeRuntime.IsAvailable)
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return DecodeVideoFrameSync(asset, targetSeconds, maxWidth, maxHeight, epochSnapshot);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (_locator.IsAvailable && asset.Width.HasValue && asset.Height.HasValue)
        {
            return await DecodeViaFFmpegCliRawBgraAsync(
                asset.FilePath,
                asset.Width,
                asset.Height,
                targetSeconds,
                maxWidth,
                maxHeight,
                cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<DecodedFrameData?> DecodeViaFFmpegCliRawBgraAsync(
        string filePath,
        int? knownWidth,
        int? knownHeight,
        double seekSeconds,
        int maxWidth,
        int maxHeight,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_locator.FFmpegPath))
        {
            return null;
        }

        int srcW = knownWidth ?? 0;
        int srcH = knownHeight ?? 0;

        if (srcW <= 0 || srcH <= 0)
        {
            var probe = new MediaProbeService(_locator);
            var info = await probe.ProbeAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (!info.IsSuccess || !info.Width.HasValue || !info.Height.HasValue)
            {
                return null;
            }
            srcW = info.Width.Value;
            srcH = info.Height.Value;
        }

        var scale = Math.Min(1.0, Math.Min((double)maxWidth / srcW, (double)maxHeight / srcH));
        var outW = Math.Max(2, ((int)Math.Round(srcW * scale)) & ~1);
        var outH = Math.Max(2, ((int)Math.Round(srcH * scale)) & ~1);
        var expectedBytes = outW * outH * 4;

        var ss = seekSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _locator.FFmpegPath,
                Arguments = $"-v quiet -ss {ss} -i \"{filePath}\" -frames:v 1 -vf \"scale={outW}:{outH}\" -f rawvideo -pix_fmt bgra pipe:1",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!process.Start())
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            using var ms = new MemoryStream(expectedBytes);
            await process.StandardOutput.BaseStream.CopyToAsync(ms, timeoutCts.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            var buffer = ms.ToArray();
            if (buffer.Length < expectedBytes)
            {
                return null;
            }

            if (buffer.Length > expectedBytes)
            {
                Array.Resize(ref buffer, expectedBytes);
            }

            return new DecodedFrameData(outW, outH, buffer);
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
            return null;
        }
    }

    private void InsertCacheEntry(CacheKey key, DecodedFrameData frame)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var existing))
            {
                _currentCacheBytes -= existing.Value.Frame.BgraPixels.Length;
                _lruOrder.Remove(existing);
                _cacheMap.Remove(key);
            }

            var node = new LinkedListNode<(CacheKey, DecodedFrameData)>((key, frame));
            _lruOrder.AddFirst(node);
            _cacheMap[key] = node;
            _currentCacheBytes += frame.BgraPixels.Length;

            while ((_cacheMap.Count > MaxCacheEntries || _currentCacheBytes > MaxCacheBytes) && _lruOrder.Last is not null)
            {
                var victim = _lruOrder.Last;
                _lruOrder.RemoveLast();
                _cacheMap.Remove(victim.Value.Key);
                _currentCacheBytes -= victim.Value.Frame.BgraPixels.Length;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearCache();
        _decodeGate.Dispose();
    }

    /// <summary>
    /// Single-consumer background decode/prefetch worker dedicated to one video asset.
    /// Always reads the latest requested playhead position before each decode so skipped frames
    /// are dropped gracefully and sequential look-ahead frames are buffered strictly in order.
    /// </summary>
    private sealed class VideoAssetPlaybackWorker : IDisposable
    {
        private readonly MediaFrameDecoder _owner;
        private readonly Guid _assetId;
        private readonly object _reqLock = new();
        private readonly SemaphoreSlim _wakeSignal = new(0, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _workerTask;

        private PrefetchRequest? _latestRequest;
        private bool _disposed;

        public VideoAssetPlaybackWorker(MediaFrameDecoder owner, Guid assetId)
        {
            _owner = owner;
            _assetId = assetId;
            _workerTask = Task.Factory.StartNew(
                RunLoopAsync,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }

        public void Submit(PrefetchRequest request)
        {
            lock (_reqLock)
            {
                if (_disposed)
                {
                    return;
                }

                _latestRequest = request;
            }

            try
            {
                if (_wakeSignal.CurrentCount == 0)
                {
                    _wakeSignal.Release();
                }
            }
            catch (SemaphoreFullException)
            {
                // Already signaled
            }
            catch (ObjectDisposedException)
            {
                // Worker disposed concurrently
            }
        }

        private async Task RunLoopAsync()
        {
            var ct = _cts.Token;
            try
            {
                while (!ct.IsCancellationRequested && !_owner._disposed)
                {
                    await _wakeSignal.WaitAsync(ct).ConfigureAwait(false);

                    // Keep decoding strictly in monotonic order within the latest look-ahead window
                    // until all frames in [latest.CompositionFrame .. latest.CompositionFrame + ahead] are cached.
                    while (!ct.IsCancellationRequested && !_owner._disposed)
                    {
                        PrefetchRequest? req;
                        lock (_reqLock)
                        {
                            req = _latestRequest;
                        }

                        if (req is null)
                        {
                            break;
                        }

                        // Find the earliest uncached frame starting from the LIVE playhead position.
                        // If the playhead moved forward while we were decoding an earlier frame,
                        // stale intermediate frames are skipped automatically!
                        CacheKey? nextKey = null;
                        double nextTargetSeconds = 0.0;
                        long lastSeenSourceFrame = -1;

                        for (int offset = 0; offset <= req.PrefetchFramesAhead; offset++)
                        {
                            var (candidateKey, candidateSeconds) = ResolveSourceFrame(
                                req.Asset,
                                req.CompositionFrame + offset,
                                req.CompositionFps,
                                req.LayerStartSeconds);

                            if (candidateKey.SourceFrameIndex == lastSeenSourceFrame)
                            {
                                continue;
                            }
                            lastSeenSourceFrame = candidateKey.SourceFrameIndex;

                            if (!_owner.HasCacheKey(candidateKey))
                            {
                                nextKey = candidateKey;
                                nextTargetSeconds = candidateSeconds;
                                break;
                            }
                        }

                        if (!nextKey.HasValue)
                        {
                            // Entire look-ahead window is already buffered — sleep with 0% CPU until playhead moves.
                            break;
                        }

                        var decoded = await DecodeNextFrameAsync(req, nextKey.Value, nextTargetSeconds, ct).ConfigureAwait(false);
                        if (decoded is null)
                        {
                            // Failed to decode (corrupted/unreadable/EOF) — avoid tight spin loop.
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on eviction/disposal
            }
            catch (Exception ex)
            {
                _owner._logger.LogError("FrameDecoder", $"Background prefetch worker faulted for asset {_assetId}.", ex);
            }
        }

        private async Task<DecodedFrameData?> DecodeNextFrameAsync(
            PrefetchRequest req,
            CacheKey key,
            double targetSeconds,
            CancellationToken ct)
        {
            var task = _owner._inFlight.GetOrAdd(key, _ => _owner.DecodeAndCacheCoreAsync(
                key,
                req.Asset,
                targetSeconds,
                req.MaxWidth,
                req.MaxHeight,
                ct));

            try
            {
                return await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _owner._logger.LogError("FrameDecoder", $"Prefetch decode failed for '{req.Asset.FileName}'.", ex);
                return null;
            }
        }

        public void Dispose()
        {
            lock (_reqLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                _latestRequest = null;
            }

            try
            {
                _cts.Cancel();
            }
            catch { }

            try
            {
                _workerTask.Wait(TimeSpan.FromMilliseconds(250));
            }
            catch { }

            try
            {
                _wakeSignal.Dispose();
            }
            catch { }

            try
            {
                _cts.Dispose();
            }
            catch { }
        }
    }
}
