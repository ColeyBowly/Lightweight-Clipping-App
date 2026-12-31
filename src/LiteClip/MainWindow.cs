using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using NAudio.CoreAudioApi;

namespace LiteClip
{
    public interface IAppHost
    {
        Settings Settings { get; }
        string Status { get; }
        bool Paused { get; }
        string EncoderLabel { get; }
        event Action<string> StatusChanged;
        event Action<string> ClipSaved; // full path
        void ApplySettings(Settings s);
        void SaveClipNow();
        void TogglePause();
        void RestartForUpdate();
    }

    /// <summary>
    /// The full UI: a WebView2 window hosting the HTML app in /ui. It's created when opened and
    /// fully disposed when closed, so the browser engine costs nothing while you're gaming.
    /// </summary>
    public sealed class MainWindow : Form
    {
        static readonly Color Base = Color.FromArgb(0x0E, 0x12, 0x1B);

        readonly IAppHost _host;
        readonly WebView2 _web;
        readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        ClipLibrary _lib;
        string _startPage;
        bool _ready;

        public MainWindow(IAppHost host, string startPage = "library")
        {
            _host = host;
            _startPage = startPage;
            Text = "LiteClip";
            Icon = TrayApp.MakeIcon(Color.FromArgb(255, 77, 94));
            BackColor = Base;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(900, 600);
            var wa = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(1440, wa.Width * 85 / 100), Math.Min(900, wa.Height * 85 / 100));

            _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Base };
            Controls.Add(_web);

