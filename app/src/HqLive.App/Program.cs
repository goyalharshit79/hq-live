using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace HqLive.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        CrashLog.Write("Main start");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CrashLog.Write("Process exit");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            CrashLog.Write("AppDomain.UnhandledException", args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            CrashLog.Write("TaskScheduler.UnobservedTaskException", args.Exception);

        CrashLog.Write("Entering WinUI");
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
    }
}
