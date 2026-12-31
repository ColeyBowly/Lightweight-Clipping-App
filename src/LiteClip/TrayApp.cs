using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace LiteClip
{
    public sealed class TrayApp : ApplicationContext, IAppHost
    {
        readonly NotifyIcon _tray;
        readonly Recorder _recorder = new Recorder();
        readonly GlobalHotkey _hotkey = new GlobalHotkey();
        readonly SynchronizationContext _ui;
        readonly ToolStripMenuItem _statusItem, _pauseItem, _saveItem;
        readonly Icon _iconRec = MakeIcon(Color.FromArgb(230, 50, 50));
        readonly Icon _iconIdle = MakeIcon(Color.FromArgb(140, 140, 140));
        Settings _settings;
        bool _saving;
        bool _paused;
        DeviceWatcher _deviceWatcher;
        volatile MainWindow _window;

        public Settings Settings => _settings;
        public string Status => _recorder.Status;
        public bool Paused => _paused;
        public string EncoderLabel => Encoders.Label(_recorder.ActiveEncoder);
        public event Action<string> StatusChanged;
        public event Action<string> ClipSaved;
        System.Windows.Forms.Timer _deviceDebounce;

        public TrayApp(bool startInTray)
        {
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _settings = Settings.Load();
            if (!File.Exists(Settings.FilePath)) { try { _settings.Save(); } catch { } }

            var menu = new ContextMenuStrip();
            _statusItem = new ToolStripMenuItem("Starting...") { Enabled = false };
            _saveItem = new ToolStripMenuItem("Save clip now", null, (s, e) => SaveClip());
            _pauseItem = new ToolStripMenuItem("Pause recording", null, (s, e) => TogglePause());
            menu.Items.Add(new ToolStripMenuItem("Open LiteClip", null, (s, e) => ShowWindow("library")) { Font = new Font(menu.Font, FontStyle.Bold) });
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_saveItem);
            menu.Items.Add(new ToolStripMenuItem("Open clips folder", null, (s, e) => OpenFolder()));
            menu.Items.Add(_pauseItem);
            menu.Items.Add(new ToolStripMenuItem("Settings", null, (s, e) => ShowWindow("settings")));
            menu.Items.Add(new ToolStripMenuItem("Open log", null, (s, e) => { try { Process.Start(Log.FilePath); } catch { } }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, (s, e) => ExitThread()));

            _tray = new NotifyIcon { Icon = _iconIdle, Text = "LiteClip", ContextMenuStrip = menu, Visible = true };
            _tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowWindow("library"); };

            _hotkey.Pressed += SaveClip;
            ApplyHotkey(showError: true);
            ApplyStartup();

            _recorder.StatusChanged += st => _ui.Post(_ => { UpdateStatus(st); StatusChanged?.Invoke(st); }, null);
            var startSettings = _settings;
            System.Threading.Tasks.Task.Run(() => _recorder.Start(startSettings)); // encoder detection takes a moment

            _deviceDebounce = new System.Windows.Forms.Timer { Interval = 2000 };
            _deviceDebounce.Tick += (s, e) =>
            {
                _deviceDebounce.Stop();
                if (!_paused) { Log.Write("Default audio device changed, restarting capture"); _recorder.Restart(_settings); }
            };
            try
            {
                _deviceWatcher = new DeviceWatcher(() => _ui.Post(_ => { _deviceDebounce.Stop(); _deviceDebounce.Start(); }, null));
            }
            catch (Exception ex) { Log.Write("Device watcher failed: " + ex.Message); }

            if (startInTray)
                _tray.ShowBalloonTip(3000, "LiteClip is running",
                    $"Press {_settings.Hotkey} to save the last {_settings.ClipSeconds} seconds.", ToolTipIcon.Info);
            else
                _ui.Post(_ => ShowWindow("library"), null);
        }

        void UpdateStatus(string st)
        {
            _statusItem.Text = st.Length > 60 ? st.Substring(0, 60) + "..." : st;
            bool rec = st.StartsWith("Recording");
            _tray.Icon = rec ? _iconRec : _iconIdle;
            var tip = "LiteClip - " + (rec ? $"recording ({_settings.Hotkey} saves {_settings.ClipSeconds}s)" : st);
            _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        void ApplyHotkey(bool showError)
        {
            if (!_hotkey.Register(_settings.Hotkey) && showError)
                _tray.ShowBalloonTip(5000, "LiteClip", $"Couldn't register hotkey {_settings.Hotkey}. Another app may be using it. Pick another in Settings.", ToolTipIcon.Warning);
        }

        void ApplyStartup()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (_settings.StartWithWindows) key.SetValue("LiteClip", "\"" + Application.ExecutablePath + "\" --tray");
                    else if (key.GetValue("LiteClip") != null) key.DeleteValue("LiteClip", false);
                }
            }
            catch (Exception ex) { Log.Write("Startup registry: " + ex.Message); }
        }

        async void SaveClip()
        {
            if (_saving) return;
            if (!_recorder.IsRunning && !_paused)
            {
                _tray.ShowBalloonTip(3000, "LiteClip", "Not recording right now: " + _recorder.Status, ToolTipIcon.Warning);
                return;
            }
            _saving = true;
            try
            {
                string game = _settings.OrganizeByGame ? GameDetect.ForegroundGame() : null;
                var res = await _recorder.SaveClipAsync(_settings, game);
                var path = res.Path;
                ClipSaved?.Invoke(path);
                if (_settings.PlaySoundOnSave) PlaySavedSound();
                _tray.BalloonTipClicked -= OnBalloonClicked;
                _lastClip = path;
                _tray.BalloonTipClicked += OnBalloonClicked;
                if (res.Warning != null) _tray.ShowBalloonTip(5000, "Clip saved without sound", res.Warning, ToolTipIcon.Warning);
                else _tray.ShowBalloonTip(2500, "Clip saved", Path.GetFileName(path), ToolTipIcon.None);
            }
            catch (Exception ex)
            {
                Log.Write("Save failed: " + ex);
                SystemSounds.Hand.Play();
                _tray.ShowBalloonTip(4000, "Couldn't save clip", ex.Message, ToolTipIcon.Error);
            }
            finally { _saving = false; }
        }

        string _lastClip;
        void OnBalloonClicked(object s, EventArgs e)
        {
            if (_lastClip != null && File.Exists(_lastClip))
                try { Process.Start("explorer.exe", "/select,\"" + _lastClip + "\""); } catch { }
        }

        static void PlaySavedSound()
        {
            // Two quick rising tones, generated so we don't ship a sound file.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using (var ms = new MemoryStream())
                    {
                        WriteTone(ms, new[] { (880.0, 0.07), (1320.0, 0.09) });
                        ms.Position = 0;
                        using (var p = new SoundPlayer(ms)) p.PlaySync();
                    }
                }
                catch { }
            });
        }

        static void WriteTone(Stream s, (double freq, double sec)[] tones)
        {
            const int rate = 44100;
            int total = 0; foreach (var t in tones) total += (int)(rate * t.sec);
            var w = new BinaryWriter(s);
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + total * 2);
            w.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' }); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(total * 2);
            foreach (var t in tones)
            {
                int n = (int)(rate * t.sec);
                for (int i = 0; i < n; i++)
                {
                    double env = Math.Min(1.0, Math.Min(i, n - i) / (rate * 0.01));
                    w.Write((short)(Math.Sin(2 * Math.PI * t.freq * i / rate) * 9000 * env));
                }
            }
            w.Flush();
        }

        void TogglePause()
        {
            _paused = !_paused;
            if (_paused) { _recorder.Stop(); _pauseItem.Text = "Resume recording"; }
            else { var st = _settings; System.Threading.Tasks.Task.Run(() => _recorder.Start(st)); _pauseItem.Text = "Pause recording"; }
            StatusChanged?.Invoke(_recorder.Status);
        }

        void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(_settings.OutputFolder);
                Process.Start("explorer.exe", "\"" + _settings.OutputFolder + "\"");
            }
            catch { }
        }

        Thread _windowThread;

        /// <summary>
        /// Opens the library window. It runs on its own STA thread with its own message loop, so the
        /// browser engine never shares COM state with the tray/recorder thread, and so a stuck page can't
        /// freeze the hotkey or tray menu.
        /// </summary>
        public void ShowWindow(string page)
        {
            var w = _window;
            if (w != null && !w.IsDisposed && w.IsHandleCreated)
            {
                try
                {
                    w.BeginInvoke((Action)(() =>
                    {
                        w.ShowPage(page);
                        if (w.WindowState == FormWindowState.Minimized) w.WindowState = FormWindowState.Normal;
                        w.Activate();
                        w.BringToFront();
                    }));
                }
                catch { }
                return;
            }
            if (_windowThread != null && _windowThread.IsAlive) return; // still starting up

            _windowThread = new Thread(() =>
            {
                try
                {
                    using (var win = new MainWindow(this, page))
                    {
                        _window = win;
                        Application.Run(win);
                    }
                }
                catch (Exception ex) { Log.Write("Window thread crashed: " + ex); }
                finally
                {
                    _window = null;
                    // Give the memory back right away; the browser engine is gone now.
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    try { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); } catch { }
                }
            }) { Name = "LiteClipWindow", IsBackground = true };
            _windowThread.SetApartmentState(ApartmentState.STA);
            _windowThread.Start();
        }

        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        public void ApplySettings(Settings s)
        {
            // Save right away (so the window sees the new values), apply the rest on the tray thread
            // without making the window wait for the recorder to restart.
            var old = _settings;
            _settings = s;
            try { _settings.Save(); } catch (Exception ex) { Log.Write("Save settings: " + ex.Message); }
            Log.Write("Settings saved");
            _ui.Post(_ =>
            {
                try
                {
                    if (old.Hotkey != s.Hotkey) ApplyHotkey(showError: true);
                    ApplyStartup();
                    if (old.PipelineDiffers(s) && !_paused)
                    {
                        // Restarting waits for ffmpeg and the audio devices to close; keep that off the UI thread.
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            try { _recorder.Restart(s); }
                            catch (Exception ex) { Log.Write("Restart after settings change failed: " + ex); }
                        });
                    }
                    UpdateStatus(_recorder.Status);
                    StatusChanged?.Invoke(_recorder.Status);
                }
                catch (Exception ex) { Log.Write("Applying settings failed: " + ex); }
            }, null);
        }

        public void RestartForUpdate()
        {
            Updater.LaunchNew(AppDomain.CurrentDomain.BaseDirectory);
            _ui.Post(_ => ExitThread(), null);
        }

        public void SaveClipNow() => _ui.Post(_ => SaveClip(), null);

        void IAppHost.TogglePause() { if (OnTrayThread) TogglePause(); else _ui.Send(_ => TogglePause(), null); }

        readonly int _trayThreadId = Thread.CurrentThread.ManagedThreadId;
        bool OnTrayThread => Thread.CurrentThread.ManagedThreadId == _trayThreadId;

        protected override void ExitThreadCore()
        {
            try { var w = _window; if (w != null && w.IsHandleCreated) w.BeginInvoke((Action)w.Close); } catch { }
            try { _deviceWatcher?.Dispose(); } catch { }
            _hotkey.Dispose();
            _recorder.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            base.ExitThreadCore();
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public static Icon MakeIcon(Color dot)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var pen = new Pen(Color.White, 3)) g.DrawEllipse(pen, 2, 2, 27, 27);
                    using (var b = new SolidBrush(dot)) g.FillEllipse(b, 8, 8, 16, 16);
                }
                var h = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return icon;
            }
        }

        /// <summary>Fires when the default playback or recording device changes (e.g. headset plugged in).</summary>
        sealed class DeviceWatcher : IMMNotificationClient, IDisposable
        {
            readonly MMDeviceEnumerator _en = new MMDeviceEnumerator();
            readonly Action _changed;
            public DeviceWatcher(Action changed) { _changed = changed; _en.RegisterEndpointNotificationCallback(this); }
            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id)
            {
                if (role == Role.Multimedia || role == Role.Console) _changed();
            }
            public void OnDeviceStateChanged(string id, DeviceState s) { }
            public void OnDeviceAdded(string id) { }
            public void OnDeviceRemoved(string id) { }
            public void OnPropertyValueChanged(string id, PropertyKey key) { }
            public void Dispose() { try { _en.UnregisterEndpointNotificationCallback(this); } catch { } _en.Dispose(); }
        }
    }
}