            _host.StatusChanged += OnStatus;
            _host.ClipSaved += OnClipSaved;
            Load += async (s, e) => await InitAsync();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int on = 1;
                DwmSetWindowAttribute(Handle, 20, ref on, 4); // immersive dark mode
                int color = Base.R | (Base.G << 8) | (Base.B << 16);
                DwmSetWindowAttribute(Handle, 35, ref color, 4); // caption color (Win11)
            }
            catch { }
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        async Task InitAsync()
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Settings.LocalDir, "webview"),
                    new CoreWebView2EnvironmentOptions("--disable-features=msSmartScreenProtection --autoplay-policy=no-user-gesture-required"));
                await _web.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                Log.Write($"WebView2 init failed (thread {System.Threading.Thread.CurrentThread.ManagedThreadId}, apartment {System.Threading.Thread.CurrentThread.GetApartmentState()}): {ex}");
                string text = ex is WebView2RuntimeNotFoundException
                    ? "LiteClip needs the Microsoft Edge WebView2 Runtime, which normally comes with Windows 11.\n\nInstall it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 and try again."
                    : "The LiteClip window couldn't start: " + ex.Message + "\n\nRecording still works from the tray. Details are in the log:\n" + Log.FilePath;
                MessageBox.Show(this, text, "LiteClip");
                Close();
                return;
            }

            var core = _web.CoreWebView2;
            var s = core.Settings;
            s.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached || Environment.GetEnvironmentVariable("LITECLIP_DEVTOOLS") == "1";
            s.AreDefaultContextMenusEnabled = s.AreDevToolsEnabled;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = s.AreDevToolsEnabled;

            _lib = new ClipLibrary(_host.Settings.OutputFolder);
            _lib.ThumbReady += (id, thumb) => Post("thumb", new Dictionary<string, object> { ["id"] = id, ["thumb"] = thumb });

            Directory.CreateDirectory(_host.Settings.OutputFolder);
            core.SetVirtualHostNameToFolderMapping("app.liteclip", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Allow);
            MapClips();
            core.SetVirtualHostNameToFolderMapping("thumbs.liteclip", ClipLibrary.ThumbDir, CoreWebView2HostResourceAccessKind.Allow);
            core.SetVirtualHostNameToFolderMapping("tmp.liteclip", ClipLibrary.TempDir, CoreWebView2HostResourceAccessKind.Allow);

            core.WebMessageReceived += OnMessage;
            core.NewWindowRequested += (o, e) => e.Handled = true;
            core.Navigate("https://app.liteclip/index.html#" + _startPage);
        }

        void MapClips()
        {
            var core = _web.CoreWebView2;
            try { core.ClearVirtualHostNameToFolderMapping("clips.liteclip"); } catch { }
            core.SetVirtualHostNameToFolderMapping("clips.liteclip", _host.Settings.OutputFolder, CoreWebView2HostResourceAccessKind.Allow);
        }

        public void ShowPage(string page)
        {
            _startPage = page;
            if (_ready) Post("navigate", page);
        }

        // ------------------------------------------------------------- messaging

        void Post(string name, object data)
        {
            if (IsDisposed) return;
            var msg = _json.Serialize(new Dictionary<string, object> { ["type"] = "event", ["name"] = name, ["data"] = data });
            OnUi(() => _web.CoreWebView2?.PostWebMessageAsJson(msg));
        }

        void Reply(object id, bool ok, object result)
        {
            var msg = _json.Serialize(new Dictionary<string, object> { ["type"] = "reply", ["id"] = id, ["ok"] = ok, [ok ? "result" : "error"] = result });
            OnUi(() => { if (!IsDisposed) _web.CoreWebView2?.PostWebMessageAsJson(msg); });
        }

        void OnUi(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) { try { BeginInvoke(a); } catch { } }
            else a();
        }

        void OnStatus(string st) => Post("status", StatusDto());
        void OnClipSaved(string path)
        {
            if (_lib == null) return;
            Task.Run(() =>
            {
                try { var dto = _lib.Get(_lib.RelId(path)); if (dto != null) Post("clipAdded", dto); } catch { }
                _lib.List(); // queues the thumbnail
            });
        }

        Dictionary<string, object> StatusDto() => new Dictionary<string, object>
        {
            ["text"] = _host.Status,
            ["recording"] = _host.Status.StartsWith("Recording"),
            ["paused"] = _host.Paused,
            ["clipSeconds"] = _host.Settings.ClipSeconds,
            ["hotkey"] = _host.Settings.Hotkey,
            ["encoder"] = _host.EncoderLabel,
        };

        async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try { msg = _json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch { return; }
            object id = msg.TryGetValue("id", out var i) ? i : null;
            string cmd = msg.TryGetValue("cmd", out var c) ? c as string : null;
            var args = msg.TryGetValue("args", out var a) ? a as Dictionary<string, object> ?? new Dictionary<string, object>() : new Dictionary<string, object>();
            try
            {
                // Commands that must run on the UI thread
                switch (cmd)
                {
                    case "ready": _ready = true; Reply(id, true, InitDto()); return;
                    case "copy": CopyToClipboard(Str(args, "id")); Reply(id, true, null); return;
                    case "drag": DragOut(Str(args, "id")); Reply(id, true, null); return;
                    case "pickFolder": Reply(id, true, PickFolder(Str(args, "path"))); return;
                    case "saveSettings": SaveSettings(args); Reply(id, true, InitDto()); return;
                    case "saveClipNow": _host.SaveClipNow(); Reply(id, true, null); return;
                    case "togglePause": _host.TogglePause(); Reply(id, true, StatusDto()); return;
                    case "reveal": Reveal(Str(args, "id")); Reply(id, true, null); return;
                    case "openFolder": System.Diagnostics.Process.Start("explorer.exe", "\"" + _host.Settings.OutputFolder + "\""); Reply(id, true, null); return;
                    case "openLog": try { System.Diagnostics.Process.Start(Log.FilePath); } catch { } Reply(id, true, null); return;
                }
                // Everything else runs in the background
                var result = await Task.Run(() => HandleCommand(cmd, args, id));
                Reply(id, true, result);
            }
            catch (Exception ex)
            {
                Log.Write($"UI command {cmd} failed: {ex.Message}");
                Reply(id, false, ex.Message);
            }
        }

        object HandleCommand(string cmd, Dictionary<string, object> a, object reqId)
        {
            Action<double> progress = p => Post("progress", new Dictionary<string, object> { ["req"] = reqId, ["pct"] = Math.Round(p * 100, 1) });
            switch (cmd)
            {
                case "list":
                    return new Dictionary<string, object> { ["clips"] = _lib.List(), ["totalBytes"] = _lib.TotalBytes() };
                case "get": return _lib.Get(Str(a, "id"));
                case "fav": _lib.SetFavorite(Str(a, "id"), Bool(a, "fav")); return null;
                case "rename": return _lib.Get(_lib.Rename(Str(a, "id"), Str(a, "name")));
                case "move": return _lib.Get(_lib.MoveToGame(Str(a, "id"), Str(a, "game")));
                case "delete": _lib.Delete(Str(a, "id")); return null;
                case "trim": return _lib.Get(_lib.Trim(Str(a, "id"), Num(a, "start"), Num(a, "end"), Bool(a, "precise"), Encoders.ForFiles(_host.Settings), progress));
                case "compress": return _lib.Get(_lib.Compress(Str(a, "id"), Num(a, "mb"), Encoders.ForFiles(_host.Settings), progress));
                case "mix": return _lib.Get(_lib.ExportMix(Str(a, "id"), Num(a, "game"), Num(a, "mic"), progress));
                case "medalScan":
                {
                    string path = Str(a, "path");
                    if (string.IsNullOrEmpty(path)) path = MedalImport.FindFolder();
                    var found = path != null ? MedalImport.Scan(path) : new List<MedalImport.Found>();
                    return new Dictionary<string, object>
                    {
                        ["path"] = path,
                        ["count"] = found.Count,
                        ["bytes"] = found.Sum(f => f.Size),
                        ["games"] = found.Select(f => f.Game).Distinct().OrderBy(g => g).ToList(),
                    };
                }
                case "medalImport":
                {
                    var found = MedalImport.Scan(Str(a, "path"));
                    if (found.Count == 0) throw new Exception("No Medal clips found in that folder.");
                    var r = MedalImport.Import(found, _host.Settings.OutputFolder, Bool(a, "move"), progress);
                    return new Dictionary<string, object> { ["imported"] = r.Imported, ["skipped"] = r.Skipped, ["failed"] = r.Failed };
                }
                case "checkUpdate":
                {
                    var rel = Updater.ForApp().Check();
                    _update = rel;
                    return rel == null ? null : new Dictionary<string, object> { ["version"] = rel.Version.ToString(3), ["notes"] = rel.Notes, ["bytes"] = rel.Size };
                }
                case "installUpdate":
                    if (_update == null) throw new Exception("Check for updates first.");
                    Updater.ForApp().Install(_update, progress);
                    _host.RestartForUpdate();
                    return null;
                case "sendReport":
                    BugReport.Send(BugReport.Url, Str(a, "text"), Str(a, "from"), ReportDetails(),
                        Bool(a, "log") ? BugReport.LogTail(Log.FilePath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) : null);
                    return null;
                case "micTrack": return "https://tmp.liteclip/" + _lib.ExtractMicTrack(Str(a, "id"));
                default: throw new Exception("Unknown command " + cmd);
            }
        }

        Updater.Release _update;

        string ReportDetails()
        {
            var s = _host.Settings;
            string windows = Convert.ToString(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild", "?"));
            return $"LiteClip {typeof(Program).Assembly.GetName().Version.ToString(3)}, Windows build {windows}\n{_host.Status}\n" +
                   $"{s.ClipSeconds}s, {s.Fps} fps, {(s.OutputHeight == 0 ? "native" : s.OutputHeight + "p")}, {s.BitrateMbps} Mbps, {s.Codec}, {s.Capture}, mic {s.Mic}, encoder {s.Encoder}";
        }

        static string Str(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        static bool Bool(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && v is bool b && b;
        static double Num(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : 0;

        // ------------------------------------------------------------- init / settings

        Dictionary<string, object> InitDto()
        {
            var settings = new Dictionary<string, object>();
            foreach (var f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                var v = f.GetValue(_host.Settings);
                settings[f.Name] = f.FieldType.IsEnum ? v.ToString() : v;
            }
            var monitors = Screen.AllScreens.Select((sc, idx) => new Dictionary<string, object>
            {
                ["index"] = idx,
                ["label"] = $"Monitor {idx + 1}  {sc.Bounds.Width}×{sc.Bounds.Height}{(sc.Primary ? "  (main)" : "")}",
            }).ToList();
            var mics = new List<Dictionary<string, object>> { new Dictionary<string, object> { ["id"] = "", ["label"] = "Windows default" } };
            try
            {
                foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                    mics.Add(new Dictionary<string, object> { ["id"] = d.ID, ["label"] = d.FriendlyName });
            }
            catch { }
            return new Dictionary<string, object>
            {
                ["settings"] = settings,
                ["status"] = StatusDto(),
                ["monitors"] = monitors,
                ["mics"] = mics,
                ["version"] = typeof(Program).Assembly.GetName().Version.ToString(3),
                ["canReport"] = BugReport.Available,
                ["page"] = _startPage,
            };
        }

        void SaveSettings(Dictionary<string, object> incoming)
        {
            var s = _host.Settings.Clone();
            foreach (var f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!incoming.TryGetValue(f.Name, out var v) || v == null) continue;
                try
                {
                    if (f.FieldType == typeof(string)) f.SetValue(s, Convert.ToString(v, CultureInfo.InvariantCulture));
                    else if (f.FieldType == typeof(int)) f.SetValue(s, Convert.ToInt32(v, CultureInfo.InvariantCulture));
                    else if (f.FieldType == typeof(bool)) f.SetValue(s, Convert.ToBoolean(v, CultureInfo.InvariantCulture));
                    else if (f.FieldType.IsEnum) f.SetValue(s, Enum.Parse(f.FieldType, Convert.ToString(v), true));
                }
                catch { }
            }
            s.Sanitize();
            if (!GlobalHotkey.TryParse(s.Hotkey, out _, out _)) throw new Exception("That hotkey isn't valid.");
            bool folderChanged = !string.Equals(s.OutputFolder, _host.Settings.OutputFolder, StringComparison.OrdinalIgnoreCase);
            Directory.CreateDirectory(s.OutputFolder);
            _host.ApplySettings(s);
            if (folderChanged)
            {
                _lib.Root = s.OutputFolder;
                MapClips();
            }
        }

        string PickFolder(string current)
        {
            using (var d = new FolderBrowserDialog { SelectedPath = current ?? _host.Settings.OutputFolder, ShowNewFolderButton = true })
                return d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null;
        }

        // ------------------------------------------------------------- shell integration

        void CopyToClipboard(string id)
        {
            var sc = new StringCollection { _lib.FullPath(id) };
            Clipboard.SetFileDropList(sc);
        }

        void DragOut(string id)
        {
            var path = _lib.FullPath(id);
            if (!File.Exists(path)) return;
            var data = new DataObject(DataFormats.FileDrop, new[] { path });
            DoDragDrop(data, DragDropEffects.Copy);
        }

        void Reveal(string id)
        {
            var path = _lib.FullPath(id);
            System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _host.StatusChanged -= OnStatus;
            _host.ClipSaved -= OnClipSaved;
            _lib?.Close();
            base.OnFormClosed(e);
        }
    }
}
