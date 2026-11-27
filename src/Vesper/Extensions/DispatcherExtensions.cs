using Avalonia.Threading;

namespace Vesper.Extensions;

internal static class DispatcherExtensions
{
    internal static void InvokeOrPost(this Dispatcher dispatcher, Action action)
    {
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Post(action);
        }
    }
}
