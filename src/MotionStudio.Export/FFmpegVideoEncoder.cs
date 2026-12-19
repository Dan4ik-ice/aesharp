using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using FFmpeg.AutoGen;
using MotionStudio.Core;
using MotionStudio.Media;
using NAudio.Wave;

namespace MotionStudio.Export;

public interface IFFmpegMp4EncodingSession : IDisposable
{
    string BackendDescription { get; }
    Task WriteVideoFrameAsync(GpuRenderedFrame frame, long frameIndex, CancellationToken cancellationToken);
    Task CompleteAsync(CancellationToken cancellationToken);
    void Abort();
    string GetDiagnosticsOutput();
}

/// <summary>
/// Tracks active child FFmpeg CLI processes so they are deterministically terminated
/// on job cancellation, engine disposal, or unexpected application shutdown.
/// </summary>
internal static class FFmpegProcessRegistry
{
    private static readonly ConcurrentDictionary<int, Process> ActiveProcesses = new();

    static FFmpegProcessRegistry()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllActiveProcesses();
    }

    public static void Register(Process process)
    {
        try
        {
            ActiveProcesses[process.Id] = process;
        }
        catch
        {
            // Process may have already exited
        }
    }

    public static void Unregister(int processId)
    {
        ActiveProcesses.TryRemove(processId, out _);
    }

    public static void TerminateSafely(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            var pid = process.Id;
            ActiveProcesses.TryRemove(pid, out _);
        }
        catch
        {
            // Ignore if process was never started
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(1500);
            }
        }
        catch
        {
            // Best-effort termination
        }
    }

    public static void KillAllActiveProcesses()
    {
        foreach (var kvp in ActiveProcesses.ToArray())
        {
            if (ActiveProcesses.TryRemove(kvp.Key, out var proc))
            {
                TerminateSafely(proc);
            }
        }
    }
}

/// <summary>
/// Factory and implementation for MP4 (H.264 / H.265 + AAC) encoding via FFmpeg.
/// Supports piping raw BGRA frames directly into an external FFmpeg CLI process (capturing stderr
/// and terminating cleanly on cancel/exit) AND in-process native FFmpeg.AutoGen encoding when
/// standalone ffmpeg.exe is not installed on the host machine.
/// </summary>
public static class FFmpegVideoEncoder
{
    public static IReadOnlyList<string> BuildCliArguments(
        ExportSettings settings,
        int width,
        int height,
        string? audioWavPath,
        string outputMp4Path)
    {
        var fpsText = settings.FrameRate.ToString("0.###", CultureInfo.InvariantCulture);
        var hasAudioInput = settings.EnableAudio &&
                            !string.IsNullOrWhiteSpace(audioWavPath) &&
                            File.Exists(audioWavPath);

        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "warning",
            "-f", "rawvideo",
            "-pix_fmt", "bgra",
            "-s", $"{width}x{height}",
            "-r", fpsText,
            "-i", "pipe:0"
        };

        if (hasAudioInput)
        {
            args.Add("-i");
            args.Add(audioWavPath!);
        }

        var codecName = settings.VideoCodec == ExportVideoCodec.H265 ? "libx265" : "libx264";
        args.Add("-c:v");
        args.Add(codecName);

        if (settings.RateControlMode == ExportRateControlMode.Crf)
        {
            args.Add("-crf");
            args.Add(Math.Clamp(settings.Crf, 0, 51).ToString(CultureInfo.InvariantCulture));
            args.Add("-preset");
            args.Add("fast");
        }
        else
        {
            var kbps = Math.Max(200, (int)Math.Round(settings.VideoBitrateMbps * 1000.0));
            args.Add("-b:v");
            args.Add($"{kbps}k");
            args.Add("-preset");
            args.Add("fast");
        }

        args.Add("-pix_fmt");
        args.Add("yuv420p");

        if (settings.VideoCodec == ExportVideoCodec.H265)
        {
            args.Add("-tag:v");
            args.Add("hvc1");
        }

