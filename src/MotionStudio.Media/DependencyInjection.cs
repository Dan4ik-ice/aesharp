using Microsoft.Extensions.DependencyInjection;
using MotionStudio.Core;

namespace MotionStudio.Media;

public static class DependencyInjection
{
    public static IServiceCollection AddMediaEngine(this IServiceCollection services)
    {
        services.AddSingleton<IMediaDiagnosticsLogger>(MediaDiagnosticsLogger.Shared);
        services.AddSingleton<FFmpegLocator>();
        services.AddSingleton<IMediaProbe, MediaProbeService>();
        services.AddSingleton<IMediaMetadataStore, SqliteMediaMetadataStore>();
        services.AddSingleton<ThumbnailAndWaveformGenerator>();
        services.AddSingleton<IMediaFrameDecoder, MediaFrameDecoder>();
        services.AddSingleton<IMediaImportService, MediaImportService>();
        services.AddSingleton<IAudioPlaybackEngine, WasapiAudioPlaybackEngine>();
        return services;
    }
}
