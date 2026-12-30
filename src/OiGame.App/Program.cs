using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace OiGame.App;

internal static class Program
{
    private const string InstanceName = @"Local\OiGame.MainWindow";

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [STAThread]
    private static void Main(string[] args)
    {
        var autoStart = args is [AutoStartTask.LaunchArgument];
        // Creating the event elects one owner. A launch during startup leaves it signaled
        // until the UI thread is ready, even before WinUI has created a window.
        using var owner = MemoryMappedFile.CreateOrOpen(InstanceName + ".Owner", sizeof(int));
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Activate", out var first);
        using (var view = owner.CreateViewAccessor())
        {
            if (!first)
            {
                // A delayed logon task must not bring an existing instance out of the tray.
                if (autoStart) return;
                // Pass the launcher's foreground permission only to the running instance.
                var processId = view.ReadInt32(0);
                if (processId > 0) AllowSetForegroundWindow(processId);
                activate.Set();
                return;
            }
            view.Write(0, Environment.ProcessId);
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        RegisteredWaitHandle? listener = null;
        Application.Start(_ =>
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
            var app = new App(autoStart);
            listener = ThreadPool.RegisterWaitForSingleObject(activate,
                (_, _) => queue.TryEnqueue(app.ActivateMainWindow), null, Timeout.Infinite, executeOnlyOnce: false);
        });
        listener?.Unregister(null);
    }
}
