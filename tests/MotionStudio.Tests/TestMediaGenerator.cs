using System.Text;
using FFmpeg.AutoGen;
using MotionStudio.Media;
using SkiaSharp;

namespace MotionStudio.Tests;

internal static unsafe class TestMediaGenerator
{
    public static string CreatePng(string dir, string fileName, int width, int height, SKColor color)
    {
        var path = Path.Combine(dir, fileName);
        using var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        return path;
    }

    public static string CreateJpeg(string dir, string fileName, int width, int height, SKColor color)
    {
        var path = Path.Combine(dir, fileName);
        using var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 92);
        using var fs = File.Create(path);
        data.SaveTo(fs);
        return path;
    }

    public static string CreateBmp(string dir, string fileName, int width, int height, byte r, byte g, byte b)
    {
        var path = Path.Combine(dir, fileName);
        int rowStride = ((width * 3) + 3) & ~3;
        int pixelDataSize = rowStride * height;
        int fileSize = 54 + pixelDataSize;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        // BITMAPFILEHEADER (14 bytes)
        bw.Write((byte)'B');
        bw.Write((byte)'M');
        bw.Write(fileSize);
        bw.Write(0);
        bw.Write(54);

        // BITMAPINFOHEADER (40 bytes)
        bw.Write(40);
        bw.Write(width);
        bw.Write(height); // bottom-up
        bw.Write((short)1);
        bw.Write((short)24);
        bw.Write(0); // BI_RGB
        bw.Write(pixelDataSize);
        bw.Write(2835);
        bw.Write(2835);
        bw.Write(0);
        bw.Write(0);

        var row = new byte[rowStride];
        for (int x = 0; x < width; x++)
        {
            row[x * 3 + 0] = b;
            row[x * 3 + 1] = g;
            row[x * 3 + 2] = r;
        }

        for (int y = 0; y < height; y++)
        {
            bw.Write(row);
        }

        return path;
    }

    public static string CreateTiff(string dir, string fileName, int width, int height, byte r, byte g, byte b)
    {
        var path = Path.Combine(dir, fileName);
        int pixelBytes = width * height * 3;
        int ifdOffset = 8 + pixelBytes;
        if ((ifdOffset & 1) != 0)
        {
            ifdOffset++;
        }

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        // Little-endian TIFF header
        bw.Write((byte)'I');
        bw.Write((byte)'I');
        bw.Write((ushort)42);
        bw.Write((uint)ifdOffset);

        // Uncompressed RGB24 pixel data at offset 8
        for (int i = 0; i < width * height; i++)
        {
            bw.Write(r);
            bw.Write(g);
            bw.Write(b);
        }

        if (fs.Position < ifdOffset)
        {
            bw.Write((byte)0);
        }

        int bitsPerSampleOffset = ifdOffset + 2 + (10 * 12) + 4;

        // 10 baseline TIFF IFD entries sorted by tag ascending
        bw.Write((ushort)10);
        WriteTiffIfdEntry(bw, 256, 4, 1, (uint)width);                 // ImageWidth
        WriteTiffIfdEntry(bw, 257, 4, 1, (uint)height);                // ImageLength
        WriteTiffIfdEntry(bw, 258, 3, 3, (uint)bitsPerSampleOffset);   // BitsPerSample (8,8,8)
        WriteTiffIfdEntry(bw, 259, 3, 1, 1);                           // Compression = None
        WriteTiffIfdEntry(bw, 262, 3, 1, 2);                           // PhotometricInterpretation = RGB
        WriteTiffIfdEntry(bw, 273, 4, 1, 8);                           // StripOffsets = 8
        WriteTiffIfdEntry(bw, 277, 3, 1, 3);                           // SamplesPerPixel = 3
        WriteTiffIfdEntry(bw, 278, 4, 1, (uint)height);                // RowsPerStrip
        WriteTiffIfdEntry(bw, 279, 4, 1, (uint)pixelBytes);            // StripByteCounts
        WriteTiffIfdEntry(bw, 284, 3, 1, 1);                           // PlanarConfiguration = Chunky
        bw.Write((uint)0); // Next IFD = 0

        // BitsPerSample values (3 x SHORT)
        bw.Write((ushort)8);
        bw.Write((ushort)8);
        bw.Write((ushort)8);

        return path;
    }

    private static void WriteTiffIfdEntry(BinaryWriter bw, ushort tag, ushort type, uint count, uint valueOrOffset)
    {
        bw.Write(tag);
        bw.Write(type);
        bw.Write(count);
        bw.Write(valueOrOffset);
    }

    public static string CreateWav(string dir, string fileName, int sampleRate, short channels, double durationSeconds)
    {
        var path = Path.Combine(dir, fileName);
        var totalSamples = (int)(sampleRate * durationSeconds);
        short bitsPerSample = 16;
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int dataSize = totalSamples * blockAlign;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);

        for (var i = 0; i < totalSamples; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 18000);
            for (var c = 0; c < channels; c++)
            {
                bw.Write(sample);
            }
        }

        return path;
    }

    /// <summary>
    /// Encodes a real multi-frame video file (MP4, MOV, AVI, MKV, or WebM) where:
    /// - First third of frames = Bright Red
    /// - Second third of frames = Bright Green
    /// - Final third of frames = Bright Blue
    /// allowing exact frame-accurate seek & playback color assertions.
    /// </summary>
    public static string CreateColorSteppedVideo(
        string dir,
        string fileName,
        int width,
        int height,
        int fps,
        int totalFrames)
    {
        if (!FFmpegNativeRuntime.EnsureInitialized())
        {
            throw new InvalidOperationException("FFmpeg native runtime is required to synthesize test videos.");
        }

        var path = Path.Combine(dir, fileName);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();

        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;
        AVFrame* frame = null;
        AVPacket* pkt = null;
        bool ioOpened = false;

        try
        {
            var formatName = ext switch
            {
                ".mkv" => "matroska",
                ".webm" => "webm",
                ".mov" => "mov",
                ".avi" => "avi",
                _ => "mp4"
            };

            if (ffmpeg.avformat_alloc_output_context2(&fmtCtx, null, formatName, path) < 0 || fmtCtx == null)
            {
                throw new InvalidOperationException($"Failed to allocate output format context for {fileName}");
            }

            AVCodec* codec = null;
            if (ext == ".webm")
            {
                codec = ffmpeg.avcodec_find_encoder_by_name("libvpx");
                if (codec == null) codec = ffmpeg.avcodec_find_encoder_by_name("libvpx-vp9");
                if (codec == null) codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_VP8);
                if (codec == null) codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_VP9);
            }
            else
            {
                codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_MPEG4);
                if (codec == null) codec = ffmpeg.avcodec_find_encoder_by_name("libx264");
            }

            if (codec == null)
            {
                throw new InvalidOperationException($"No suitable video encoder found for {fileName}");
            }

            var stream = ffmpeg.avformat_new_stream(fmtCtx, null);
            if (stream == null)
            {
                throw new InvalidOperationException("Failed to create output video stream.");
            }

            codecCtx = ffmpeg.avcodec_alloc_context3(codec);
            codecCtx->width = width;
            codecCtx->height = height;
            codecCtx->time_base = new AVRational { num = 1, den = fps };
            codecCtx->framerate = new AVRational { num = fps, den = 1 };
            codecCtx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            codecCtx->bit_rate = 800_000;
            codecCtx->gop_size = 4; // frequent keyframes for fast exact seek
            codecCtx->max_b_frames = 0;

            if ((fmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            {
                codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            }

            int openRes = ffmpeg.avcodec_open2(codecCtx, codec, null);
            if (openRes < 0)
            {
                throw new InvalidOperationException($"Failed to open video encoder: {FFmpegNativeRuntime.GetErrorMessage(openRes)}");
            }

            stream->time_base = codecCtx->time_base;
            stream->avg_frame_rate = codecCtx->framerate;
            stream->r_frame_rate = codecCtx->framerate;
            ffmpeg.avcodec_parameters_from_context(stream->codecpar, codecCtx);

            if ((fmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                if (ffmpeg.avio_open(&fmtCtx->pb, path, ffmpeg.AVIO_FLAG_WRITE) < 0)
                {
                    throw new InvalidOperationException($"Failed to open output file {path}");
                }
                ioOpened = true;
            }

            if (ffmpeg.avformat_write_header(fmtCtx, null) < 0)
            {
                throw new InvalidOperationException("Failed to write container header.");
            }

            frame = ffmpeg.av_frame_alloc();
            frame->format = (int)codecCtx->pix_fmt;
            frame->width = width;
            frame->height = height;
            ffmpeg.av_frame_get_buffer(frame, 32);

            pkt = ffmpeg.av_packet_alloc();

            int third = Math.Max(1, totalFrames / 3);

            for (int i = 0; i < totalFrames; i++)
            {
                ffmpeg.av_frame_make_writable(frame);

                // Distinct YUV colors for Red, Green, Blue thirds (BT.601)
                byte yVal, uVal, vVal;
                if (i < third)
                {
                    // Red
                    yVal = 81; uVal = 90; vVal = 240;
                }
                else if (i < third * 2)
                {
                    // Green
                    yVal = 145; uVal = 54; vVal = 34;
                }
                else
                {
                    // Blue
                    yVal = 41; uVal = 240; vVal = 110;
                }

                FillYuv420Frame(frame, width, height, yVal, uVal, vVal);
                frame->pts = i;

                if (ffmpeg.avcodec_send_frame(codecCtx, frame) >= 0)
                {
                    DrainEncodedPackets(fmtCtx, codecCtx, stream, pkt);
                }
            }

            ffmpeg.avcodec_send_frame(codecCtx, null);
            DrainEncodedPackets(fmtCtx, codecCtx, stream, pkt);

            ffmpeg.av_write_trailer(fmtCtx);
            return path;
        }
        finally
        {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (codecCtx != null) ffmpeg.avcodec_free_context(&codecCtx);
            if (fmtCtx != null)
            {
                if (ioOpened && fmtCtx->pb != null)
                {
                    ffmpeg.avio_closep(&fmtCtx->pb);
                }
                ffmpeg.avformat_free_context(fmtCtx);
            }
        }
    }

    /// <summary>
    /// Encodes a real compressed audio file (.mp3, .aac, .flac, .ogg) containing a 440 Hz sine wave.
    /// </summary>
    public static string CreateEncodedAudio(
        string dir,
        string fileName,
        int sampleRate = 44100,
        int channels = 2,
        double durationSeconds = 1.0)
    {
        if (!FFmpegNativeRuntime.EnsureInitialized())
        {
            throw new InvalidOperationException("FFmpeg native runtime is required to synthesize test audio.");
        }

        var path = Path.Combine(dir, fileName);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();

        AVFormatContext* fmtCtx = null;
        AVCodecContext* codecCtx = null;
        SwrContext* swrCtx = null;
        AVFrame* frame = null;
        AVPacket* pkt = null;
        AVChannelLayout chLayout = default;
        bool hasChLayout = false;
        bool ioOpened = false;

        try
        {
            var formatName = ext switch
            {
                ".mp3" => "mp3",
                ".aac" => "adts",
                ".flac" => "flac",
                ".ogg" => "ogg",
                _ => "wav"
            };

            if (ffmpeg.avformat_alloc_output_context2(&fmtCtx, null, formatName, path) < 0 || fmtCtx == null)
            {
                throw new InvalidOperationException($"Failed to allocate audio format context for {fileName}");
            }

            AVCodec* codec = ext switch
            {
                ".mp3" => FindFirstAudioEncoder("libmp3lame", AVCodecID.AV_CODEC_ID_MP3, AVCodecID.AV_CODEC_ID_MP2),
                ".aac" => FindFirstAudioEncoder("aac", AVCodecID.AV_CODEC_ID_AAC),
                ".flac" => FindFirstAudioEncoder("flac", AVCodecID.AV_CODEC_ID_FLAC),
                ".ogg" => FindFirstAudioEncoder("libvorbis", AVCodecID.AV_CODEC_ID_OPUS, AVCodecID.AV_CODEC_ID_FLAC),
                _ => ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_PCM_S16LE)
            };

            if (codec == null)
            {
                throw new InvalidOperationException($"No audio encoder available for {fileName}");
            }

            var stream = ffmpeg.avformat_new_stream(fmtCtx, null);
            codecCtx = ffmpeg.avcodec_alloc_context3(codec);

            // Opus requires 48000 Hz; others support 44100 Hz
            int effectiveRate = codec->id == AVCodecID.AV_CODEC_ID_OPUS ? 48000 : sampleRate;
            AVSampleFormat sampleFmt = PickSupportedSampleFormat(codec);

            ffmpeg.av_channel_layout_default(&chLayout, channels);
            hasChLayout = true;

            codecCtx->sample_fmt = sampleFmt;
            codecCtx->sample_rate = effectiveRate;
            codecCtx->bit_rate = 128_000;
            ffmpeg.av_channel_layout_copy(&codecCtx->ch_layout, &chLayout);
            codecCtx->time_base = new AVRational { num = 1, den = effectiveRate };

            if ((fmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            {
                codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            }

            int openErr = ffmpeg.avcodec_open2(codecCtx, codec, null);
            if (openErr < 0)
            {
                throw new InvalidOperationException($"Failed to open audio encoder for {fileName}: {FFmpegNativeRuntime.GetErrorMessage(openErr)}");
            }

            stream->time_base = codecCtx->time_base;
            ffmpeg.avcodec_parameters_from_context(stream->codecpar, codecCtx);

            if ((fmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                if (ffmpeg.avio_open(&fmtCtx->pb, path, ffmpeg.AVIO_FLAG_WRITE) < 0)
                {
                    throw new InvalidOperationException($"Failed to open output file {path}");
                }
                ioOpened = true;
            }

            if (ffmpeg.avformat_write_header(fmtCtx, null) < 0)
            {
                throw new InvalidOperationException($"Failed to write header for {fileName}");
            }

            if (ffmpeg.swr_alloc_set_opts2(
                    &swrCtx,
                    &codecCtx->ch_layout,
                    codecCtx->sample_fmt,
                    effectiveRate,
                    &chLayout,
                    AVSampleFormat.AV_SAMPLE_FMT_FLT,
                    effectiveRate,
                    0,
                    null) < 0 || ffmpeg.swr_init(swrCtx) < 0)
            {
                throw new InvalidOperationException("Failed to initialize audio resampler.");
            }

            int frameSize = codecCtx->frame_size > 0 ? codecCtx->frame_size : 1024;
            int totalSamples = (int)Math.Round(effectiveRate * durationSeconds);

            frame = ffmpeg.av_frame_alloc();
            frame->nb_samples = frameSize;
            frame->format = (int)codecCtx->sample_fmt;
            ffmpeg.av_channel_layout_copy(&frame->ch_layout, &codecCtx->ch_layout);
            ffmpeg.av_frame_get_buffer(frame, 0);

            pkt = ffmpeg.av_packet_alloc();
            var srcInterleaved = new float[frameSize * channels];

            int generated = 0;
            while (generated < totalSamples)
            {
                int chunk = Math.Min(frameSize, totalSamples - generated);
                Array.Clear(srcInterleaved, 0, srcInterleaved.Length);
                for (int s = 0; s < chunk; s++)
                {
                    float val = (float)(Math.Sin(2.0 * Math.PI * 440.0 * (generated + s) / effectiveRate) * 0.6);
                    for (int c = 0; c < channels; c++)
                    {
                        srcInterleaved[(s * channels) + c] = val;
                    }
                }

                ffmpeg.av_frame_make_writable(frame);
                frame->nb_samples = chunk;

                fixed (float* srcPtr = srcInterleaved)
                {
                    byte* inBytePtr = (byte*)srcPtr;
                    ffmpeg.swr_convert(swrCtx, frame->extended_data, chunk, &inBytePtr, chunk);
                }

                frame->pts = generated;
                generated += chunk;

                if (ffmpeg.avcodec_send_frame(codecCtx, frame) >= 0)
                {
                    DrainEncodedPackets(fmtCtx, codecCtx, stream, pkt);
                }
            }

            ffmpeg.avcodec_send_frame(codecCtx, null);
            DrainEncodedPackets(fmtCtx, codecCtx, stream, pkt);

            ffmpeg.av_write_trailer(fmtCtx);
            return path;
        }
        finally
        {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (swrCtx != null) ffmpeg.swr_free(&swrCtx);
            if (hasChLayout) ffmpeg.av_channel_layout_uninit(&chLayout);
            if (codecCtx != null) ffmpeg.avcodec_free_context(&codecCtx);
            if (fmtCtx != null)
            {
                if (ioOpened && fmtCtx->pb != null)
                {
                    ffmpeg.avio_closep(&fmtCtx->pb);
                }
                ffmpeg.avformat_free_context(fmtCtx);
            }
        }
    }

    private static AVCodec* FindFirstAudioEncoder(string preferredName, params AVCodecID[] fallbacks)
    {
        var byName = ffmpeg.avcodec_find_encoder_by_name(preferredName);
        if (byName != null)
        {
            return byName;
        }

        foreach (var id in fallbacks)
        {
            var c = ffmpeg.avcodec_find_encoder(id);
            if (c != null)
            {
                return c;
            }
        }

        return null;
    }

    private static AVSampleFormat PickSupportedSampleFormat(AVCodec* codec)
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

        return codec->id switch
        {
            AVCodecID.AV_CODEC_ID_FLAC or AVCodecID.AV_CODEC_ID_PCM_S16LE or AVCodecID.AV_CODEC_ID_MP2 => AVSampleFormat.AV_SAMPLE_FMT_S16,
            _ => AVSampleFormat.AV_SAMPLE_FMT_FLTP
        };
    }

    private static void FillYuv420Frame(AVFrame* frame, int width, int height, byte yVal, byte uVal, byte vVal)
    {
        for (int y = 0; y < height; y++)
        {
            byte* row = frame->data[0] + (y * frame->linesize[0]);
            for (int x = 0; x < width; x++)
            {
                row[x] = yVal;
            }
        }

        int uvH = height / 2;
        int uvW = width / 2;
        for (int y = 0; y < uvH; y++)
        {
            byte* uRow = frame->data[1] + (y * frame->linesize[1]);
            byte* vRow = frame->data[2] + (y * frame->linesize[2]);
            for (int x = 0; x < uvW; x++)
            {
                uRow[x] = uVal;
                vRow[x] = vVal;
            }
        }
    }

    private static void DrainEncodedPackets(AVFormatContext* fmtCtx, AVCodecContext* codecCtx, AVStream* stream, AVPacket* pkt)
    {
        while (ffmpeg.avcodec_receive_packet(codecCtx, pkt) >= 0)
        {
            ffmpeg.av_packet_rescale_ts(pkt, codecCtx->time_base, stream->time_base);
            pkt->stream_index = stream->index;
            if (pkt->duration <= 0)
            {
                pkt->duration = ffmpeg.av_rescale_q(1, codecCtx->time_base, stream->time_base);
            }
            ffmpeg.av_interleaved_write_frame(fmtCtx, pkt);
            ffmpeg.av_packet_unref(pkt);
        }
    }
}
