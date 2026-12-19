using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Media;
using MotionStudio.Media;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MotionStudio.Export;

/// <summary>
/// Offline deterministic audio mixer that renders a composition's active Audio and Video layers
/// into an uncompressed 16-bit PCM WAV file respecting StartTime, Duration, visibility (mute),
/// and static/animated layer volume envelopes without touching hardware audio devices.
/// </summary>
public static class OfflineAudioMixer
{
    private sealed class PreparedAudioTrack : IDisposable
    {
        public required Layer Layer { get; init; }
        public required WaveStream SourceStream { get; init; }
        public required ISampleProvider ResampledProvider { get; init; }
        public required long StartSampleFrame { get; init; }
        public required long EndSampleFrame { get; init; }

        public void Dispose()
        {
            try
            {
                SourceStream.Dispose();
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }

    public static bool HasAudibleLayers(Project project, Composition composition)
    {
        foreach (var layer in composition.Layers)
        {
            if (!layer.IsVisible ||
                layer.LayerType is not (LayerType.Audio or LayerType.Video) ||
                !layer.MediaAssetId.HasValue)
            {
                continue;
            }

            var asset = project.FindMediaAsset(layer.MediaAssetId.Value);
            if (asset is null || asset.Status == MediaImportStatus.Missing || !File.Exists(asset.FilePath))
            {
                continue;
            }

            if (layer.LayerType == LayerType.Video &&
                asset.AudioChannels.HasValue &&
                asset.AudioChannels.Value <= 0)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    public static Task<long> RenderCompositionWavAsync(
        Project project,
        Composition composition,
        string outputWavPath,
        int sampleRate,
        ExportAudioChannels audioChannels,
        Action<long, long>? onSampleProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputWavPath);

        return Task.Run(() => RenderCompositionWavSync(
            project,
            composition,
            outputWavPath,
            sampleRate,
            (int)audioChannels,
            onSampleProgress,
            cancellationToken), cancellationToken);
    }

    private static long RenderCompositionWavSync(
        Project project,
        Composition composition,
        string outputWavPath,
        int sampleRate,
        int targetChannels,
        Action<long, long>? onSampleProgress,
        CancellationToken cancellationToken)
    {
        var effectiveRate = sampleRate == 44100 ? 44100 : 48000;
        var channels = targetChannels == 1 ? 1 : 2;
        var totalSampleFrames = Math.Max(1L, (long)Math.Round(composition.Duration.TotalSeconds * effectiveRate));

        var outDir = Path.GetDirectoryName(outputWavPath);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var tracks = new List<PreparedAudioTrack>();
        try
        {
            foreach (var layer in composition.Layers)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!layer.IsVisible ||
                    layer.LayerType is not (LayerType.Audio or LayerType.Video) ||
                    !layer.MediaAssetId.HasValue)
                {
                    continue;
                }

                var asset = project.FindMediaAsset(layer.MediaAssetId.Value);
                if (asset is null || asset.Status == MediaImportStatus.Missing || !File.Exists(asset.FilePath))
                {
                    continue;
                }

                if (layer.LayerType == LayerType.Video &&
                    asset.AudioChannels.HasValue &&
                    asset.AudioChannels.Value <= 0)
                {
                    continue;
                }

                var startFrame = Math.Max(0L, (long)Math.Round(layer.StartTime.TotalSeconds * effectiveRate));
                var durationFrames = Math.Max(0L, (long)Math.Round(layer.Duration.TotalSeconds * effectiveRate));
                var endFrame = Math.Min(totalSampleFrames, startFrame + durationFrames);
                if (startFrame >= totalSampleFrames || endFrame <= startFrame)
                {
                    continue;
                }

                var reader = OpenAudioReader(asset.FilePath);
                if (reader is null)
                {
                    continue;
                }

                try
                {
                    ISampleProvider provider = reader.ToSampleProvider();

                    if (provider.WaveFormat.SampleRate != effectiveRate)
                    {
                        provider = new WdlResamplingSampleProvider(provider, effectiveRate);
                    }

                    if (provider.WaveFormat.Channels != channels)
                    {
                        if (provider.WaveFormat.Channels == 1 && channels == 2)
                        {
                            provider = new MonoToStereoSampleProvider(provider);
                        }
                        else if (provider.WaveFormat.Channels == 2 && channels == 1)
                        {
                            provider = new StereoToMonoSampleProvider(provider)
                            {
                                LeftVolume = 0.5f,
                                RightVolume = 0.5f
                            };
                        }
                        else
                        {
                            provider = new MultiplexingSampleProvider([provider], channels);
                        }
                    }

                    tracks.Add(new PreparedAudioTrack
                    {
                        Layer = layer,
                        SourceStream = reader,
                        ResampledProvider = provider,
                        StartSampleFrame = startFrame,
                        EndSampleFrame = endFrame
                    });
                }
                catch
                {
                    reader.Dispose();
                }
            }

            const int chunkFrames = 4096;
            var mixBuffer = new float[chunkFrames * channels];
            var trackScratch = new float[chunkFrames * channels];
            var pcm16Bytes = new byte[chunkFrames * channels * 2];
            var pcmWaveFormat = new WaveFormat(effectiveRate, 16, channels);

            using var fileStream = new FileStream(outputWavPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            using var writer = new WaveFileWriter(fileStream, pcmWaveFormat);

            long writtenFrames = 0;
            while (writtenFrames < totalSampleFrames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var framesThisBlock = (int)Math.Min(chunkFrames, totalSampleFrames - writtenFrames);
                var samplesThisBlock = framesThisBlock * channels;
                Array.Clear(mixBuffer, 0, samplesThisBlock);

                var blockStartFrame = writtenFrames;
                var blockEndFrame = writtenFrames + framesThisBlock;
                var midSeconds = (blockStartFrame + (framesThisBlock * 0.5)) / effectiveRate;

                foreach (var track in tracks)
                {
                    if (track.EndSampleFrame <= blockStartFrame || track.StartSampleFrame >= blockEndFrame)
                    {
                        continue;
                    }

                    var overlapStart = Math.Max(blockStartFrame, track.StartSampleFrame);
                    var overlapEnd = Math.Min(blockEndFrame, track.EndSampleFrame);
                    var overlapFrames = (int)(overlapEnd - overlapStart);
                    if (overlapFrames <= 0)
                    {
                        continue;
                    }

                    var opacityProp = track.Layer.GetAnimatedProperty(AnimatedPropertyType.Opacity);
                    var evalOpacity = AnimationEvaluator.EvaluateAtTime(
                        opacityProp,
                        midSeconds,
                        composition.FrameRate,
                        track.Layer.Opacity);
                    var gain = (float)Math.Clamp(evalOpacity / 100.0, 0.0, 1.0);

                    var neededSamples = overlapFrames * channels;
                    Array.Clear(trackScratch, 0, neededSamples);
                    var readSamples = track.ResampledProvider.Read(trackScratch, 0, neededSamples);

                    if (gain <= 0.0001f || readSamples <= 0)
                    {
                        continue;
                    }

                    var dstOffset = (int)(overlapStart - blockStartFrame) * channels;
                    var count = Math.Min(readSamples, samplesThisBlock - dstOffset);
                    for (var s = 0; s < count; s++)
                    {
                        mixBuffer[dstOffset + s] += trackScratch[s] * gain;
                    }
                }

                // Convert mixed float32 [-1..1] to little-endian signed 16-bit PCM
                for (var s = 0; s < samplesThisBlock; s++)
                {
                    var clamped = Math.Clamp(mixBuffer[s], -1.0f, 1.0f);
                    var pcm = (short)Math.Round(clamped * 32767.0f);
                    pcm16Bytes[s * 2] = (byte)(pcm & 0xFF);
                    pcm16Bytes[(s * 2) + 1] = (byte)((pcm >> 8) & 0xFF);
                }

                writer.Write(pcm16Bytes, 0, samplesThisBlock * 2);
                writtenFrames += framesThisBlock;
                onSampleProgress?.Invoke(writtenFrames, totalSampleFrames);
            }

            writer.Flush();
            return writtenFrames;
        }
        finally
        {
            foreach (var track in tracks)
            {
                track.Dispose();
            }
        }
    }

    private static WaveStream? OpenAudioReader(string filePath)
    {
        if (FFmpegNativeRuntime.EnsureInitialized())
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
}
