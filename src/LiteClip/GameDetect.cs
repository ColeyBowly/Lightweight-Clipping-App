using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace LiteClip
{
    /// <summary>Guesses which game is running from the foreground window, for per-game clip folders.</summary>
    public static class GameDetect
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        static readonly string[] NotGames =
        {
            "explorer", "liteclip", "msedgewebview2", "searchhost", "shellexperiencehost", "startmenuexperiencehost",
            "applicationframehost", "textinputhost", "lockapp", "dwm", "taskmgr",
        };

        public const string Fallback = "Desktop";

        public static string ForegroundGame()
        {
            try
            {
                var hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return Fallback;
                GetWindowThreadProcessId(hwnd, out uint pid);
                string exe = ImagePath(pid);
                if (string.IsNullOrEmpty(exe)) return Fallback;
                string procName = System.IO.Path.GetFileNameWithoutExtension(exe);
                if (NotGames.Contains(procName.ToLowerInvariant())) return Fallback;

                string name = null;
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(exe);
                    name = FirstUseful(vi.ProductName, vi.FileDescription);
                }
                catch { }
                // Many games ship generic version info ("Unreal Engine", "Unity"); prefer the exe name then.
                if (name == null || name.IndexOf("engine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.Equals("Unity", StringComparison.OrdinalIgnoreCase) || name.Length > 40)
                    name = procName.Replace("-Win64-Shipping", "").Replace("_", " ");
                return SafeFolderName(name);
            }
            catch { return Fallback; }
        }

        static string FirstUseful(params string[] xs) => xs.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();

        static string ImagePath(uint pid)
        {
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        public static string SafeFolderName(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return Fallback;
            var bad = System.IO.Path.GetInvalidFileNameChars();
            var clean = new string(s.Where(c => !bad.Contains(c) && c != '™' && c != '®' && c != '©').ToArray()).Trim().TrimEnd('.');
            return clean.Length == 0 ? Fallback : clean;
        }
    }
}
