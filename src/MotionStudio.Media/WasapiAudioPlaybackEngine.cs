using System.Diagnostics;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Media;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MotionStudio.Media;

/// <summary>
/// WASAPI-backed audio playback engine synchronized with composition playback time.
/// Performs FFmpeg stream opening and WASAPI initialization asynchronously off the UI thread,
/// and resumes paused output instantaneously when play resumes at the same position.
/// Gracefully handles headless environments or systems without active audio devices.
/// </summary>
public sealed class WasapiAudioPlaybackEngine : IAudioPlaybackEngine
{
    private sealed record AudioTrackSource(
        Guid LayerId,
        string FilePath,
        TimeSpan StartTime,
        TimeSpan Duration,
        double Volume);

    private readonly object _sync = new();
    private readonly List<AudioTrackSource> _tracks = [];
    private readonly List<IDisposable> _activeStreams = [];
    private WasapiOut? _wasapiOut;
    private bool _isPlaying;
    private bool _isPaused;
    private double _pausedAtSeconds;
    private double _lastTimeSeconds;
    private long _operationVersion;
    private bool _disposed;

    public bool IsAvailable { get; private set; } = true;

    public void ConfigureComposition(Composition? composition, Project project)
    {
        lock (_sync)
        {
            _operationVersion++;
            StopInternalLocked();
            _tracks.Clear();

            if (composition is null)
            {
                return;
            }

            foreach (var layer in composition.Layers)
            {
                if (!layer.IsVisible ||
                    layer.LayerType is not (LayerType.Audio or LayerType.Video) ||
                    !layer.MediaAssetId.HasValue)
                {
                    continue;
                }

                var asset = project.FindMediaAsset(layer.MediaAssetId.Value);
                if (asset is null || asset.Status != MediaImportStatus.Ready || !File.Exists(asset.FilePath))
                {
                    continue;
                }

                if (layer.LayerType == LayerType.Video &&
                    (!asset.AudioChannels.HasValue || asset.AudioChannels.Value <= 0))
                {
                    continue;
                }

                _tracks.Add(new AudioTrackSource(
                    layer.LayerId,
                    asset.FilePath,
                    layer.StartTime,
                    layer.Duration,
                    Math.Clamp(layer.Opacity / 100.0, 0.0, 1.0)));
            }
        }
    }

    public void Play(double currentTimeSeconds)
    {
        long version;
        AudioTrackSource[] tracksSnapshot;
        double startSeconds;
        long requestTimestamp;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            startSeconds = Math.Max(0.0, currentTimeSeconds);
            _lastTimeSeconds = startSeconds;
            if (_tracks.Count == 0)
            {
                _isPlaying = true;
                _isPaused = false;
                return;
            }

            // Instant resume when unpausing at the same timestamp — zero FFmpeg/WASAPI reopen cost.
            if (_isPaused &&
                _wasapiOut is not null &&
                _wasapiOut.PlaybackState == PlaybackState.Paused &&
                Math.Abs(startSeconds - _pausedAtSeconds) < 0.08)
            {
                try
                {
                    _wasapiOut.Play();
                    _isPlaying = true;
                    _isPaused = false;
                    return;
                }
                catch
                {
                    CleanupOutputOnlyLocked();
                }
            }

            _isPlaying = true;
            _isPaused = false;
            version = ++_operationVersion;
            tracksSnapshot = [.. _tracks];
            requestTimestamp = Stopwatch.GetTimestamp();
        }

