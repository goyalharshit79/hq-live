using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace HqLive.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Publish the event before taking ownership so early launches can signal it.
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\HQLivePublic.Activate");
        using var mutex = new Mutex(false, @"Local\HQLivePublic.SingleInstance");
        if (!TryTakeOwnership(mutex))
        {
            activation.Set();
            return;
        }

        try { Run(activation); }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool TryTakeOwnership(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private static void Run(EventWaitHandle activation)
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
            new App(activation);
        });
    }
}
