using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MotionStudio.Application;
using MotionStudio.Core;
using MotionStudio.Export;
using MotionStudio.Media;
using MotionStudio.Rendering;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using MotionStudio.UI.Views;

namespace MotionStudio.UI;

public partial class App : Avalonia.Application
{
    public ServiceProvider? Services { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        services.AddMediaEngine();
        services.AddGpuRendering();
        services.AddExportEngine();
        services.AddApplication();

        services.AddSingleton<IStudioStatusService, StudioStatusService>();
        services.AddSingleton<IFileDialogService, AvaloniaFileDialogService>();
        services.AddSingleton<ICompositionDialogService, AvaloniaCompositionDialogService>();

        services.AddSingleton<ProjectPanelViewModel>();
        services.AddSingleton<CompositionViewerViewModel>();
        services.AddSingleton<GraphEditorViewModel>();
        services.AddSingleton<TimelinePanelViewModel>();
        services.AddSingleton<PropertiesPanelViewModel>();
        services.AddSingleton<EffectsPanelViewModel>();
        services.AddSingleton<CropToolViewModel>();
        services.AddSingleton<TextPanelViewModel>();
        services.AddSingleton<ExportDialogViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        Services = services.BuildServiceProvider();
        RegisterGlobalExceptionHandlers(Services);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = Services.GetRequiredService<MainWindowViewModel>()
            };
            desktop.Exit += (_, _) => Services?.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void RegisterGlobalExceptionHandlers(IServiceProvider services)
    {
        var logger = services.GetService<IMediaDiagnosticsLogger>();
        var status = services.GetService<IStudioStatusService>();

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            logger?.LogError("UIThread", "Unhandled exception on Avalonia UI thread.", e.Exception);
            status?.SetStatus($"Error: {e.Exception.Message}");
            e.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logger?.LogError("TaskScheduler", "Unobserved background task exception.", e.Exception);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            logger?.LogError(
                "AppDomain",
                $"Unhandled AppDomain exception (IsTerminating={e.IsTerminating}).",
                e.ExceptionObject as Exception);
        };
    }
}