        if (hasAudioInput)
        {
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add($"{settings.AudioBitrateKbps}k");
            args.Add("-ar");
            args.Add(settings.AudioSampleRate.ToString(CultureInfo.InvariantCulture));
            args.Add("-ac");
            args.Add(((int)settings.AudioChannels).ToString(CultureInfo.InvariantCulture));
            args.Add("-shortest");
        }
        else
        {
            args.Add("-an");
        }

        args.Add("-movflags");
        args.Add("+faststart");
        args.Add(outputMp4Path);

        return args;
    }

    public static IFFmpegMp4EncodingSession OpenMp4Session(
        ExportSettings settings,
        int width,
        int height,
        string? audioWavPath,
        string outputMp4Path,
        string? preferredFFmpegExecutablePath = null,
        IMediaDiagnosticsLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputMp4Path);

        var outDir = Path.GetDirectoryName(outputMp4Path);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var cliPath = !string.IsNullOrWhiteSpace(preferredFFmpegExecutablePath) && File.Exists(preferredFFmpegExecutablePath)
            ? preferredFFmpegExecutablePath
            : new FFmpegLocator().FFmpegPath;

        if (!string.IsNullOrWhiteSpace(cliPath) && File.Exists(cliPath))
        {
            return new FFmpegCliPipeSession(cliPath, settings, width, height, audioWavPath, outputMp4Path, logger);
        }

        return new FFmpegNativeMp4Session(settings, width, height, audioWavPath, outputMp4Path, logger);
    }
}

/// <summary>
/// Pipes raw BGRA frames directly into an external FFmpeg subprocess over stdin,
/// drains stderr asynchronously for diagnostics, and kills the subprocess on cancel/dispose.
/// </summary>
internal sealed class FFmpegCliPipeSession : IFFmpegMp4EncodingSession
{
    private const int MaxDiagnosticsChars = 32768;

    private readonly Process _process;
    private readonly int _processId;
    private readonly int _expectedWidth;
    private readonly int _expectedHeight;
    private readonly object _diagLock = new();
    private readonly StringBuilder _stderrLog = new();
    private readonly Task _stderrReaderTask;
    private readonly Task _stdoutReaderTask;
    private readonly IMediaDiagnosticsLogger? _logger;
    private bool _completed;
    private bool _aborted;
    private bool _disposed;

    public string BackendDescription => "FFmpeg CLI Subprocess Pipe";

    public FFmpegCliPipeSession(
        string ffmpegExePath,
        ExportSettings settings,
        int width,
        int height,
        string? audioWavPath,
        string outputMp4Path,
        IMediaDiagnosticsLogger? logger)
    {
        _expectedWidth = width;
        _expectedHeight = height;
        _logger = logger;

        var args = FFmpegVideoEncoder.BuildCliArguments(settings, width, height, audioWavPath, outputMp4Path);
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!_process.Start())
        {
            _process.Dispose();
            throw new InvalidOperationException($"Failed to launch FFmpeg process '{ffmpegExePath}'.");
        }

        _processId = _process.Id;
        FFmpegProcessRegistry.Register(_process);
        _logger?.LogInfo("ExportFFmpeg", $"Started FFmpeg subprocess (PID={_processId}): {string.Join(' ', args)}");

