using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using MotionStudio.Core;
using MotionStudio.Domain.Media;
using NAudio.Wave;
using SkiaSharp;

namespace MotionStudio.Media;

/// <summary>
/// Manages one-time native FFmpeg library discovery, Windows SetThreadName (0x406D1388) VEH protection,
/// and initialization for Windows x64.
/// </summary>
public static unsafe class FFmpegNativeRuntime
{
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteRead = 0x20;

    // Pure native x64 leaf function (Windows x64 ABI: rcx = PEXCEPTION_POINTERS) that returns
    // EXCEPTION_CONTINUE_EXECUTION (-1) for 0x406D1388 (MS_VC_EXCEPTION / SetThreadName) and
    // EXCEPTION_CONTINUE_SEARCH (0) for everything else.
    // Using a pure unmanaged stub avoids CoreCLR's [UnmanagedCallersOnly] Reverse-P/Invoke check
    // which otherwise throws fatal ExecutionEngineException when Windows dispatches a managed
    // NullReferenceException/SEH exception in Cooperative GC mode.
    private static readonly byte[] PureNativeX64SetThreadNameVehStub =
    [
        0x48, 0x85, 0xC9,                         // test rcx, rcx
        0x74, 0x16,                               // jz   continue_search (+22 -> 0x1B)
        0x48, 0x8B, 0x11,                         // mov  rdx, [rcx]
        0x48, 0x85, 0xD2,                         // test rdx, rdx
        0x74, 0x0E,                               // jz   continue_search (+14 -> 0x1B)
        0x81, 0x3A, 0x88, 0x13, 0x6D, 0x40,       // cmp  dword ptr [rdx], 0x406D1388
        0x75, 0x06,                               // jne  continue_search (+6  -> 0x1B)
        0xB8, 0xFF, 0xFF, 0xFF, 0xFF,             // mov  eax, -1 (EXCEPTION_CONTINUE_EXECUTION)
        0xC3,                                     // ret
        0x31, 0xC0,                               // xor  eax, eax (EXCEPTION_CONTINUE_SEARCH)
        0xC3                                      // ret
    ];

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(IntPtr lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushInstructionCache(IntPtr hProcess, IntPtr lpBaseAddress, nuint dwSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr AddVectoredExceptionHandler(uint first, IntPtr handler);

    private static readonly object InitLock = new();
    private static bool _initialized;
    private static bool _isAvailable;
    private static IntPtr _vehCodeBuffer;
    private static IntPtr _vehHandle;
    private static string? _initializationError;

    private static readonly string[] DependencyOrderDlls =
    [
        "avutil-59.dll",
        "swresample-5.dll",
        "swscale-8.dll",
        "postproc-58.dll",
        "avcodec-61.dll",
        "avformat-61.dll",
        "avfilter-10.dll",
        "avdevice-61.dll"
    ];

    private static void RegisterPureNativeThreadNameVeh(IMediaDiagnosticsLogger log)
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            _vehHandle != IntPtr.Zero)
        {
            return;
        }

        var codeSize = (nuint)PureNativeX64SetThreadNameVehStub.Length;
        var mem = VirtualAlloc(IntPtr.Zero, codeSize, MemCommit | MemReserve, PageReadWrite);
        if (mem == IntPtr.Zero)
        {
            log.LogWarning("FFmpegRuntime", "VirtualAlloc failed when allocating native 0x406D1388 VEH stub.");
            return;
        }

        Marshal.Copy(PureNativeX64SetThreadNameVehStub, 0, mem, PureNativeX64SetThreadNameVehStub.Length);
        if (!VirtualProtect(mem, codeSize, PageExecuteRead, out _))
        {
            log.LogWarning("FFmpegRuntime", "VirtualProtect(PAGE_EXECUTE_READ) failed for native 0x406D1388 VEH stub.");
            return;
        }

        FlushInstructionCache(GetCurrentProcess(), mem, codeSize);
        _vehCodeBuffer = mem;
        _vehHandle = AddVectoredExceptionHandler(1, mem);
        log.LogInfo("FFmpegRuntime", $"Registered pure-native x64 VEH guard for 0x406D1388 (handle=0x{_vehHandle:X}).");
    }

    public static bool IsAvailable
    {
        get
        {
            EnsureInitialized();
            return _isAvailable;
        }
    }

    public static string? InitializationError
    {
        get
        {
            EnsureInitialized();
            return _initializationError;
        }
    }

    public static bool EnsureInitialized(IMediaDiagnosticsLogger? logger = null)
    {
        var log = logger ?? MediaDiagnosticsLogger.Shared;

        lock (InitLock)
        {
            if (_initialized)
            {
                return _isAvailable;
            }

            _initialized = true;

            try
            {
                RegisterPureNativeThreadNameVeh(log);

                var nativeDir = ResolveNativeLibraryDirectory();
                if (nativeDir is not null)
                {
                    ffmpeg.RootPath = nativeDir;
                    log.LogInfo("FFmpegRuntime", $"Loading native FFmpeg libraries from '{nativeDir}'.");

                    foreach (var dll in DependencyOrderDlls)
                    {
                        var fullPath = Path.Combine(nativeDir, dll);
                        if (File.Exists(fullPath))
                        {
                            if (!NativeLibrary.TryLoad(fullPath, out _))
                            {
                                log.LogWarning("FFmpegRuntime", $"Failed to preload '{fullPath}'.");
                            }
                        }
                    }
                }
                else
                {
                    log.LogWarning("FFmpegRuntime", "No dedicated FFmpeg runtime directory found; attempting default OS search path.");
                }

                ffmpeg.av_log_set_level(ffmpeg.AV_LOG_QUIET);
                var version = ffmpeg.avcodec_version();
                _isAvailable = version > 0;
                log.LogInfo("FFmpegRuntime", $"FFmpeg native runtime initialized successfully (avcodec_version={version}).");
            }
            catch (Exception ex)
            {
                _isAvailable = false;
                _initializationError = ex.Message;
                log.LogError("FFmpegRuntime", "Failed to initialize native FFmpeg runtime.", ex);
            }

            return _isAvailable;
        }
    }

    private static string? ResolveNativeLibraryDirectory()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"),
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "ffmpeg")
        };

        var envPath = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            candidates.Insert(0, File.Exists(envPath) ? (Path.GetDirectoryName(envPath) ?? envPath) : envPath);
        }

        candidates.Add(@"C:\ffmpeg\bin");

        foreach (var dir in candidates)
        {
            try
            {
                if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "avcodec-61.dll")))
                {
                    return dir;
                }
            }
            catch
            {
                // Ignore inaccessible candidate paths
            }
        }

        return null;
    }

    public static string GetErrorMessage(int error)
    {
        const int bufferSize = 1024;
        var buffer = stackalloc byte[bufferSize];
        buffer[0] = 0;
        buffer[bufferSize - 1] = 0;
        ffmpeg.av_strerror(error, buffer, (ulong)(bufferSize - 1));
        return Marshal.PtrToStringUTF8((IntPtr)buffer) ?? $"FFmpeg error {error}";
    }
}

