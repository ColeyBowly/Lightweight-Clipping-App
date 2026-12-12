using System;
using System.Threading;
using System.Windows.Forms;

namespace LiteClip
{
    static class Program
    {
        const string ShowEventName = @"Local\LiteClip.ShowWindow";

        [STAThread]
        static void Main(string[] args)
        {
            bool startInTray = Array.Exists(args, a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
            using (var mutex = new Mutex(true, @"Local\LiteClip.SingleInstance", out bool first))
            {
                if (!first)
                {
                    // Already running: ask the running copy to open its window.
                    try { using (var ev = EventWaitHandle.OpenExisting(ShowEventName)) ev.Set(); } catch { }
                    return;
                }
                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Write("UI exception: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("Unhandled: " + e.ExceptionObject);
                Log.Write("LiteClip starting, version " + typeof(Program).Assembly.GetName().Version);
                ChildProcesses.KillLeftovers();
                var app = new TrayApp(startInTray);
                var ui = SynchronizationContext.Current;
                ThreadPool.RegisterWaitForSingleObject(showEvent, (st, to) => ui?.Post(_ => app.ShowWindow("library"), null), null, -1, false);
                Application.Run(app);
                Log.Write("LiteClip exiting");
            }
        }
    }
}