        _stderrReaderTask = Task.Run(() => DrainStreamAsync(_process.StandardError));
        _stdoutReaderTask = Task.Run(() => DrainStreamAsync(_process.StandardOutput));
    }

    public async Task WriteVideoFrameAsync(GpuRenderedFrame frame, long frameIndex, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        var requiredBytes = _expectedWidth * _expectedHeight * 4;
        if (frame.Width != _expectedWidth || frame.Height != _expectedHeight || frame.BgraPixels.Length < requiredBytes)
        {
            throw new InvalidOperationException(
                $"Rendered frame dimensions ({frame.Width}×{frame.Height}) do not match FFmpeg pipe ({_expectedWidth}×{_expectedHeight}).");
        }

        if (_process.HasExited)
        {
            var stderr = GetDiagnosticsOutput();
            throw new InvalidOperationException(
                $"FFmpeg exited prematurely (code {_process.ExitCode}). {(string.IsNullOrWhiteSpace(stderr) ? string.Empty : stderr)}".Trim());
        }

        using var reg = cancellationToken.Register(Abort);
        try
        {
            var stdin = _process.StandardInput.BaseStream;
            await stdin.WriteAsync(frame.BgraPixels.AsMemory(0, requiredBytes), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (_aborted || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex)
        {
            var stderr = GetDiagnosticsOutput();
            throw new InvalidOperationException(
                $"Failed writing video frame {frameIndex} to FFmpeg pipe: {ex.Message}. {stderr}".Trim(),
                ex);
        }
    }

    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _completed || _aborted)
        {
            return;
        }

        _completed = true;
        using var reg = cancellationToken.Register(Abort);

        try
        {
            await _process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            _process.StandardInput.Close();
        }
        catch
        {
            // FFmpeg may have already closed stdin if an error occurred
        }

        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(_stderrReaderTask, _stdoutReaderTask).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

        FFmpegProcessRegistry.Unregister(_processId);

        if (_process.ExitCode != 0)
        {
            var stderr = GetDiagnosticsOutput();
            throw new InvalidOperationException(
                $"FFmpeg encoding failed with exit code {_process.ExitCode}. {(string.IsNullOrWhiteSpace(stderr) ? string.Empty : stderr)}".Trim());
        }
    }

    public void Abort()
    {
        if (_aborted)
        {
            return;
        }

        _aborted = true;
        FFmpegProcessRegistry.TerminateSafely(_process);
    }

    public string GetDiagnosticsOutput()
    {
        lock (_diagLock)
        {
            return _stderrLog.ToString().Trim();
        }
    }

    private async Task DrainStreamAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                lock (_diagLock)
                {
                    if (_stderrLog.Length < MaxDiagnosticsChars)
                    {
                        _stderrLog.AppendLine(line);
                    }
                }
            }
        }
        catch
        {
            // Expected on process exit or abort
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FFmpegProcessRegistry.TerminateSafely(_process);
        try
        {
            _process.Dispose();
        }
        catch
        {
            // Ignore disposal error
        }
    }
}

/// <summary>
/// In-process native FFmpeg 7.1 MP4 (H.264 / H.265 + AAC) encoder using FFmpeg.AutoGen
/// with deterministic native memory and file-handle cleanup.
/// </summary>
internal sealed unsafe class FFmpegNativeMp4Session : IFFmpegMp4EncodingSession
{
    private readonly int _width;
    private readonly int _height;
    private readonly double _fps;
    private readonly StringBuilder _diagnostics = new();
    private readonly IMediaDiagnosticsLogger? _logger;

    private AVFormatContext* _fmtCtx;
    private AVCodecContext* _videoCodecCtx;
    private AVStream* _videoStream;
    private SwsContext* _swsCtx;
    private AVFrame* _videoFrame;
    private AVPacket* _packet;
    private bool _ioOpened;

    // Optional muxed AAC audio state
    private WaveFileReader? _audioWavReader;
    private AVCodecContext* _audioCodecCtx;
    private AVStream* _audioStream;
    private SwrContext* _swrCtx;
    private AVFrame* _audioFrame;
    private AVChannelLayout _audioChannelLayout;
    private bool _hasAudioChannelLayout;
    private byte[]? _pcmReadScratch;
    private long _audioSamplesSent;
    private int _audioSampleRate;
    private int _audioChannels;
    private int _audioFrameSize;

    private bool _headerWritten;
    private bool _completed;
    private bool _aborted;
    private bool _disposed;

    public string BackendDescription { get; }