/// <summary>
/// In-process FFmpeg probing, thumbnail/frame decoding, and audio peak extraction with deterministic native disposal.
/// </summary>
public static unsafe class FFmpegMediaBackend
{
    public static MediaProbeResult Probe(string filePath, MediaType expectedType, IMediaDiagnosticsLogger? logger = null)
    {
        var log = logger ?? MediaDiagnosticsLogger.Shared;

        if (!FFmpegNativeRuntime.EnsureInitialized(log))
        {
            var msg = $"Native FFmpeg runtime is unavailable ({FFmpegNativeRuntime.InitializationError ?? "not loaded"}).";
            log.LogError("MediaProbe", $"Cannot probe '{filePath}': {msg}");
            return MediaProbeResult.Fail(expectedType, msg);
        }

        AVFormatContext* fmtCtx = null;
        try
        {
            var openErr = ffmpeg.avformat_open_input(&fmtCtx, filePath, null, null);
            if (openErr < 0 || fmtCtx == null)
            {
                var errMsg = $"Corrupted or unreadable media file: {FFmpegNativeRuntime.GetErrorMessage(openErr)}";
                log.LogWarning("MediaProbe", $"avformat_open_input failed for '{filePath}': {errMsg}");
                return MediaProbeResult.Fail(expectedType, errMsg);
            }

            var infoErr = ffmpeg.avformat_find_stream_info(fmtCtx, null);
            if (infoErr < 0)
            {
                var errMsg = $"Could not read media stream headers: {FFmpegNativeRuntime.GetErrorMessage(infoErr)}";
                log.LogWarning("MediaProbe", $"avformat_find_stream_info failed for '{filePath}': {errMsg}");
                return MediaProbeResult.Fail(expectedType, errMsg);
            }

            int videoStreamIdx = -1;
            int audioStreamIdx = -1;

            for (var i = 0; i < (int)fmtCtx->nb_streams; i++)
            {
                var st = fmtCtx->streams[i];
                if (st == null || st->codecpar == null)
                {
                    continue;
                }

                if (st->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && videoStreamIdx < 0)
                {
                    videoStreamIdx = i;
                }
                else if (st->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && audioStreamIdx < 0)
                {
                    audioStreamIdx = i;
                }
            }

            int? width = null;
            int? height = null;
            double? frameRate = null;
            string? videoCodec = null;
            int? sampleRate = null;
            int? channels = null;
            string? audioCodec = null;
            double? durationSeconds = null;

            if (videoStreamIdx >= 0)
            {
                var vStream = fmtCtx->streams[videoStreamIdx];
                var vPar = vStream->codecpar;
                videoCodec = ffmpeg.avcodec_get_name(vPar->codec_id);

                var decoder = ffmpeg.avcodec_find_decoder(vPar->codec_id);
                if (expectedType is MediaType.Video or MediaType.Image)
                {
                    if (decoder == null)
                    {
                        var msg = $"Unsupported video codec '{videoCodec ?? vPar->codec_id.ToString()}'.";
                        log.LogWarning("MediaProbe", $"'{filePath}': {msg}");
                        return MediaProbeResult.Fail(expectedType, msg);
                    }

                    if (!CanOpenDecoder(decoder, vPar, out var openCodecError))
                    {
                        var msg = $"Invalid video codec stream: {openCodecError}";
                        log.LogWarning("MediaProbe", $"'{filePath}': {msg}");
                        return MediaProbeResult.Fail(expectedType, msg);
                    }
                }

                if (vPar->width > 0 && vPar->height > 0)
                {
                    width = vPar->width;
                    height = vPar->height;
                }

                var fps = TryGetRational(vStream->avg_frame_rate)
                          ?? TryGetRational(vStream->r_frame_rate)
                          ?? TryGetRational(ffmpeg.av_guess_frame_rate(fmtCtx, vStream, null));

                if (fps.HasValue && fps.Value is >= 0.5 and <= 240.0)
                {
                    frameRate = Math.Round(fps.Value, 3);
                }

                durationSeconds = TryExtractStreamDurationSeconds(vStream);
            }

            if (audioStreamIdx >= 0)
            {
                var aStream = fmtCtx->streams[audioStreamIdx];
                var aPar = aStream->codecpar;
                audioCodec = ffmpeg.avcodec_get_name(aPar->codec_id);

                var decoder = ffmpeg.avcodec_find_decoder(aPar->codec_id);
                if (expectedType == MediaType.Audio)
                {
                    if (decoder == null)
                    {
                        var msg = $"Unsupported audio codec '{audioCodec ?? aPar->codec_id.ToString()}'.";
                        log.LogWarning("MediaProbe", $"'{filePath}': {msg}");
                        return MediaProbeResult.Fail(MediaType.Audio, msg);
                    }

                    if (!CanOpenDecoder(decoder, aPar, out var openCodecError))
                    {
                        var msg = $"Invalid audio codec stream: {openCodecError}";
                        log.LogWarning("MediaProbe", $"'{filePath}': {msg}");
                        return MediaProbeResult.Fail(MediaType.Audio, msg);
                    }
                }

                if (aPar->sample_rate > 0)
                {
                    sampleRate = aPar->sample_rate;
                }

                if (aPar->ch_layout.nb_channels > 0)
                {
                    channels = aPar->ch_layout.nb_channels;
                }

                durationSeconds ??= TryExtractStreamDurationSeconds(aStream);
            }

            if (!durationSeconds.HasValue && fmtCtx->duration > 0 && fmtCtx->duration != ffmpeg.AV_NOPTS_VALUE)
            {
                var fmtDur = fmtCtx->duration / (double)ffmpeg.AV_TIME_BASE;
                if (fmtDur > 0 && double.IsFinite(fmtDur))
                {
                    durationSeconds = fmtDur;
                }
            }

            if (!durationSeconds.HasValue && expectedType != MediaType.Image)
            {
                var primaryIdx = expectedType == MediaType.Video ? videoStreamIdx : audioStreamIdx;
                if (primaryIdx >= 0)
                {
                    durationSeconds = EstimateDurationFromPackets(fmtCtx, primaryIdx);
                }
            }

            if (expectedType == MediaType.Video)
            {
                if (videoStreamIdx < 0 || !width.HasValue || !height.HasValue || width <= 0 || height <= 0)
                {
                    log.LogWarning("MediaProbe", $"'{filePath}': No valid video stream found.");
                    return MediaProbeResult.Fail(MediaType.Video, "No valid video stream found in file.");
                }
            }
            else if (expectedType == MediaType.Audio)
            {
                if (audioStreamIdx < 0 || !sampleRate.HasValue || sampleRate <= 0 || !channels.HasValue || channels <= 0)
                {
                    log.LogWarning("MediaProbe", $"'{filePath}': No valid audio stream found.");
                    return MediaProbeResult.Fail(MediaType.Audio, "No valid audio stream found in file.");
                }
            }
            else if (expectedType == MediaType.Image)
            {
                if (videoStreamIdx < 0 || !width.HasValue || !height.HasValue || width <= 0 || height <= 0)
                {
                    log.LogWarning("MediaProbe", $"'{filePath}': No valid image stream found.");
                    return MediaProbeResult.Fail(MediaType.Image, "No valid image stream found in file.");
                }
            }

            TimeSpan? finalDuration = expectedType == MediaType.Image || !durationSeconds.HasValue || durationSeconds.Value <= 0
                ? null
                : TimeSpan.FromSeconds(durationSeconds.Value);

            log.LogInfo(
                "MediaProbe",
                $"Probed '{Path.GetFileName(filePath)}' ({expectedType}): size={width}x{height}, fps={frameRate}, dur={finalDuration?.TotalSeconds:0.###}s, vcodec={videoCodec}, acodec={audioCodec}, sr={sampleRate}, ch={channels}");

            return new MediaProbeResult(
                IsSuccess: true,
                MediaType: expectedType,
                Width: width,
                Height: height,
                FrameRate: expectedType == MediaType.Image ? null : frameRate,
                Duration: finalDuration,
                AudioSampleRate: sampleRate,
                AudioChannels: channels,
                ErrorMessage: null,
                VideoCodec: expectedType == MediaType.Image ? null : videoCodec,
                AudioCodec: audioCodec);
        }
        catch (Exception ex)
        {
            log.LogError("MediaProbe", $"Unexpected exception while probing '{filePath}'.", ex);
            return MediaProbeResult.Fail(expectedType, $"Failed to inspect media metadata: {ex.Message}");
        }
        finally
        {
            if (fmtCtx != null)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
            }
        }
    }

    public static DecodedFrameData? DecodeSingleFrame(
        string filePath,
        double seekSeconds,
        int maxWidth,
        int maxHeight,
        IMediaDiagnosticsLogger? logger = null)
    {
        var log = logger ?? MediaDiagnosticsLogger.Shared;
        if (!FFmpegNativeRuntime.EnsureInitialized(log))
        {
            return null;
        }

        try
        {
            using var session = NativeVideoDecoderSession.TryOpen(filePath, log, enableMultithreading: false);
            return session?.DecodeFrameAtTime(seekSeconds, maxWidth, maxHeight);
        }
        catch (Exception ex)
        {
            log.LogError("FrameDecoder", $"DecodeSingleFrame failed for '{filePath}' @ {seekSeconds:0.###}s.", ex);
            return null;
        }
    }

    public static bool RenderThumbnailPng(
        string filePath,
        double seekSeconds,
        int thumbWidth,
        int thumbHeight,
        string outputPath,
        IMediaDiagnosticsLogger? logger = null)
    {
        var log = logger ?? MediaDiagnosticsLogger.Shared;
        try
        {
            var frame = DecodeSingleFrame(filePath, seekSeconds, thumbWidth, thumbHeight, log);
            if (frame is null || frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length < frame.Width * frame.Height * 4)
            {
                log.LogWarning("Thumbnail", $"Could not decode thumbnail frame for '{filePath}'.");
                return false;
            }

            var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bmp = new SKBitmap(info);
            var pixelsPtr = bmp.GetPixels();
            if (pixelsPtr == IntPtr.Zero)
            {
                return false;
            }

            Marshal.Copy(frame.BgraPixels, 0, pixelsPtr, frame.Width * frame.Height * 4);

            using var image = SKImage.FromBitmap(bmp);
            using var encoded = image?.Encode(SKEncodedImageFormat.Png, 90);
            if (encoded is null)
            {
                return false;
            }

            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            encoded.SaveTo(fs);
            log.LogInfo("Thumbnail", $"Generated thumbnail '{outputPath}' ({frame.Width}x{frame.Height}) for '{Path.GetFileName(filePath)}'.");
            return true;
        }
        catch (Exception ex)
        {
            log.LogError("Thumbnail", $"RenderThumbnailPng failed for '{filePath}'.", ex);
            return false;
        }
    }

    public static float[]? ExtractAudioPeaks(string filePath, int bucketCount = 128, IMediaDiagnosticsLogger? logger = null)
    {
        var log = logger ?? MediaDiagnosticsLogger.Shared;
        if (!FFmpegNativeRuntime.EnsureInitialized(log) || bucketCount <= 0)
        {
            return null;
        }

        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;
        SwrContext* swrCtx = null;
        AVPacket* pkt = null;
        AVFrame* frame = null;
        AVChannelLayout outLayout = default;
        AVChannelLayout fallbackInLayout = default;
        bool hasOutLayout = false;
        bool hasFallbackInLayout = false;

        try
        {
            if (ffmpeg.avformat_open_input(&fmtCtx, filePath, null, null) < 0 || fmtCtx == null)
            {
                return null;
            }

            if (ffmpeg.avformat_find_stream_info(fmtCtx, null) < 0)
            {
                return null;
            }

            int audioStreamIdx = ffmpeg.av_find_best_stream(fmtCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (audioStreamIdx < 0)
            {
                return null;
            }

            var stream = fmtCtx->streams[audioStreamIdx];
            var decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (decoder == null)
            {
                return null;
            }

            codecCtx = ffmpeg.avcodec_alloc_context3(decoder);
            if (codecCtx == null)
            {
                return null;
            }

            if (ffmpeg.avcodec_parameters_to_context(codecCtx, stream->codecpar) < 0)
            {
                return null;
            }

            codecCtx->thread_count = 1;

            if (ffmpeg.avcodec_open2(codecCtx, decoder, null) < 0)
            {
                return null;
            }

            const int targetSampleRate = 4000;
            ffmpeg.av_channel_layout_default(&outLayout, 1);
            hasOutLayout = true;

            AVChannelLayout* inLayoutPtr = &codecCtx->ch_layout;
            if (inLayoutPtr->nb_channels <= 0 || inLayoutPtr->order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
            {
                var ch = Math.Max(1, stream->codecpar->ch_layout.nb_channels);
                ffmpeg.av_channel_layout_default(&fallbackInLayout, ch);
                hasFallbackInLayout = true;
                inLayoutPtr = &fallbackInLayout;
            }

            if (ffmpeg.swr_alloc_set_opts2(
                    &swrCtx,
                    &outLayout,
                    AVSampleFormat.AV_SAMPLE_FMT_FLT,
                    targetSampleRate,
                    inLayoutPtr,
                    codecCtx->sample_fmt,
                    Math.Max(8000, codecCtx->sample_rate),
                    0,
                    null) < 0 || swrCtx == null)
            {
                return null;
            }

            if (ffmpeg.swr_init(swrCtx) < 0)
            {
                return null;
            }

            pkt = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (pkt == null || frame == null)
            {
                return null;
            }

            // Bounded adaptive peak accumulator (< 256 KB regardless of media length)
            var blockPeaks = new List<float>(8192);
            var tempFloatBuffer = new float[8192];
            int blockStride = 1;
            float currentBlockMax = 0f;
            int currentBlockCount = 0;

            while (ffmpeg.av_read_frame(fmtCtx, pkt) >= 0)
            {
                if (pkt->stream_index == audioStreamIdx)
                {
                    if (ffmpeg.avcodec_send_packet(codecCtx, pkt) >= 0)
                    {
                        DrainResampledPeaks(
                            codecCtx,
                            swrCtx,
                            frame,
                            ref tempFloatBuffer,
                            blockPeaks,
                            ref blockStride,
                            ref currentBlockMax,
                            ref currentBlockCount);
                    }
                }
                ffmpeg.av_packet_unref(pkt);
            }

            ffmpeg.avcodec_send_packet(codecCtx, null);
            DrainResampledPeaks(
                codecCtx,
                swrCtx,
                frame,
                ref tempFloatBuffer,
                blockPeaks,
                ref blockStride,
                ref currentBlockMax,
                ref currentBlockCount);

            if (currentBlockCount > 0)
            {
                blockPeaks.Add(currentBlockMax);
            }

            if (blockPeaks.Count == 0)
            {
                return null;
            }

            var peaks = new float[bucketCount];
            var step = Math.Max(1.0, (double)blockPeaks.Count / bucketCount);
            float globalMax = 0f;

            for (var b = 0; b < bucketCount; b++)
            {
                var start = (int)(b * step);
                var end = Math.Min(blockPeaks.Count, Math.Max(start + 1, (int)((b + 1) * step)));
                float max = 0f;
                for (var i = start; i < end && i < blockPeaks.Count; i++)
                {
                    var abs = Math.Abs(blockPeaks[i]);
                    if (abs > max)
                    {
                        max = abs;
                    }
                }
                peaks[b] = max;
                if (max > globalMax)
                {
                    globalMax = max;
                }
            }

            var scale = globalMax > 1.0f ? (1.0f / globalMax) : 1.0f;
            for (var b = 0; b < bucketCount; b++)
            {
                peaks[b] = Math.Clamp(peaks[b] * scale, 0f, 1f);
            }

            return peaks;
        }
        catch (Exception ex)
        {
            log.LogError("Waveform", $"ExtractAudioPeaks failed for '{filePath}'.", ex);
            return null;
        }
        finally
        {
            if (frame != null)
            {
                ffmpeg.av_frame_free(&frame);
            }
            if (pkt != null)
            {
                ffmpeg.av_packet_free(&pkt);
            }
            if (swrCtx != null)
            {
                ffmpeg.swr_free(&swrCtx);
            }
            if (hasOutLayout)
            {
                ffmpeg.av_channel_layout_uninit(&outLayout);
            }
            if (hasFallbackInLayout)
            {
                ffmpeg.av_channel_layout_uninit(&fallbackInLayout);
            }
            if (codecCtx != null)
            {
                ffmpeg.avcodec_free_context(&codecCtx);
            }
            if (fmtCtx != null)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
            }
        }
    }

    private static void DrainResampledPeaks(
        AVCodecContext* codecCtx,
        SwrContext* swrCtx,
        AVFrame* frame,
        ref float[] tempFloatBuffer,
        List<float> blockPeaks,
        ref int blockStride,
        ref float currentBlockMax,
        ref int currentBlockCount)
    {
        while (ffmpeg.avcodec_receive_frame(codecCtx, frame) >= 0)
        {
            if (frame->nb_samples <= 0 || frame->extended_data == null)
            {
                ffmpeg.av_frame_unref(frame);
                continue;
            }

            int needed = Math.Max(1024, ffmpeg.swr_get_out_samples(swrCtx, frame->nb_samples) + 128);
            if (tempFloatBuffer.Length < needed)
            {
                tempFloatBuffer = new float[needed];
            }

            int converted;
            fixed (float* outFloatPtr = tempFloatBuffer)
            {
                byte* outBytePtr = (byte*)outFloatPtr;
                converted = ffmpeg.swr_convert(
                    swrCtx,
                    &outBytePtr,
                    tempFloatBuffer.Length,
                    frame->extended_data,
                    frame->nb_samples);
            }

            ffmpeg.av_frame_unref(frame);

            for (var i = 0; i < converted; i++)
            {
                var abs = Math.Abs(tempFloatBuffer[i]);
                if (double.IsFinite(abs) && abs > currentBlockMax)
                {
                    currentBlockMax = abs;
                }

                currentBlockCount++;
                if (currentBlockCount >= blockStride)
                {
                    blockPeaks.Add(currentBlockMax);
                    currentBlockMax = 0f;
                    currentBlockCount = 0;

                    if (blockPeaks.Count >= 32768)
                    {
                        var half = blockPeaks.Count / 2;
                        for (int k = 0; k < half; k++)
                        {
                            blockPeaks[k] = Math.Max(blockPeaks[k * 2], blockPeaks[(k * 2) + 1]);
                        }
                        blockPeaks.RemoveRange(half, blockPeaks.Count - half);
                        blockStride *= 2;
                    }
                }
            }
        }
    }

    private static bool CanOpenDecoder(AVCodec* decoder, AVCodecParameters* codecPar, out string error)
    {
        error = string.Empty;
        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(decoder);
        if (ctx == null)
        {
            error = "Failed to allocate codec context.";
            return false;
        }

        try
        {
            var err = ffmpeg.avcodec_parameters_to_context(ctx, codecPar);
            if (err < 0)
            {
                error = FFmpegNativeRuntime.GetErrorMessage(err);
                return false;
            }

            ctx->thread_count = 1;
            err = ffmpeg.avcodec_open2(ctx, decoder, null);
            if (err < 0)
            {
                error = FFmpegNativeRuntime.GetErrorMessage(err);
                return false;
            }

            return true;
        }
        finally
        {
            ffmpeg.avcodec_free_context(&ctx);
        }
    }

    private static double? TryGetRational(AVRational q)
    {
        if (q.num > 0 && q.den > 0)
        {
            var val = q.num / (double)q.den;
            return double.IsFinite(val) && val > 0 ? val : null;
        }
        return null;
    }

    internal static double? TryExtractStreamDurationSeconds(AVStream* stream)
    {
        if (stream == null)
        {
            return null;
        }

        if (stream->duration > 0 && stream->duration != ffmpeg.AV_NOPTS_VALUE && stream->time_base.den > 0)
        {
            var sec = stream->duration * ffmpeg.av_q2d(stream->time_base);
            if (sec > 0 && double.IsFinite(sec))
            {
                return sec;
            }
        }

        if (stream->metadata != null)
        {
            var entry = ffmpeg.av_dict_get(stream->metadata, "DURATION", null, 0);
            if (entry != null && entry->value != null)
            {
                var text = Marshal.PtrToStringUTF8((IntPtr)entry->value);
                if (!string.IsNullOrWhiteSpace(text) && TryParseMatroskaDuration(text, out var parsedSec))
                {
                    return parsedSec;
                }
            }
        }

        return null;
    }

    private static bool TryParseMatroskaDuration(string text, out double seconds)
    {
        seconds = 0;
        var parts = text.Trim().Split(':');
        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            seconds = (h * 3600.0) + (m * 60.0) + s;
            return seconds > 0;
        }
        return false;
    }

    private static double? EstimateDurationFromPackets(AVFormatContext* fmtCtx, int streamIndex)
    {
        var stream = fmtCtx->streams[streamIndex];
        var tb = ffmpeg.av_q2d(stream->time_base);
        if (tb <= 0 || !double.IsFinite(tb))
        {
            return null;
        }

        AVPacket* pkt = ffmpeg.av_packet_alloc();
        if (pkt == null)
        {
            return null;
        }

        try
        {
            long firstTs = long.MaxValue;
            long maxEndTs = long.MinValue;
            int count = 0;
            const int maxPacketsToScan = 50_000;

            while (count < maxPacketsToScan && ffmpeg.av_read_frame(fmtCtx, pkt) >= 0)
            {
                if (pkt->stream_index == streamIndex)
                {
                    var ts = pkt->pts != ffmpeg.AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
                    if (ts != ffmpeg.AV_NOPTS_VALUE)
                    {
                        if (ts < firstTs) firstTs = ts;
                        var endTs = ts + Math.Max(0, pkt->duration);
                        if (endTs > maxEndTs) maxEndTs = endTs;
                    }
                    count++;
                }
                ffmpeg.av_packet_unref(pkt);
            }

            if (maxEndTs > long.MinValue)
            {
                var start = firstTs < long.MaxValue && firstTs > 0 ? Math.Min(firstTs, 0) : 0;
                var sec = (maxEndTs - start) * tb;
                if (sec > 0 && double.IsFinite(sec))
                {
                    return sec;
                }
            }

            return null;
        }
        finally
        {
            ffmpeg.av_packet_free(&pkt);
        }
    }
}

