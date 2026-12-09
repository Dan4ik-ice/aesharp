using Microsoft.Extensions.DependencyInjection;
using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;

namespace MotionStudio.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton<IUndoRedoService, UndoRedoService>();
        services.AddSingleton<IEffectRegistry, EffectRegistry>();
        services.AddSingleton<IProjectSerializer, JsonProjectSerializer>();
        services.AddSingleton<IProjectSessionService, ProjectSessionService>();
        services.AddSingleton<IPlaybackService, PlaybackService>();
        return services;
    }
}
