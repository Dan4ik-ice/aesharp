using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MotionStudio.Core;
using MotionStudio.Domain.Media;

namespace MotionStudio.UI.Services;

/// <summary>
/// Bounded, asynchronous cache of lightweight Avalonia Bitmaps for Timeline Image clip
/// thumbnails and Video filmstrip tiles. Decodes/loads on background threads without blocking
/// the UI thread and deterministically disposes all Avalonia Bitmap handles on eviction or close.
/// </summary>
public sealed class TimelineThumbnailCache : IDisposable
{
    public const int VideoFilmstripBucketCount = 8;
    private const int FilmstripDecodeWidth = 96;
    private const int FilmstripDecodeHeight = 54;
    private const int MaxCachedBitmaps = 160;

    private readonly record struct ThumbKey(Guid AssetId, int Bucket);

    private readonly IMediaFrameDecoder? _frameDecoder;
    private readonly object _lock = new();
    private readonly Dictionary<ThumbKey, LinkedListNode<(ThumbKey Key, Bitmap Bitmap)>> _cache = [];
    private readonly LinkedList<(ThumbKey Key, Bitmap Bitmap)> _lru = [];
    private readonly HashSet<ThumbKey> _inFlight = [];
    private readonly SemaphoreSlim _decodeGate = new(2, 2);

    private CancellationTokenSource _cts = new();
    private int _epoch;
    private bool _disposed;

    public TimelineThumbnailCache(IMediaFrameDecoder? frameDecoder)
    {
        _frameDecoder = frameDecoder;
    }

    public int CachedBitmapCount
    {
        get { lock (_lock) { return _cache.Count; } }
    }

    /// <summary>
    /// Attempts to fetch an already-cached Image thumbnail synchronously.
    /// </summary>
    public Bitmap? TryGetImageThumbnail(Guid assetId) => TryGetBitmap(new ThumbKey(assetId, -1));

    /// <summary>
    /// Attempts to fetch an already-cached Video filmstrip bucket thumbnail synchronously.
    /// </summary>
    public Bitmap? TryGetVideoFilmstripBucket(Guid assetId, int bucket) => TryGetBitmap(new ThumbKey(assetId, bucket));