/// <summary>
/// Thread-safe persistent native video stream decoder for an asset.
/// Uses aligned unmanaged SIMD-padded buffers for sws_scale to prevent managed heap overruns.
/// </summary>
public sealed unsafe class NativeVideoDecoderSession : IDisposable
{
    private readonly object _sync = new();
    private readonly IMediaDiagnosticsLogger _logger;
    private readonly string _filePath;
    private AVFormatContext* _fmtCtx;
    private AVCodecContext* _codecCtx;
    private SwsContext* _swsCtx;
    private AVPacket* _packet;
    private AVFrame* _decodeFrame;
    private AVFrame* _candidateFrame;
    private byte* _alignedUnmanagedDst;
    private int _alignedUnmanagedCapacity;

    private readonly int _videoStreamIndex;
    private readonly double _timeBaseSeconds;
    private readonly long _streamStartPts;
    private readonly double _sourceFps;
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;

    private int _swsSrcW;
    private int _swsSrcH;
    private int _swsOutW;
    private int _swsOutH;
    private AVPixelFormat _swsSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;

    private double? _lastDecodedPtsSeconds;
    private byte[]? _lastBgraPixels;
    private int _lastOutW;
    private int _lastOutH;
    private bool _reachedEof;
    private bool _disposed;

    private NativeVideoDecoderSession(
        string filePath,
        IMediaDiagnosticsLogger logger,
        AVFormatContext* fmtCtx,
        AVCodecContext* codecCtx,
        int videoStreamIndex,
        double timeBaseSeconds,
        long streamStartPts,
        double sourceFps,
        int sourceWidth,
        int sourceHeight)
    {
        _filePath = filePath;
        _logger = logger;
        _fmtCtx = fmtCtx;
        _codecCtx = codecCtx;
        _videoStreamIndex = videoStreamIndex;
        _timeBaseSeconds = timeBaseSeconds;
        _streamStartPts = streamStartPts;
        _sourceFps = sourceFps;
        _sourceWidth = sourceWidth;
        _sourceHeight = sourceHeight;
        _packet = ffmpeg.av_packet_alloc();
        _decodeFrame = ffmpeg.av_frame_alloc();
        _candidateFrame = ffmpeg.av_frame_alloc();
    }

