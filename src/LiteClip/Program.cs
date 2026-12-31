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
            int upd = Array.IndexOf(args, "--after-update");
            if (upd >= 0 && upd + 1 < args.Length && int.TryParse(args[upd + 1], out int oldPid))
            {
                // Started by the updater: let the old version finish closing first.
                try { using (var p = System.Diagnostics.Process.GetProcessById(oldPid)) p.WaitForExit(20000); } catch { }
            }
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
                Updater.CleanUp(AppDomain.CurrentDomain.BaseDirectory);
                var app = new TrayApp(startInTray);
                var ui = SynchronizationContext.Current;
                ThreadPool.RegisterWaitForSingleObject(showEvent, (st, to) => ui?.Post(_ => app.ShowWindow("library"), null), null, -1, false);
                Application.Run(app);
                Log.Write("LiteClip exiting");
            }
        }
    }
}
