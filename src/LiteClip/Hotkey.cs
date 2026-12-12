using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LiteClip
{
    /// <summary>Global hotkey via RegisterHotKey, delivered on the UI thread.</summary>
    public sealed class GlobalHotkey : NativeWindow, IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        const int WM_HOTKEY = 0x0312;
        const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;
        const int Id = 0x4C43; // "LC"
        bool _registered;

        public event Action Pressed;

        public GlobalHotkey() { CreateHandle(new CreateParams()); }

        /// <summary>Registers a hotkey like "Alt+F10" or "Ctrl+Shift+S". Returns false if taken or invalid.</summary>
        public bool Register(string text)
        {
            Unregister();
            if (!TryParse(text, out var mods, out var key)) return false;
            uint m = MOD_NOREPEAT;
            if ((mods & Keys.Alt) != 0) m |= MOD_ALT;
            if ((mods & Keys.Control) != 0) m |= MOD_CONTROL;
            if ((mods & Keys.Shift) != 0) m |= MOD_SHIFT;
            if ((mods & Keys.LWin) != 0) m |= MOD_WIN;
            _registered = RegisterHotKey(Handle, Id, m, (uint)key);
            return _registered;
        }

        public void Unregister()
        {
            if (_registered) UnregisterHotKey(Handle, Id);
            _registered = false;
        }

        protected override void WndProc(ref Message msg)
        {
            if (msg.Msg == WM_HOTKEY && (int)msg.WParam == Id) Pressed?.Invoke();
            base.WndProc(ref msg);
        }

        /// <summary>Modifier flags use Keys.Alt/Control/Shift, and Keys.LWin for the Windows key.</summary>
        public static bool TryParse(string text, out Keys mods, out Keys key)
        {
            mods = Keys.None; key = Keys.None;
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (var raw in text.Split('+'))
            {
                var p = raw.Trim();
                switch (p.ToLowerInvariant())
                {
                    case "alt": mods |= Keys.Alt; continue;
                    case "ctrl": case "control": mods |= Keys.Control; continue;
                    case "shift": mods |= Keys.Shift; continue;
                    case "win": case "windows": mods |= Keys.LWin; continue;
                }
                if (key != Keys.None) return false;
                if (p.Length == 1 && char.IsDigit(p[0])) p = "D" + p;
                if (!Enum.TryParse(p, true, out key)) return false;
            }
            return key != Keys.None;
        }

        public static string Format(Keys mods, Keys key)
        {
            var parts = new List<string>();
            if ((mods & Keys.Control) != 0) parts.Add("Ctrl");
            if ((mods & Keys.Alt) != 0) parts.Add("Alt");
            if ((mods & Keys.Shift) != 0) parts.Add("Shift");
            if ((mods & Keys.LWin) != 0) parts.Add("Win");
            var k = key.ToString();
            if (k.Length == 2 && k[0] == 'D' && char.IsDigit(k[1])) k = k.Substring(1);
            parts.Add(k);
            return string.Join("+", parts);
        }

        public void Dispose()
        {
            Unregister();
            DestroyHandle();
        }
    }
}