    public static NativeVideoDecoderSession? TryOpen(
        string filePath,
        IMediaDiagnosticsLogger? logger = null,
        bool enableMultithreading = true)
    {
        var log = logger ?? MediaDiagnosticsLogger.Shared;
        if (!FFmpegNativeRuntime.EnsureInitialized(log) || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;

        try
        {
            var openErr = ffmpeg.avformat_open_input(&fmtCtx, filePath, null, null);
            if (openErr < 0 || fmtCtx == null)
            {
                log.LogWarning("FrameDecoder", $"Cannot open video '{filePath}': {FFmpegNativeRuntime.GetErrorMessage(openErr)}");
                return null;
            }

            if (ffmpeg.avformat_find_stream_info(fmtCtx, null) < 0)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            int streamIdx = ffmpeg.av_find_best_stream(fmtCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (streamIdx < 0)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            var stream = fmtCtx->streams[streamIdx];
            var decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (decoder == null || stream->codecpar->width <= 0 || stream->codecpar->height <= 0)
            {
                log.LogWarning("FrameDecoder", $"Unsupported or zero-sized video stream in '{filePath}'.");
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            codecCtx = ffmpeg.avcodec_alloc_context3(decoder);
            if (codecCtx == null)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            if (ffmpeg.avcodec_parameters_to_context(codecCtx, stream->codecpar) < 0)
            {
                ffmpeg.avcodec_free_context(&codecCtx);
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            // Enable multi-threaded frame/slice decoding for persistent playback sessions.
            // Pure-native VEH in FFmpegNativeRuntime handles FFmpeg/winpthreads SetThreadName SEH safely under VS Debugger.
            if (enableMultithreading)
            {
                codecCtx->thread_count = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
                codecCtx->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;
            }
            else
            {
                codecCtx->thread_count = 1;
            }

            var codecOpenErr = ffmpeg.avcodec_open2(codecCtx, decoder, null);
            if (codecOpenErr < 0)
            {
                log.LogWarning("FrameDecoder", $"avcodec_open2 failed for '{filePath}': {FFmpegNativeRuntime.GetErrorMessage(codecOpenErr)}");
                ffmpeg.avcodec_free_context(&codecCtx);
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            var tb = stream->time_base.den > 0 ? ffmpeg.av_q2d(stream->time_base) : (1.0 / 30.0);
            var startPts = stream->start_time != ffmpeg.AV_NOPTS_VALUE ? stream->start_time : 0L;
            var fps = stream->avg_frame_rate.num > 0 && stream->avg_frame_rate.den > 0
                ? stream->avg_frame_rate.num / (double)stream->avg_frame_rate.den
                : (stream->r_frame_rate.num > 0 && stream->r_frame_rate.den > 0
                    ? stream->r_frame_rate.num / (double)stream->r_frame_rate.den
                    : 30.0);
            if (!double.IsFinite(fps) || fps <= 0.5 || fps > 240.0)
            {
                fps = 30.0;
            }

            return new NativeVideoDecoderSession(
                filePath,
                log,
                fmtCtx,
                codecCtx,
                streamIdx,
                tb,
                startPts,
                fps,
                stream->codecpar->width,
                stream->codecpar->height);
        }
        catch (Exception ex)
        {
            log.LogError("FrameDecoder", $"Exception opening NativeVideoDecoderSession for '{filePath}'.", ex);
            if (codecCtx != null)
            {
                ffmpeg.avcodec_free_context(&codecCtx);
            }
            if (fmtCtx != null)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
            }
            return null;
        }
    }

    public DecodedFrameData? DecodeFrameAtTime(double targetSeconds, int maxWidth, int maxHeight)
    {
        lock (_sync)
        {
            if (_disposed || _fmtCtx == null || _codecCtx == null || _packet == null || _decodeFrame == null || _candidateFrame == null)
            {
                return null;
            }

            try
            {
                targetSeconds = Math.Max(0.0, targetSeconds);

                var scale = Math.Min(1.0, Math.Min((double)Math.Max(16, maxWidth) / _sourceWidth, (double)Math.Max(16, maxHeight) / _sourceHeight));
                var outW = Math.Max(2, ((int)Math.Round(_sourceWidth * scale)) & ~1);
                var outH = Math.Max(2, ((int)Math.Round(_sourceHeight * scale)) & ~1);

                var frameDuration = 1.0 / Math.Max(1.0, _sourceFps);
                var tolerance = frameDuration * 0.45;

                if (_lastDecodedPtsSeconds.HasValue &&
                    _lastBgraPixels is not null &&
                    _lastOutW == outW &&
                    _lastOutH == outH &&
                    (Math.Abs(targetSeconds - _lastDecodedPtsSeconds.Value) <= tolerance ||
                     (_reachedEof && targetSeconds >= _lastDecodedPtsSeconds.Value)))
                {
                    return new DecodedFrameData(outW, outH, _lastBgraPixels);
                }

                bool needsSeek =
                    (_lastDecodedPtsSeconds.HasValue && targetSeconds < _lastDecodedPtsSeconds.Value - tolerance) ||
                    (!_lastDecodedPtsSeconds.HasValue && targetSeconds > 0.75) ||
                    (_lastDecodedPtsSeconds.HasValue && targetSeconds - _lastDecodedPtsSeconds.Value > 2.0) ||
                    (_lastBgraPixels is not null && (_lastOutW != outW || _lastOutH != outH));

                if (needsSeek)
                {
                    var targetPts = _streamStartPts + (long)Math.Floor(targetSeconds / _timeBaseSeconds);
                    ffmpeg.av_seek_frame(_fmtCtx, _videoStreamIndex, Math.Max(0L, targetPts), ffmpeg.AVSEEK_FLAG_BACKWARD);
                    ffmpeg.avcodec_flush_buffers(_codecCtx);
                    _lastDecodedPtsSeconds = null;
                    _reachedEof = false;
                }

                ffmpeg.av_frame_unref(_candidateFrame);
                bool hasCandidate = false;
                double candidatePtsSec = 0.0;
                long decodedSequentialIndex = 0;

                bool foundTarget = false;
                while (!foundTarget)
                {
                    int recv = ffmpeg.avcodec_receive_frame(_codecCtx, _decodeFrame);
                    if (recv >= 0)
                    {
                        var pts = _decodeFrame->best_effort_timestamp;
                        double ptsSec;
                        if (pts != ffmpeg.AV_NOPTS_VALUE)
                        {
                            ptsSec = Math.Max(0.0, (pts - _streamStartPts) * _timeBaseSeconds);
                        }
                        else
                        {
                            ptsSec = (_lastDecodedPtsSeconds ?? 0.0) + (decodedSequentialIndex * frameDuration);
                        }

                        decodedSequentialIndex++;
                        ffmpeg.av_frame_unref(_candidateFrame);
                        ffmpeg.av_frame_move_ref(_candidateFrame, _decodeFrame);
                        hasCandidate = true;
                        candidatePtsSec = ptsSec;

                        if (ptsSec >= targetSeconds - tolerance)
                        {
                            foundTarget = true;
                        }
                        continue;
                    }

                    if (recv == ffmpeg.AVERROR_EOF)
                    {
                        _reachedEof = true;
                        break;
                    }

                    int read = ffmpeg.av_read_frame(_fmtCtx, _packet);
                    if (read < 0)
                    {
                        ffmpeg.avcodec_send_packet(_codecCtx, null);
                        while (ffmpeg.avcodec_receive_frame(_codecCtx, _decodeFrame) >= 0)
                        {
                            var pts = _decodeFrame->best_effort_timestamp;
                            var ptsSec = pts != ffmpeg.AV_NOPTS_VALUE
                                ? Math.Max(0.0, (pts - _streamStartPts) * _timeBaseSeconds)
                                : candidatePtsSec + frameDuration;

                            ffmpeg.av_frame_unref(_candidateFrame);
                            ffmpeg.av_frame_move_ref(_candidateFrame, _decodeFrame);
                            hasCandidate = true;
                            candidatePtsSec = ptsSec;

                            if (ptsSec >= targetSeconds - tolerance)
                            {
                                break;
                            }
                        }
                        _reachedEof = true;
                        break;
                    }

                    if (_packet->stream_index == _videoStreamIndex)
                    {
                        ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                    }
                    ffmpeg.av_packet_unref(_packet);
                }

                if (!hasCandidate)
                {
                    return _lastBgraPixels is not null && _lastOutW == outW && _lastOutH == outH
                        ? new DecodedFrameData(outW, outH, _lastBgraPixels)
                        : null;
                }

                try
                {
                    var bgra = ConvertFrameToBgra(_candidateFrame, outW, outH);
                    if (bgra is null)
                    {
                        return null;
                    }

                    _lastDecodedPtsSeconds = candidatePtsSec;
                    _lastBgraPixels = bgra;
                    _lastOutW = outW;
                    _lastOutH = outH;
                    return new DecodedFrameData(outW, outH, bgra);
                }
                finally
                {
                    ffmpeg.av_frame_unref(_candidateFrame);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("FrameDecoder", $"DecodeFrameAtTime failed for '{_filePath}' @ {targetSeconds:0.###}s.", ex);
                return null;
            }
        }
    }

    private byte[]? ConvertFrameToBgra(AVFrame* srcFrame, int outW, int outH)
    {
        if (srcFrame == null ||
            srcFrame->data[0] == null ||
            srcFrame->linesize[0] == 0 ||
            srcFrame->width <= 0 ||
            srcFrame->height <= 0)
        {
            return null;
        }

        var srcFmt = (AVPixelFormat)srcFrame->format;
        if (srcFmt == AVPixelFormat.AV_PIX_FMT_NONE || ffmpeg.sws_isSupportedInput(srcFmt) <= 0)
        {
            _logger.LogWarning("FrameDecoder", $"Unsupported source pixel format '{srcFmt}' in '{_filePath}'.");
            return null;
        }

        if (_swsCtx == null ||
            _swsSrcW != srcFrame->width ||
            _swsSrcH != srcFrame->height ||
            _swsOutW != outW ||
            _swsOutH != outH ||
            _swsSrcFmt != srcFmt)
        {
            if (_swsCtx != null)
            {
                ffmpeg.sws_freeContext(_swsCtx);
                _swsCtx = null;
            }

            _swsCtx = ffmpeg.sws_getContext(
                srcFrame->width,
                srcFrame->height,
                srcFmt,
                outW,
                outH,
                AVPixelFormat.AV_PIX_FMT_BGRA,
                ffmpeg.SWS_FAST_BILINEAR,
                null,
                null,
                null);

            if (_swsCtx == null)
            {
                return null;
            }

            _swsSrcW = srcFrame->width;
            _swsSrcH = srcFrame->height;
            _swsOutW = outW;
            _swsOutH = outH;
            _swsSrcFmt = srcFmt;
        }

        // 64-byte aligned stride + 64-byte SIMD tail padding prevents AVX2/SSE2 sws_scale writes from ever touching .NET GC heap bounds
        int rowBytes = outW * 4;
        int alignedStride = (rowBytes + 63) & ~63;
        int requiredUnmanagedBytes = (alignedStride * outH) + 64;

        if (_alignedUnmanagedDst == null || _alignedUnmanagedCapacity < requiredUnmanagedBytes)
        {
            if (_alignedUnmanagedDst != null)
            {
                ffmpeg.av_free(_alignedUnmanagedDst);
                _alignedUnmanagedDst = null;
                _alignedUnmanagedCapacity = 0;
            }

            _alignedUnmanagedDst = (byte*)ffmpeg.av_malloc((ulong)requiredUnmanagedBytes);
            if (_alignedUnmanagedDst == null)
            {
                return null;
            }

            _alignedUnmanagedCapacity = requiredUnmanagedBytes;
        }

        var dstData = new byte_ptrArray4 { [0] = _alignedUnmanagedDst };
        var dstLinesize = new int_array4 { [0] = alignedStride };
        int scaledRows = ffmpeg.sws_scale(
            _swsCtx,
            srcFrame->data,
            srcFrame->linesize,
            0,
            srcFrame->height,
            dstData,
            dstLinesize);

        if (scaledRows <= 0)
        {
            return null;
        }

        var buffer = new byte[rowBytes * outH];
        if (alignedStride == rowBytes)
        {
            Marshal.Copy((IntPtr)_alignedUnmanagedDst, buffer, 0, buffer.Length);
        }
        else
        {
            for (int y = 0; y < outH; y++)
            {
                Marshal.Copy((IntPtr)(_alignedUnmanagedDst + (y * alignedStride)), buffer, y * rowBytes, rowBytes);
            }
        }

        return buffer;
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
            _lastBgraPixels = null;

            if (_alignedUnmanagedDst != null)
            {
                ffmpeg.av_free(_alignedUnmanagedDst);
                _alignedUnmanagedDst = null;
                _alignedUnmanagedCapacity = 0;
            }

            if (_candidateFrame != null)
            {
                fixed (AVFrame** ptr = &_candidateFrame)
                {
                    ffmpeg.av_frame_free(ptr);
                }
            }

            if (_decodeFrame != null)
            {
                fixed (AVFrame** ptr = &_decodeFrame)
                {
                    ffmpeg.av_frame_free(ptr);
                }
            }

            if (_packet != null)
            {
                fixed (AVPacket** ptr = &_packet)
                {
                    ffmpeg.av_packet_free(ptr);
                }
            }

            if (_swsCtx != null)
            {
                ffmpeg.sws_freeContext(_swsCtx);
                _swsCtx = null;
            }

            if (_codecCtx != null)
            {
                fixed (AVCodecContext** ptr = &_codecCtx)
                {
                    ffmpeg.avcodec_free_context(ptr);
                }
            }

            if (_fmtCtx != null)
            {
                fixed (AVFormatContext** ptr = &_fmtCtx)
                {
                    ffmpeg.avformat_close_input(ptr);
                }
            }
        }
    }
}

/// <summary>
/// Streaming NAudio WaveStream powered by in-process FFmpeg libavcodec + libswresample.
/// Decodes WAV, MP3, AAC, FLAC, OGG, and embedded video audio streams to 44.1 kHz stereo IEEE float on demand.
/// </summary>
public sealed unsafe class FFmpegAudioWaveStream : WaveStream
{
    private const int OutputSampleRate = 44100;
    private const int OutputChannels = 2;
    private const int BytesPerSampleFrame = OutputChannels * sizeof(float);

    private readonly object _sync = new();
    private AVFormatContext* _fmtCtx;
    private AVCodecContext* _codecCtx;
    private SwrContext* _swrCtx;
    private AVPacket* _packet;
    private AVFrame* _frame;
    private AVChannelLayout _outLayout;
    private AVChannelLayout _fallbackInLayout;
    private readonly bool _hasOutLayout;
    private readonly bool _hasFallbackInLayout;

    private readonly int _audioStreamIndex;
    private readonly double _timeBaseSeconds;
    private readonly long _streamStartPts;
    private readonly long _totalByteLength;
    private readonly WaveFormat _waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(OutputSampleRate, OutputChannels);

    private byte[] _residualBuffer = new byte[65536];
    private int _residualOffset;
    private int _residualCount;
    private long _bytePosition;
    private bool _eof;
    private bool _disposed;

    private FFmpegAudioWaveStream(
        AVFormatContext* fmtCtx,
        AVCodecContext* codecCtx,
        SwrContext* swrCtx,
        AVChannelLayout outLayout,
        bool hasOutLayout,
        AVChannelLayout fallbackInLayout,
        bool hasFallbackInLayout,
        int audioStreamIndex,
        double timeBaseSeconds,
        long streamStartPts,
        double durationSeconds)
    {
        _fmtCtx = fmtCtx;
        _codecCtx = codecCtx;
        _swrCtx = swrCtx;
        _outLayout = outLayout;
        _hasOutLayout = hasOutLayout;
        _fallbackInLayout = fallbackInLayout;
        _hasFallbackInLayout = hasFallbackInLayout;
        _audioStreamIndex = audioStreamIndex;
        _timeBaseSeconds = timeBaseSeconds;
        _streamStartPts = streamStartPts;
        _packet = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();

        var totalFrames = Math.Max(1L, (long)Math.Round(Math.Max(0.05, durationSeconds) * OutputSampleRate));
        _totalByteLength = totalFrames * BytesPerSampleFrame;
    }

    public static FFmpegAudioWaveStream? TryOpen(string filePath)
    {
        if (!FFmpegNativeRuntime.EnsureInitialized() || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;
        SwrContext* swrCtx = null;
        AVChannelLayout outLayout = default;
        AVChannelLayout fallbackInLayout = default;
        bool hasOutLayout = false;
        bool hasFallbackInLayout = false;

        try
        {
            if (ffmpeg.avformat_open_input(&fmtCtx, filePath, null, null) < 0 || fmtCtx == null)
            {
                return null;
            }

            if (ffmpeg.avformat_find_stream_info(fmtCtx, null) < 0)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            int streamIdx = ffmpeg.av_find_best_stream(fmtCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (streamIdx < 0)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            var stream = fmtCtx->streams[streamIdx];
            var decoder = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (decoder == null)
            {
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            codecCtx = ffmpeg.avcodec_alloc_context3(decoder);
            if (codecCtx == null ||
                ffmpeg.avcodec_parameters_to_context(codecCtx, stream->codecpar) < 0)
            {
                if (codecCtx != null) ffmpeg.avcodec_free_context(&codecCtx);
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            codecCtx->thread_count = 1;
            if (ffmpeg.avcodec_open2(codecCtx, decoder, null) < 0)
            {
                ffmpeg.avcodec_free_context(&codecCtx);
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            ffmpeg.av_channel_layout_default(&outLayout, OutputChannels);
            hasOutLayout = true;

            AVChannelLayout* inLayoutPtr = &codecCtx->ch_layout;
            if (inLayoutPtr->nb_channels <= 0 || inLayoutPtr->order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
            {
                var ch = Math.Max(1, stream->codecpar->ch_layout.nb_channels);
                ffmpeg.av_channel_layout_default(&fallbackInLayout, ch);
                hasFallbackInLayout = true;
                inLayoutPtr = &fallbackInLayout;
            }

            if (ffmpeg.swr_alloc_set_opts2(
                    &swrCtx,
                    &outLayout,
                    AVSampleFormat.AV_SAMPLE_FMT_FLT,
                    OutputSampleRate,
                    inLayoutPtr,
                    codecCtx->sample_fmt,
                    Math.Max(8000, codecCtx->sample_rate),
                    0,
                    null) < 0 || swrCtx == null || ffmpeg.swr_init(swrCtx) < 0)
            {
                if (swrCtx != null) ffmpeg.swr_free(&swrCtx);
                if (hasOutLayout) ffmpeg.av_channel_layout_uninit(&outLayout);
                if (hasFallbackInLayout) ffmpeg.av_channel_layout_uninit(&fallbackInLayout);
                ffmpeg.avcodec_free_context(&codecCtx);
                ffmpeg.avformat_close_input(&fmtCtx);
                return null;
            }

            var tb = stream->time_base.den > 0 ? ffmpeg.av_q2d(stream->time_base) : (1.0 / OutputSampleRate);
            var startPts = stream->start_time != ffmpeg.AV_NOPTS_VALUE ? stream->start_time : 0L;
            var durSec = FFmpegMediaBackend.TryExtractStreamDurationSeconds(stream)
                         ?? (fmtCtx->duration > 0 && fmtCtx->duration != ffmpeg.AV_NOPTS_VALUE
                             ? fmtCtx->duration / (double)ffmpeg.AV_TIME_BASE
                             : 60.0);

            return new FFmpegAudioWaveStream(
                fmtCtx,
                codecCtx,
                swrCtx,
                outLayout,
                hasOutLayout,
                fallbackInLayout,
                hasFallbackInLayout,
                streamIdx,
                tb,
                startPts,
                durSec);
        }
        catch
        {
            if (swrCtx != null) ffmpeg.swr_free(&swrCtx);
            if (hasOutLayout) ffmpeg.av_channel_layout_uninit(&outLayout);
            if (hasFallbackInLayout) ffmpeg.av_channel_layout_uninit(&fallbackInLayout);
            if (codecCtx != null) ffmpeg.avcodec_free_context(&codecCtx);
            if (fmtCtx != null) ffmpeg.avformat_close_input(&fmtCtx);
            return null;
        }
    }

    public override WaveFormat WaveFormat => _waveFormat;
    public override long Length => _totalByteLength;

    public override long Position
    {
        get { lock (_sync) { return _bytePosition; } }
        set => SeekToBytes(value);
    }

    private void SeekToBytes(long targetBytes)
    {
        lock (_sync)
        {
            if (_disposed || _fmtCtx == null || _codecCtx == null)
            {
                return;
            }

            var aligned = Math.Max(0L, (targetBytes / BytesPerSampleFrame) * BytesPerSampleFrame);
            var targetSec = (double)aligned / (OutputSampleRate * BytesPerSampleFrame);
            var targetPts = _streamStartPts + (long)Math.Floor(targetSec / _timeBaseSeconds);

            ffmpeg.av_seek_frame(_fmtCtx, _audioStreamIndex, Math.Max(0L, targetPts), ffmpeg.AVSEEK_FLAG_BACKWARD);
            ffmpeg.avcodec_flush_buffers(_codecCtx);
            _residualOffset = 0;
            _residualCount = 0;
            _bytePosition = aligned;
            _eof = false;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_sync)
        {
            if (_disposed || count <= 0)
            {
                return 0;
            }

            int totalCopied = 0;
            int requested = (count / BytesPerSampleFrame) * BytesPerSampleFrame;

            while (totalCopied < requested)
            {
                if (_residualCount > 0)
                {
                    var toCopy = Math.Min(requested - totalCopied, _residualCount);
                    Buffer.BlockCopy(_residualBuffer, _residualOffset, buffer, offset + totalCopied, toCopy);
                    _residualOffset += toCopy;
                    _residualCount -= toCopy;
                    totalCopied += toCopy;
                    _bytePosition += toCopy;
                    continue;
                }

                if (_eof || !DecodeNextChunk())
                {
                    break;
                }
            }

            return totalCopied;
        }
    }

    private bool DecodeNextChunk()
    {
        if (_fmtCtx == null || _codecCtx == null || _swrCtx == null || _packet == null || _frame == null)
        {
            return false;
        }

        while (true)
        {
            if (ffmpeg.avcodec_receive_frame(_codecCtx, _frame) >= 0)
            {
                if (_frame->nb_samples <= 0 || _frame->extended_data == null)
                {
                    ffmpeg.av_frame_unref(_frame);
                    continue;
                }

                var maxSamples = Math.Max(2048, ffmpeg.swr_get_out_samples(_swrCtx, _frame->nb_samples) + 256);
                var neededBytes = maxSamples * BytesPerSampleFrame;
                if (_residualBuffer.Length < neededBytes)
                {
                    _residualBuffer = new byte[neededBytes];
                }

                fixed (byte* dstPtr = _residualBuffer)
                {
                    byte* outPtr = dstPtr;
                    int converted = ffmpeg.swr_convert(
                        _swrCtx,
                        &outPtr,
                        maxSamples,
                        _frame->extended_data,
                        _frame->nb_samples);

                    ffmpeg.av_frame_unref(_frame);
                    if (converted > 0)
                    {
                        _residualOffset = 0;
                        _residualCount = converted * BytesPerSampleFrame;
                        return true;
                    }
                }
                continue;
            }

            int read = ffmpeg.av_read_frame(_fmtCtx, _packet);
            if (read < 0)
            {
                _eof = true;
                return false;
            }

            if (_packet->stream_index == _audioStreamIndex)
            {
                ffmpeg.avcodec_send_packet(_codecCtx, _packet);
            }
            ffmpeg.av_packet_unref(_packet);
        }
    }

    protected override void Dispose(bool disposing)
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                _disposed = true;

                if (_frame != null)
                {
                    fixed (AVFrame** ptr = &_frame)
                    {
                        ffmpeg.av_frame_free(ptr);
                    }
                }

                if (_packet != null)
                {
                    fixed (AVPacket** ptr = &_packet)
                    {
                        ffmpeg.av_packet_free(ptr);
                    }
                }

                if (_swrCtx != null)
                {
                    fixed (SwrContext** ptr = &_swrCtx)
                    {
                        ffmpeg.swr_free(ptr);
                    }
                }

                if (_hasOutLayout)
                {
                    fixed (AVChannelLayout* ptr = &_outLayout)
                    {
                        ffmpeg.av_channel_layout_uninit(ptr);
                    }
                }

                if (_hasFallbackInLayout)
                {
                    fixed (AVChannelLayout* ptr = &_fallbackInLayout)
                    {
                        ffmpeg.av_channel_layout_uninit(ptr);
                    }
                }

                if (_codecCtx != null)
                {
                    fixed (AVCodecContext** ptr = &_codecCtx)
                    {
                        ffmpeg.avcodec_free_context(ptr);
                    }
                }

                if (_fmtCtx != null)
                {
                    fixed (AVFormatContext** ptr = &_fmtCtx)
                    {
                        ffmpeg.avformat_close_input(ptr);
                    }
                }
            }
        }

        base.Dispose(disposing);
    }
}