        // Open FFmpeg audio decoders and initialize WASAPI off the UI thread so playback never freezes.
        _ = Task.Run(() => RebuildAndStartDeviceBackground(version, tracksSnapshot, startSeconds, requestTimestamp));
    }

    public void Pause()
    {
        lock (_sync)
        {
            _operationVersion++;
            _isPlaying = false;
            _pausedAtSeconds = _lastTimeSeconds;
            if (_wasapiOut is not null)
            {
                try
                {
                    _wasapiOut.Pause();
                    _isPaused = true;
                }
                catch
                {
                    StopInternalLocked();
                }
            }
            else
            {
                _isPaused = false;
            }
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _operationVersion++;
            _lastTimeSeconds = 0.0;
            StopInternalLocked();
        }
    }

    public void Seek(double timeSeconds)
    {
        long version = 0;
        AudioTrackSource[]? tracksSnapshot = null;
        double targetSeconds;
        long requestTimestamp = 0;

        lock (_sync)
        {
            targetSeconds = Math.Max(0.0, timeSeconds);
            _lastTimeSeconds = targetSeconds;
            _isPaused = false;

            if (_isPlaying && _tracks.Count > 0 && !_disposed)
            {
                version = ++_operationVersion;
                tracksSnapshot = [.. _tracks];
                requestTimestamp = Stopwatch.GetTimestamp();
            }
            else if (_wasapiOut is not null)
            {
                // Seek while paused invalidates the paused stream position so next Play opens at the new time.
                CleanupOutputOnlyLocked();
            }
        }

        if (tracksSnapshot is not null)
        {
            _ = Task.Run(() => RebuildAndStartDeviceBackground(version, tracksSnapshot, targetSeconds, requestTimestamp));
        }
    }

    private void RebuildAndStartDeviceBackground(
        long version,
        AudioTrackSource[] tracks,
        double requestedStartSeconds,
        long requestTimestamp)
    {
        var newStreams = new List<IDisposable>();
        WasapiOut? newOutput = null;

        try
        {
            if (IsVersionStale(version))
            {
                return;
            }

            var mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2))
            {
                ReadFully = false
            };

            var addedAny = false;
            foreach (var track in tracks)
            {
                if (IsVersionStale(version))
                {
                    DisposeTemporary(newOutput, newStreams);
                    return;
                }

                // Compensate for stream-open latency so audio aligns tightly with the live playback clock.
                var elapsedOpenSeconds = Math.Max(0.0, (Stopwatch.GetTimestamp() - requestTimestamp) / (double)Stopwatch.Frequency);
                var effectiveStartSeconds = requestedStartSeconds + Math.Min(elapsedOpenSeconds, 0.25);

                var trackOffset = effectiveStartSeconds - track.StartTime.TotalSeconds;
                if (trackOffset >= track.Duration.TotalSeconds)
                {
                    continue;
                }

                var reader = CreateReader(track.FilePath);
                if (reader is null)
                {
                    continue;
                }

                newStreams.Add(reader);
                ISampleProvider provider = reader.ToSampleProvider();

                if (provider.WaveFormat.Channels == 1)
                {
                    provider = new MonoToStereoSampleProvider(provider);
                }

                if (provider.WaveFormat.SampleRate != 44100)
                {
                    provider = new WdlResamplingSampleProvider(provider, 44100);
                }

                var remainingSeconds = Math.Max(0.01, track.Duration.TotalSeconds - Math.Max(0.0, trackOffset));
                if (trackOffset > 0)
                {
                    reader.CurrentTime = TimeSpan.FromSeconds(Math.Min(trackOffset, reader.TotalTime.TotalSeconds));
                    provider = new OffsetSampleProvider(provider)
                    {
                        Take = TimeSpan.FromSeconds(remainingSeconds)
                    };
                }
                else if (trackOffset < 0)
                {
                    provider = new OffsetSampleProvider(provider)
                    {
                        DelayBy = TimeSpan.FromSeconds(-trackOffset),
                        Take = TimeSpan.FromSeconds(remainingSeconds)
                    };
                }
                else
                {
                    provider = new OffsetSampleProvider(provider)
                    {
                        Take = TimeSpan.FromSeconds(remainingSeconds)
                    };
                }

                if (track.Volume < 0.999)
                {
                    provider = new VolumeSampleProvider(provider) { Volume = (float)track.Volume };
                }

                mixer.AddMixerInput(provider);
                addedAny = true;
            }

            if (!addedAny || IsVersionStale(version))
            {
                DisposeTemporary(newOutput, newStreams);
                return;
            }

            newOutput = new WasapiOut(AudioClientShareMode.Shared, 60);
            newOutput.Init(mixer);

            lock (_sync)
            {
                if (_disposed || !_isPlaying || _operationVersion != version)
                {
                    DisposeTemporary(newOutput, newStreams);
                    return;
                }

                CleanupOutputOnlyLocked();
                _activeStreams.AddRange(newStreams);
                newStreams.Clear();
                _wasapiOut = newOutput;
                newOutput = null;
                _wasapiOut.Play();
                IsAvailable = true;
            }
        }
        catch
        {
            // No audio device or unsupported format in WASAPI — remain safe and silent
            DisposeTemporary(newOutput, newStreams);
            lock (_sync)
            {
                if (_operationVersion == version)
                {
                    IsAvailable = false;
                    CleanupOutputOnlyLocked();
                }
            }
        }
    }

    private bool IsVersionStale(long version)
    {
        lock (_sync)
        {
            return _disposed || !_isPlaying || _operationVersion != version;
        }
    }

    private static void DisposeTemporary(WasapiOut? output, List<IDisposable> streams)
    {
        if (output is not null)
        {
            try
            {
                output.Stop();
                output.Dispose();
            }
            catch { }
        }

        foreach (var stream in streams)
        {
            try
            {
                stream.Dispose();
            }
            catch { }
        }
        streams.Clear();
    }

    private static WaveStream? CreateReader(string filePath)
    {
        if (FFmpegNativeRuntime.IsAvailable)
        {
            var ffmpegReader = FFmpegAudioWaveStream.TryOpen(filePath);
            if (ffmpegReader is not null)
            {
                return ffmpegReader;
            }
        }

        try
        {
            if (string.Equals(Path.GetExtension(filePath), ".wav", StringComparison.OrdinalIgnoreCase))
            {
                return new WaveFileReader(filePath);
            }

            return new MediaFoundationReader(filePath);
        }
        catch
        {
            return null;
        }
    }

    private void StopInternalLocked()
    {
        _isPlaying = false;
        _isPaused = false;
        CleanupOutputOnlyLocked();
    }

    private void CleanupOutputOnlyLocked()
    {
        if (_wasapiOut is not null)
        {
            try
            {
                _wasapiOut.Stop();
                _wasapiOut.Dispose();
            }
            catch { }
            _wasapiOut = null;
        }

        foreach (var stream in _activeStreams)
        {
            try
            {
                stream.Dispose();
            }
            catch { }
        }
        _activeStreams.Clear();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _operationVersion++;
            StopInternalLocked();
        }
    }
}
