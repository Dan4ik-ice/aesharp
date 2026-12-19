using Microsoft.Extensions.DependencyInjection;
using MotionStudio.Core;

namespace MotionStudio.Export;

public static class DependencyInjection
{
    public static IServiceCollection AddExportEngine(this IServiceCollection services)
    {
        services.AddSingleton<IExportPipeline>(sp =>
            new ExportPipeline(logger: sp.GetService<IMediaDiagnosticsLogger>()));
        services.AddSingleton<IRenderQueueService, RenderQueueService>();
        return services;
    }
}
