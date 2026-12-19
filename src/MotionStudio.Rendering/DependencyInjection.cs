using Microsoft.Extensions.DependencyInjection;
using MotionStudio.Core;

namespace MotionStudio.Rendering;

public static class DependencyInjection
{
    public static IServiceCollection AddGpuRendering(this IServiceCollection services)
    {
        services.AddSingleton<IRenderEngine, D3D11RenderEngine>();
        services.AddSingleton<ISystemFontProvider, SkiaSystemFontProvider>();
        return services;
    }
}