    /// <summary>
    /// Requests asynchronous loading of an Image clip thumbnail on a background thread.
    /// Invokes <paramref name="onReady"/> on the UI thread once cached.
    /// </summary>
    public void RequestImageThumbnail(MediaAsset asset, Action onReady)
    {
        if (_disposed || Avalonia.Application.Current is null || asset.Status == MediaImportStatus.Missing)
        {
            return;
        }

        var key = new ThumbKey(asset.AssetId, -1);
        int capturedEpoch;
        CancellationToken ct;

        lock (_lock)
        {
            if (_disposed || _cache.ContainsKey(key) || !_inFlight.Add(key))
            {
                return;
            }

            capturedEpoch = _epoch;
            ct = _cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _decodeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    Bitmap? bitmap = null;

                    if (!string.IsNullOrWhiteSpace(asset.ThumbnailPath) && File.Exists(asset.ThumbnailPath))
                    {
                        var bytes = await File.ReadAllBytesAsync(asset.ThumbnailPath, ct).ConfigureAwait(false);
                        using var ms = new MemoryStream(bytes, writable: false);
                        bitmap = new Bitmap(ms);
                    }
                    else if (_frameDecoder is not null && File.Exists(asset.FilePath))
                    {
                        var frame = await _frameDecoder.DecodeFrameAsync(
                            asset,
                            compositionFrame: 0,
                            compositionFps: 30.0,
                            maxWidth: FilmstripDecodeWidth,
                            maxHeight: FilmstripDecodeHeight,
                            layerStartSeconds: 0.0,
                            cancellationToken: ct).ConfigureAwait(false);

                        if (frame is not null)
                        {
                            bitmap = CreateWriteableBitmapFromBgra(frame);
                        }
                    }

                    if (bitmap is not null)
                    {
                        if (StoreBitmap(key, bitmap, capturedEpoch))
                        {
                            UiThread.Run(onReady);
                        }
                        else
                        {
                            bitmap.Dispose();
                        }
                    }
                }
                finally
                {
                    _decodeGate.Release();
                }
            }
            catch
            {
                // Canceled or invalid media file — ignore gracefully
            }
            finally
            {
                lock (_lock)
                {
                    _inFlight.Remove(key);
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Requests asynchronous decoding of sampled Video filmstrip buckets on background threads.
    /// Invokes <paramref name="onBucketReady"/> on the UI thread as thumbnails become ready.
    /// </summary>
    public void RequestVideoFilmstrip(MediaAsset asset, Action onBucketReady)
    {
        if (_disposed ||
            Avalonia.Application.Current is null ||
            asset.Status == MediaImportStatus.Missing ||
            !File.Exists(asset.FilePath))
        {
            return;
        }

        var durationSec = Math.Max(0.1, asset.Duration?.TotalSeconds ?? 1.0);
        var fps = asset.FrameRate is > 0.5 and <= 240.0 ? asset.FrameRate.Value : 30.0;

        for (var b = 0; b < VideoFilmstripBucketCount; b++)
        {
            var bucket = b;
            var key = new ThumbKey(asset.AssetId, bucket);
            int capturedEpoch;
            CancellationToken ct;

            lock (_lock)
            {
                if (_disposed || _cache.ContainsKey(key) || !_inFlight.Add(key))
                {
                    continue;
                }

                capturedEpoch = _epoch;
                ct = _cts.Token;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await _decodeGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        Bitmap? bitmap = null;

                        if (_frameDecoder is not null)
                        {
                            var frac = VideoFilmstripBucketCount <= 1
                                ? 0.0
                                : (double)bucket / VideoFilmstripBucketCount;
                            var targetSec = Math.Clamp(frac * durationSec, 0.0, Math.Max(0.0, durationSec - 0.04));
                            var targetFrame = (long)Math.Round(targetSec * fps);

                            var decoded = await _frameDecoder.DecodeFrameAsync(
                                asset,
                                compositionFrame: targetFrame,
                                compositionFps: fps,
                                maxWidth: FilmstripDecodeWidth,
                                maxHeight: FilmstripDecodeHeight,
                                layerStartSeconds: 0.0,
                                cancellationToken: ct).ConfigureAwait(false);

                            if (decoded is not null)
                            {
                                bitmap = CreateWriteableBitmapFromBgra(decoded);
                            }
                        }

                        // Fallback to the asset's generated thumbnail PNG for bucket 0 if frame decode returned null
                        if (bitmap is null &&
                            bucket == 0 &&
                            !string.IsNullOrWhiteSpace(asset.ThumbnailPath) &&
                            File.Exists(asset.ThumbnailPath))
                        {
                            var bytes = await File.ReadAllBytesAsync(asset.ThumbnailPath, ct).ConfigureAwait(false);
                            using var ms = new MemoryStream(bytes, writable: false);
                            bitmap = new Bitmap(ms);
                        }

                        if (bitmap is not null)
                        {
                            if (StoreBitmap(key, bitmap, capturedEpoch))
                            {
                                UiThread.Run(onBucketReady);
                            }
                            else
                            {
                                bitmap.Dispose();
                            }
                        }
                    }
                    finally
                    {
                        _decodeGate.Release();
                    }
                }
                catch
                {
                    // Canceled or decode failure — ignore gracefully
                }
                finally
                {
                    lock (_lock)
                    {
                        _inFlight.Remove(key);
                    }
                }
            }, CancellationToken.None);
        }
    }

    public void EvictAsset(Guid assetId)
    {
        List<Bitmap>? toDispose = null;
        lock (_lock)
        {
            var keys = _cache.Keys.Where(k => k.AssetId == assetId).ToList();
            foreach (var key in keys)
            {
                if (_cache.Remove(key, out var node))
                {
                    _lru.Remove(node);
                    toDispose ??= [];
                    toDispose.Add(node.Value.Bitmap);
                }
            }
        }

        DisposeBitmaps(toDispose);
    }

    public void Clear()
    {
        List<Bitmap> toDispose;
        CancellationTokenSource oldCts;

        lock (_lock)
        {
            _epoch++;
            oldCts = _cts;
            _cts = new CancellationTokenSource();
            _inFlight.Clear();

            toDispose = new List<Bitmap>(_lru.Count);
            foreach (var entry in _lru)
            {
                toDispose.Add(entry.Bitmap);
            }

            _lru.Clear();
            _cache.Clear();
        }

        try { oldCts.Cancel(); } catch { }
        oldCts.Dispose();
        DisposeBitmaps(toDispose);
    }

    private Bitmap? TryGetBitmap(ThumbKey key)
    {
        lock (_lock)
        {
            if (_disposed || !_cache.TryGetValue(key, out var node))
            {
                return null;
            }

            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }

            return node.Value.Bitmap;
        }
    }

    private bool StoreBitmap(ThumbKey key, Bitmap bitmap, int expectedEpoch)
    {
        List<Bitmap>? evicted = null;
        lock (_lock)
        {
            if (_disposed || _epoch != expectedEpoch)
            {
                return false;
            }

            if (_cache.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                _cache.Remove(key);
                evicted ??= [];
                evicted.Add(existing.Value.Bitmap);
            }

            var node = new LinkedListNode<(ThumbKey, Bitmap)>((key, bitmap));
            _lru.AddFirst(node);
            _cache[key] = node;

            while (_cache.Count > MaxCachedBitmaps && _lru.Last is not null)
            {
                var tail = _lru.Last;
                _lru.RemoveLast();
                _cache.Remove(tail.Value.Key);
                evicted ??= [];
                evicted.Add(tail.Value.Bitmap);
            }
        }

        DisposeBitmaps(evicted);
        return true;
    }

    private static WriteableBitmap? CreateWriteableBitmapFromBgra(DecodedFrameData frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length < frame.Width * frame.Height * 4)
        {
            return null;
        }

        var wb = new WriteableBitmap(
            new PixelSize(frame.Width, frame.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var locked = wb.Lock())
        {
            var srcRowBytes = frame.Width * 4;
            if (locked.RowBytes == srcRowBytes)
            {
                Marshal.Copy(frame.BgraPixels, 0, locked.Address, srcRowBytes * frame.Height);
            }
            else
            {
                for (var y = 0; y < frame.Height; y++)
                {
                    Marshal.Copy(
                        frame.BgraPixels,
                        y * srcRowBytes,
                        IntPtr.Add(locked.Address, y * locked.RowBytes),
                        srcRowBytes);
                }
            }
        }

        return wb;
    }

    private static void DisposeBitmaps(List<Bitmap>? bitmaps)
    {
        if (bitmaps is null || bitmaps.Count == 0)
        {
            return;
        }

        // Dispose on UI thread if Avalonia is active so no active Image control renders a freed bitmap mid-frame
        if (Avalonia.Application.Current is not null)
        {
            UiThread.Run(() =>
            {
                foreach (var bmp in bitmaps)
                {
                    try { bmp.Dispose(); } catch { }
                }
            });
        }
        else
        {
            foreach (var bmp in bitmaps)
            {
                try { bmp.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        List<Bitmap> toDispose;
        CancellationTokenSource oldCts;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _epoch++;
            oldCts = _cts;
            _inFlight.Clear();

            toDispose = new List<Bitmap>(_lru.Count);
            foreach (var entry in _lru)
            {
                toDispose.Add(entry.Bitmap);
            }

            _lru.Clear();
            _cache.Clear();
        }

        try { oldCts.Cancel(); } catch { }
        oldCts.Dispose();
        _decodeGate.Dispose();
        DisposeBitmaps(toDispose);
    }
}
