using System;
using System.Threading;
using System.Windows.Forms;

namespace LiteClip
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            using (var mutex = new Mutex(true, @"Local\LiteClip.SingleInstance", out bool first))
            {
                if (!first)
                {
                    MessageBox.Show("LiteClip is already running. Look for the red dot in the system tray.", "LiteClip");
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Write("UI exception: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("Unhandled: " + e.ExceptionObject);
                Log.Write("LiteClip starting, version " + typeof(Program).Assembly.GetName().Version);
                Application.Run(new TrayApp());
                Log.Write("LiteClip exiting");
            }
        }
    }
}
