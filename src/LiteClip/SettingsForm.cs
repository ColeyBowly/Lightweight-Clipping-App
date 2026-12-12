using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using NAudio.CoreAudioApi;

namespace LiteClip
{
    public sealed class SettingsForm : Form
    {
        public Settings Result { get; private set; }

        readonly Settings _s;
        readonly NumericUpDown _clip, _fps, _bitrate;
        readonly ComboBox _res, _codec, _monitor, _capture, _mic, _micDevice;
        readonly CheckBox _cursor, _sysAudio, _startup, _sound;
        readonly TextBox _hotkey, _folder;
        readonly List<string> _micIds = new List<string>();

        static readonly int[] Heights = { 0, 2160, 1440, 1080, 900, 720 };
        static readonly string[] HeightNames = { "Native (no scaling)", "2160p", "1440p", "1080p", "900p", "720p" };

        public SettingsForm(Settings current)
        {
            _s = current.Clone();
            Text = "LiteClip Settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            Icon = TrayApp.MakeIcon(Color.FromArgb(230, 50, 50));
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            var t = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Dock = DockStyle.Fill };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 240));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Controls.Add(t);

            void Row(string label, Control c, Control extra = null)
            {
                t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 10, 3) });
                c.Dock = DockStyle.Fill;
                t.Controls.Add(c);
                if (extra != null) t.Controls.Add(extra); else t.Controls.Add(new Label { AutoSize = true });
            }
            void Header(string text)
            {
                var l = new Label { Text = text, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 12, 0, 4) };
                t.Controls.Add(l);
                t.SetColumnSpan(l, 3);
            }
            ComboBox Combo(IEnumerable<string> items) { var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }; c.Items.AddRange(items.Cast<object>().ToArray()); return c; }

            Header("Replay");
            _clip = new NumericUpDown { Minimum = 5, Maximum = 600, Increment = 15, Value = _s.ClipSeconds };
            Row("Clip length (seconds)", _clip);
            _hotkey = new TextBox { Text = _s.Hotkey, ReadOnly = true, BackColor = SystemColors.Window, Cursor = Cursors.Hand };
            _hotkey.KeyDown += HotkeyKeyDown;
            _hotkey.PreviewKeyDown += (o, e) => e.IsInputKey = true;
            Row("Save clip hotkey", _hotkey, new Label { Text = "click, then press keys", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 7, 3, 3) });
            _folder = new TextBox { Text = _s.OutputFolder };
            var browse = new Button { Text = "Browse...", AutoSize = true };
            browse.Click += (o, e) =>
            {
                using (var d = new FolderBrowserDialog { SelectedPath = _folder.Text })
                    if (d.ShowDialog(this) == DialogResult.OK) _folder.Text = d.SelectedPath;
            };
            Row("Save clips to", _folder, browse);

            Header("Video");
            _res = Combo(HeightNames);
            int ri = Array.IndexOf(Heights, _s.OutputHeight);
            _res.SelectedIndex = ri >= 0 ? ri : 0;
            Row("Resolution", _res);
            _fps = new NumericUpDown { Minimum = 10, Maximum = 240, Value = _s.Fps };
            Row("Frame rate (fps)", _fps);
            _bitrate = new NumericUpDown { Minimum = 2, Maximum = 200, Value = _s.BitrateMbps };
            Row("Bitrate (Mbps)", _bitrate, new Label { Text = "40 is good for 1440p60", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 7, 3, 3) });
            _codec = Combo(new[] { "H.264 (plays everywhere)", "HEVC / H.265 (smaller files)" });
            _codec.SelectedIndex = _s.Codec == VideoCodec.HEVC ? 1 : 0;
            Row("Codec (NVENC)", _codec);
            var screens = Screen.AllScreens;
            _monitor = Combo(screens.Select((sc, i) => $"Monitor {i + 1}: {sc.Bounds.Width}x{sc.Bounds.Height}{(sc.Primary ? " (primary)" : "")}"));
            _monitor.SelectedIndex = Math.Min(_s.MonitorIndex, Math.Max(0, screens.Length - 1));
            Row("Monitor", _monitor);
            _capture = Combo(new[] { "Auto", "Windows Graphics Capture", "Desktop Duplication (native res only)" });
            _capture.SelectedIndex = (int)_s.Capture;
            Row("Capture method", _capture);
            _cursor = new CheckBox { Text = "Show mouse cursor", Checked = _s.CaptureCursor, AutoSize = true };
            Row("", _cursor);

            Header("Audio");
            _sysAudio = new CheckBox { Text = "Record game / desktop audio", Checked = _s.RecordSystemAudio, AutoSize = true };
            Row("", _sysAudio);
            _mic = Combo(new[] { "Off", "On, mixed into game audio", "On, separate audio track" });
            _mic.SelectedIndex = (int)_s.Mic;
            Row("Microphone", _mic);
            _micDevice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            _micDevice.Items.Add("Windows default"); _micIds.Add("");
            try
            {
                foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    _micDevice.Items.Add(d.FriendlyName); _micIds.Add(d.ID);
                }
            }
            catch { }
            int mi = _micIds.IndexOf(_s.MicDeviceId);
            _micDevice.SelectedIndex = mi >= 0 ? mi : 0;
            Row("Mic device", _micDevice);

            Header("General");
            _startup = new CheckBox { Text = "Start with Windows", Checked = _s.StartWithWindows, AutoSize = true };
            Row("", _startup);
            _sound = new CheckBox { Text = "Play a sound when a clip is saved", Checked = _s.PlaySoundOnSave, AutoSize = true };
            Row("", _sound);

            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 14, 0, 0) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            var ok = new Button { Text = "Save", AutoSize = true };
            ok.Click += (o, e) => OnSave();
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            t.Controls.Add(buttons);
            t.SetColumnSpan(buttons, 3);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        void HotkeyKeyDown(object sender, KeyEventArgs e)
        {
            e.SuppressKeyPress = true;
            var key = e.KeyCode;
            if (key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu || key == Keys.LWin || key == Keys.RWin) return;
            var mods = e.Modifiers;
            if ((Control.ModifierKeys & Keys.LWin) != 0) mods |= Keys.LWin;
            _hotkey.Text = GlobalHotkey.Format(mods, key);
        }

        void OnSave()
        {
            _s.ClipSeconds = (int)_clip.Value;
            _s.Hotkey = _hotkey.Text;
            _s.OutputFolder = _folder.Text.Trim();
            _s.OutputHeight = Heights[Math.Max(0, _res.SelectedIndex)];
            _s.Fps = (int)_fps.Value;
            _s.BitrateMbps = (int)_bitrate.Value;
            _s.Codec = _codec.SelectedIndex == 1 ? VideoCodec.HEVC : VideoCodec.H264;
            _s.MonitorIndex = Math.Max(0, _monitor.SelectedIndex);
            _s.Capture = (CaptureMethod)Math.Max(0, _capture.SelectedIndex);
            _s.CaptureCursor = _cursor.Checked;
            _s.RecordSystemAudio = _sysAudio.Checked;
            _s.Mic = (MicMode)Math.Max(0, _mic.SelectedIndex);
            _s.MicDeviceId = _micIds[Math.Max(0, _micDevice.SelectedIndex)];
            _s.StartWithWindows = _startup.Checked;
            _s.PlaySoundOnSave = _sound.Checked;
            _s.Sanitize();

            if (!GlobalHotkey.TryParse(_s.Hotkey, out _, out _))
            {
                MessageBox.Show(this, "That hotkey isn't valid. Click the box and press a key combination.", "LiteClip");
                return;
            }
            Result = _s;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