    public FFmpegNativeMp4Session(
        ExportSettings settings,
        int width,
        int height,
        string? audioWavPath,
        string outputMp4Path,
        IMediaDiagnosticsLogger? logger)
    {
        _width = width;
        _height = height;
        _fps = Math.Clamp(settings.FrameRate, 1.0, 240.0);
        _logger = logger;

        if (!FFmpegNativeRuntime.EnsureInitialized(logger))
        {
            throw new InvalidOperationException(
                $"FFmpeg runtime is unavailable ({FFmpegNativeRuntime.InitializationError ?? "native libraries not found"}).");
        }

        try
        {
            AVFormatContext* fmtCtx = null;
            var allocErr = ffmpeg.avformat_alloc_output_context2(&fmtCtx, null, "mp4", outputMp4Path);
            if (allocErr < 0 || fmtCtx == null)
            {
                throw new InvalidOperationException(
                    $"Failed to create MP4 container context: {FFmpegNativeRuntime.GetErrorMessage(allocErr)}");
            }
            _fmtCtx = fmtCtx;

            var chosenVideoEncoder = OpenBestVideoEncoder(settings, width, height, _fps);
            BackendDescription = $"FFmpeg Native ({chosenVideoEncoder})";
            _diagnostics.AppendLine($"Opened native MP4 video encoder '{chosenVideoEncoder}' ({width}x{height} @ {_fps:0.###} fps).");

            if (settings.EnableAudio && !string.IsNullOrWhiteSpace(audioWavPath) && File.Exists(audioWavPath))
            {
                InitializeAudioStream(settings, audioWavPath);
            }

            if ((_fmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                var ioErr = ffmpeg.avio_open(&_fmtCtx->pb, outputMp4Path, ffmpeg.AVIO_FLAG_WRITE);
                if (ioErr < 0)
                {
                    throw new InvalidOperationException(
                        $"Failed to open output MP4 file '{outputMp4Path}': {FFmpegNativeRuntime.GetErrorMessage(ioErr)}");
                }
                _ioOpened = true;
            }

            AVDictionary* muxOpts = null;
            ffmpeg.av_dict_set(&muxOpts, "movflags", "faststart", 0);
            var hdrErr = ffmpeg.avformat_write_header(_fmtCtx, &muxOpts);
            if (muxOpts != null)
            {
                ffmpeg.av_dict_free(&muxOpts);
            }

            if (hdrErr < 0)
            {
                throw new InvalidOperationException(
                    $"Failed to write MP4 container header: {FFmpegNativeRuntime.GetErrorMessage(hdrErr)}");
            }
            _headerWritten = true;

            _swsCtx = ffmpeg.sws_getContext(
                width,
                height,
                AVPixelFormat.AV_PIX_FMT_BGRA,
                width,
                height,
                _videoCodecCtx->pix_fmt,
                ffmpeg.SWS_BILINEAR,
                null,
                null,
                null);

            if (_swsCtx == null)
            {
                throw new InvalidOperationException("Failed to initialize FFmpeg BGRA->YUV420P color converter.");
            }

            _videoFrame = ffmpeg.av_frame_alloc();
            _videoFrame->format = (int)_videoCodecCtx->pix_fmt;
            _videoFrame->width = width;
            _videoFrame->height = height;
            if (ffmpeg.av_frame_get_buffer(_videoFrame, 32) < 0)
            {
                throw new InvalidOperationException("Failed to allocate native YUV420P video frame buffer.");
            }

            _packet = ffmpeg.av_packet_alloc();
            _logger?.LogInfo("ExportFFmpeg", _diagnostics.ToString().Trim());
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private string OpenBestVideoEncoder(ExportSettings settings, int width, int height, double fps)
    {
        var candidateNames = settings.VideoCodec == ExportVideoCodec.H265
            ? new[] { "libx265", "hevc_mf", "libkvazaar" }
            : new[] { "libx264", "libopenh264", "h264_mf" };

        var fallbackIds = settings.VideoCodec == ExportVideoCodec.H265
            ? new[] { AVCodecID.AV_CODEC_ID_HEVC }
            : new[] { AVCodecID.AV_CODEC_ID_H264, AVCodecID.AV_CODEC_ID_MPEG4 };

        var candidates = new List<IntPtr>();
        foreach (var name in candidateNames)
        {
            var byName = ffmpeg.avcodec_find_encoder_by_name(name);
            if (byName != null && !candidates.Contains((IntPtr)byName))
            {
                candidates.Add((IntPtr)byName);
            }
        }

        foreach (var id in fallbackIds)
        {
            var byId = ffmpeg.avcodec_find_encoder(id);
            if (byId != null && !candidates.Contains((IntPtr)byId))
            {
                candidates.Add((IntPtr)byId);
            }
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                $"No FFmpeg video encoder found for {settings.VideoCodec} ({settings.VideoCodecEncoderName}).");
        }

        var fpsQ = ffmpeg.av_d2q(fps, 100000);
        if (fpsQ.num <= 0 || fpsQ.den <= 0)
        {
            fpsQ = new AVRational { num = (int)Math.Round(fps * 1000), den = 1000 };
        }

        string? lastOpenError = null;
        foreach (var ptr in candidates)
        {
            var codec = (AVCodec*)ptr;
            var ctx = ffmpeg.avcodec_alloc_context3(codec);
            if (ctx == null)
            {
                continue;
            }

            ctx->width = width;
            ctx->height = height;
            ctx->framerate = fpsQ;
            ctx->time_base = new AVRational { num = fpsQ.den, den = fpsQ.num };
            ctx->pix_fmt = PickVideoPixelFormat(codec);
            ctx->gop_size = Math.Max(4, (int)Math.Round(fps));
            ctx->max_b_frames = 0;

            if ((_fmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            {
                ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            }

            var encoderName = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)codec->name) ?? settings.VideoCodecEncoderName;
            if (ctx->priv_data != null)
            {
                ffmpeg.av_opt_set(ctx->priv_data, "preset", "fast", 0);
            }

            if (settings.RateControlMode == ExportRateControlMode.Crf)
            {
                var crfClamped = Math.Clamp(settings.Crf, 0, 51);
                var crfSet = ctx->priv_data != null
                    ? ffmpeg.av_opt_set(ctx->priv_data, "crf", crfClamped.ToString(CultureInfo.InvariantCulture), 0)
                    : -1;
                if (crfSet < 0)
                {
                    ctx->bit_rate = EstimateBitrateFromCrf(width, height, fps, crfClamped);
                }
            }
            else
            {
                ctx->bit_rate = Math.Max(200_000L, (long)Math.Round(settings.VideoBitrateMbps * 1_000_000.0));
            }

            var openRes = ffmpeg.avcodec_open2(ctx, codec, null);
            if (openRes >= 0)
            {
                var stream = ffmpeg.avformat_new_stream(_fmtCtx, null);
                if (stream == null)
                {
                    ffmpeg.avcodec_free_context(&ctx);
                    throw new InvalidOperationException("Failed to allocate MP4 video stream.");
                }

                stream->time_base = ctx->time_base;
                stream->avg_frame_rate = ctx->framerate;
                stream->r_frame_rate = ctx->framerate;
                if (codec->id == AVCodecID.AV_CODEC_ID_HEVC)
                {
                    // hvc1 tag for broad MP4 HEVC playback compatibility
                    stream->codecpar->codec_tag =
                        (uint)('h' | ('v' << 8) | ('c' << 16) | ('1' << 24));
                }

                ffmpeg.avcodec_parameters_from_context(stream->codecpar, ctx);
                _videoCodecCtx = ctx;
                _videoStream = stream;
                return encoderName;
            }

            lastOpenError = $"{encoderName}: {FFmpegNativeRuntime.GetErrorMessage(openRes)}";
            _diagnostics.AppendLine($"Encoder candidate failed ({lastOpenError}), trying fallback...");
            ffmpeg.avcodec_free_context(&ctx);
        }

        throw new InvalidOperationException($"Failed to open {settings.VideoCodec} video encoder ({lastOpenError ?? "unknown error"}).");
    }

    private void InitializeAudioStream(ExportSettings settings, string audioWavPath)
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name("aac");
        if (codec == null)
        {
            codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        }

        if (codec == null)
        {
            _diagnostics.AppendLine("Warning: AAC audio encoder unavailable in native FFmpeg build; exporting video track without audio.");
            return;
        }

        _audioWavReader = new WaveFileReader(audioWavPath);
        _audioSampleRate = _audioWavReader.WaveFormat.SampleRate;
        _audioChannels = _audioWavReader.WaveFormat.Channels;

        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        var sampleFmt = PickSupportedAudioSampleFormat(codec);

        AVChannelLayout chLayout = default;
        ffmpeg.av_channel_layout_default(&chLayout, _audioChannels);
        _audioChannelLayout = chLayout;
        _hasAudioChannelLayout = true;

        ctx->sample_fmt = sampleFmt;
        ctx->sample_rate = _audioSampleRate;
        ctx->bit_rate = Math.Clamp(settings.AudioBitrateKbps, 64, 512) * 1000L;
        ffmpeg.av_channel_layout_copy(&ctx->ch_layout, &chLayout);
        ctx->time_base = new AVRational { num = 1, den = _audioSampleRate };

        if ((_fmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
        {
            ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        }

        var openErr = ffmpeg.avcodec_open2(ctx, codec, null);
        if (openErr < 0)
        {
            ffmpeg.avcodec_free_context(&ctx);
            _audioWavReader.Dispose();
            _audioWavReader = null;
            throw new InvalidOperationException($"Failed to open AAC audio encoder: {FFmpegNativeRuntime.GetErrorMessage(openErr)}");
        }

        var stream = ffmpeg.avformat_new_stream(_fmtCtx, null);
        if (stream == null)
        {
            ffmpeg.avcodec_free_context(&ctx);
            throw new InvalidOperationException("Failed to allocate MP4 audio stream.");
        }

        stream->time_base = ctx->time_base;
        ffmpeg.avcodec_parameters_from_context(stream->codecpar, ctx);

        SwrContext* swr = null;
        if (ffmpeg.swr_alloc_set_opts2(
                &swr,
                &ctx->ch_layout,
                ctx->sample_fmt,
                _audioSampleRate,
                &chLayout,
                AVSampleFormat.AV_SAMPLE_FMT_S16,
                _audioSampleRate,
                0,
                null) < 0 || ffmpeg.swr_init(swr) < 0)
        {
            if (swr != null) ffmpeg.swr_free(&swr);
            ffmpeg.avcodec_free_context(&ctx);
            throw new InvalidOperationException("Failed to initialize S16->AAC audio resampler.");
        }

        _audioCodecCtx = ctx;
        _audioStream = stream;
        _swrCtx = swr;
        _audioFrameSize = ctx->frame_size > 0 ? ctx->frame_size : 1024;
        _pcmReadScratch = new byte[_audioFrameSize * _audioChannels * 2];

        _audioFrame = ffmpeg.av_frame_alloc();
        _audioFrame->nb_samples = _audioFrameSize;
        _audioFrame->format = (int)ctx->sample_fmt;
        ffmpeg.av_channel_layout_copy(&_audioFrame->ch_layout, &ctx->ch_layout);
        if (ffmpeg.av_frame_get_buffer(_audioFrame, 0) < 0)
        {
            throw new InvalidOperationException("Failed to allocate AAC audio frame buffer.");
        }

        _diagnostics.AppendLine($"Configured muxed AAC audio stream ({_audioSampleRate} Hz, {_audioChannels}ch, {settings.AudioBitrateKbps} kbps).");
    }

    public Task WriteVideoFrameAsync(GpuRenderedFrame frame, long frameIndex, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        var requiredBytes = _width * _height * 4;
        if (frame.Width != _width || frame.Height != _height || frame.BgraPixels.Length < requiredBytes)
        {
            throw new InvalidOperationException(
                $"Rendered frame size ({frame.Width}×{frame.Height}) does not match MP4 encoder ({_width}×{_height}).");
        }

        ffmpeg.av_frame_make_writable(_videoFrame);

        fixed (byte* bgraPtr = frame.BgraPixels)
        {
            var stride = frame.StrideBytes > 0 ? frame.StrideBytes : (_width * 4);
            byte*[] srcSlice = [bgraPtr, null, null, null];
            int[] srcStride = [stride, 0, 0, 0];

            ffmpeg.sws_scale(
                _swsCtx,
                srcSlice,
                srcStride,
                0,
                _height,
                _videoFrame->data,
                _videoFrame->linesize);
        }

        _videoFrame->pts = frameIndex;
        var sendErr = ffmpeg.avcodec_send_frame(_videoCodecCtx, _videoFrame);
        if (sendErr < 0)
        {
            throw new InvalidOperationException(
                $"FFmpeg video encode failed on frame {frameIndex}: {FFmpegNativeRuntime.GetErrorMessage(sendErr)}");
        }

        DrainPackets(_videoCodecCtx, _videoStream);

        // Interleave muxed audio packets up to the current video timestamp
        if (_audioWavReader is not null && _audioCodecCtx != null && _audioStream != null)
        {
            var targetAudioSamples = (long)Math.Round(((frameIndex + 1) / _fps) * _audioSampleRate);
            PumpAudioUpToSample(targetAudioSamples, flushRemaining: false, cancellationToken);
        }

        return Task.CompletedTask;
    }

    public Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _completed || _aborted)
        {
            return Task.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _completed = true;

        // Flush remaining audio samples & audio encoder
        if (_audioWavReader is not null && _audioCodecCtx != null && _audioStream != null)
        {
            PumpAudioUpToSample(long.MaxValue, flushRemaining: true, cancellationToken);
            ffmpeg.avcodec_send_frame(_audioCodecCtx, null);
            DrainPackets(_audioCodecCtx, _audioStream);
        }

        // Flush video encoder
        if (_videoCodecCtx != null && _videoStream != null)
        {
            ffmpeg.avcodec_send_frame(_videoCodecCtx, null);
            DrainPackets(_videoCodecCtx, _videoStream);
        }

        if (_headerWritten && _fmtCtx != null)
        {
            var trlErr = ffmpeg.av_write_trailer(_fmtCtx);
            if (trlErr < 0)
            {
                throw new InvalidOperationException(
                    $"Failed to finalize MP4 trailer: {FFmpegNativeRuntime.GetErrorMessage(trlErr)}");
            }
        }

        CloseIoHandles();
        return Task.CompletedTask;
    }

    private void PumpAudioUpToSample(long targetSamples, bool flushRemaining, CancellationToken cancellationToken)
    {
        if (_audioWavReader is null || _pcmReadScratch is null || _audioFrame == null || _swrCtx == null)
        {
            return;
        }

        var bytesPerSampleFrame = _audioChannels * 2;
        while (_audioSamplesSent < targetSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var bytesToRead = _audioFrameSize * bytesPerSampleFrame;
            var totalRead = 0;
            while (totalRead < bytesToRead)
            {
                var read = _audioWavReader.Read(_pcmReadScratch, totalRead, bytesToRead - totalRead);
                if (read <= 0)
                {
                    break;
                }
                totalRead += read;
            }

            var sampleFramesRead = totalRead / bytesPerSampleFrame;
            if (sampleFramesRead <= 0)
            {
                break;
            }

            if (!flushRemaining && sampleFramesRead < _audioFrameSize && _audioWavReader.Position < _audioWavReader.Length)
            {
                break;
            }

            ffmpeg.av_frame_make_writable(_audioFrame);
            _audioFrame->nb_samples = sampleFramesRead;

            fixed (byte* pcmPtr = _pcmReadScratch)
            {
                byte* inPtr = pcmPtr;
                ffmpeg.swr_convert(_swrCtx, _audioFrame->extended_data, sampleFramesRead, &inPtr, sampleFramesRead);
            }

            _audioFrame->pts = _audioSamplesSent;
            _audioSamplesSent += sampleFramesRead;

            if (ffmpeg.avcodec_send_frame(_audioCodecCtx, _audioFrame) >= 0)
            {
                DrainPackets(_audioCodecCtx, _audioStream);
            }

            if (sampleFramesRead < _audioFrameSize)
            {
                break;
            }
        }
    }

    private void DrainPackets(AVCodecContext* codecCtx, AVStream* stream)
    {
        while (ffmpeg.avcodec_receive_packet(codecCtx, _packet) >= 0)
        {
            ffmpeg.av_packet_rescale_ts(_packet, codecCtx->time_base, stream->time_base);
            _packet->stream_index = stream->index;
            if (_packet->duration <= 0 && codecCtx == _videoCodecCtx)
            {
                _packet->duration = ffmpeg.av_rescale_q(1, codecCtx->time_base, stream->time_base);
            }

            var writeErr = ffmpeg.av_interleaved_write_frame(_fmtCtx, _packet);
            ffmpeg.av_packet_unref(_packet);
            if (writeErr < 0)
            {
                throw new InvalidOperationException(
                    $"Failed writing encoded packet to MP4 stream: {FFmpegNativeRuntime.GetErrorMessage(writeErr)}");
            }
        }
    }

    public void Abort()
    {
        _aborted = true;
    }

    public string GetDiagnosticsOutput() => _diagnostics.ToString().Trim();

    private static AVPixelFormat PickVideoPixelFormat(AVCodec* codec)
    {
        void* configs = null;
        int count = 0;
        if (ffmpeg.avcodec_get_supported_config(null, codec, AVCodecConfig.AV_CODEC_CONFIG_PIX_FORMAT, 0, &configs, &count) >= 0 &&
            configs != null)
        {
            var fmts = (AVPixelFormat*)configs;
            for (var i = 0; fmts[i] != AVPixelFormat.AV_PIX_FMT_NONE; i++)
            {
                if (fmts[i] == AVPixelFormat.AV_PIX_FMT_YUV420P)
                {
                    return AVPixelFormat.AV_PIX_FMT_YUV420P;
                }
            }

            if (fmts[0] != AVPixelFormat.AV_PIX_FMT_NONE)
            {
                return fmts[0];
            }
        }

        return AVPixelFormat.AV_PIX_FMT_YUV420P;
    }

    private static AVSampleFormat PickSupportedAudioSampleFormat(AVCodec* codec)
    {
        void* configs = null;
        int count = 0;
        if (ffmpeg.avcodec_get_supported_config(null, codec, AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_FORMAT, 0, &configs, &count) >= 0 &&
            configs != null)
        {
            var fmts = (AVSampleFormat*)configs;
            if (fmts[0] != AVSampleFormat.AV_SAMPLE_FMT_NONE)
            {
                return fmts[0];
            }
        }

        return AVSampleFormat.AV_SAMPLE_FMT_FLTP;
    }

    private static long EstimateBitrateFromCrf(int width, int height, double fps, int crf)
    {
        // Baseline 1080p30 @ CRF 20 ~= 8 Mbps, scaled by pixel rate and exponential CRF factor
        var pixelRateRatio = (width * (double)height * fps) / (1920.0 * 1080.0 * 30.0);
        var crfScale = Math.Pow(2.0, (20.0 - crf) / 6.0);
        var bitsPerSec = 8_000_000.0 * Math.Max(0.1, pixelRateRatio) * crfScale;
        return Math.Clamp((long)Math.Round(bitsPerSec), 250_000L, 120_000_000L);
    }

    private void CloseIoHandles()
    {
        if (_audioWavReader is not null)
        {
            try
            {
                _audioWavReader.Dispose();
            }
            catch { }
            _audioWavReader = null;
        }

        if (_fmtCtx != null && _ioOpened && _fmtCtx->pb != null)
        {
            ffmpeg.avio_closep(&_fmtCtx->pb);
            _ioOpened = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseIoHandles();

        if (_packet != null)
        {
            fixed (AVPacket** p = &_packet)
            {
                ffmpeg.av_packet_free(p);
            }
        }

        if (_videoFrame != null)
        {
            fixed (AVFrame** f = &_videoFrame)
            {
                ffmpeg.av_frame_free(f);
            }
        }

        if (_audioFrame != null)
        {
            fixed (AVFrame** af = &_audioFrame)
            {
                ffmpeg.av_frame_free(af);
            }
        }

        if (_swsCtx != null)
        {
            ffmpeg.sws_freeContext(_swsCtx);
            _swsCtx = null;
        }

        if (_swrCtx != null)
        {
            fixed (SwrContext** s = &_swrCtx)
            {
                ffmpeg.swr_free(s);
            }
        }

        if (_hasAudioChannelLayout)
        {
            fixed (AVChannelLayout* cl = &_audioChannelLayout)
            {
                ffmpeg.av_channel_layout_uninit(cl);
            }
            _hasAudioChannelLayout = false;
        }

        if (_audioCodecCtx != null)
        {
            fixed (AVCodecContext** ac = &_audioCodecCtx)
            {
                ffmpeg.avcodec_free_context(ac);
            }
        }

        if (_videoCodecCtx != null)
        {
            fixed (AVCodecContext** vc = &_videoCodecCtx)
            {
                ffmpeg.avcodec_free_context(vc);
            }
        }

        if (_fmtCtx != null)
        {
            ffmpeg.avformat_free_context(_fmtCtx);
            _fmtCtx = null;
        }
    }
}
