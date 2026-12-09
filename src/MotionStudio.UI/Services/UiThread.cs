using Avalonia.Threading;

namespace MotionStudio.UI.Services;

internal static class UiThread
{
    public static void Run(Action action)
    {
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }
}
