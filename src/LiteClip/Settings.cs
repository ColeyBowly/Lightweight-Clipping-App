using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace LiteClip
{
    public enum MicMode { Off, Mixed, SeparateTrack }
    public enum CaptureMethod { Auto, WindowsGraphicsCapture, DesktopDuplication }
    public enum VideoCodec { H264, HEVC }
    public enum EncoderEffort { Light, Balanced, Quality }

    /// <summary>
    /// User settings, stored as simple key=value lines in %APPDATA%\LiteClip\settings.ini.
    /// </summary>
    public class Settings
    {
        public int ClipSeconds = 60;
        public int Fps = 60;
        /// <summary>Output height in pixels. 0 = native resolution.</summary>
        public int OutputHeight = 0;
        public int BitrateMbps = 40;
        public VideoCodec Codec = VideoCodec.H264;
        /// <summary>How hard NVENC works per frame. Light = fastest preset, lowest encoder load.</summary>
        public EncoderEffort Effort = EncoderEffort.Light;
        public EncoderChoice Encoder = EncoderChoice.Auto;
        public int MonitorIndex = 0;
        public CaptureMethod Capture = CaptureMethod.Auto;
        public bool CaptureCursor = true;
        public bool RecordSystemAudio = true;
        public MicMode Mic = MicMode.Off; // off by default: never record someone's mic without them choosing to
        /// <summary>Mic device id, empty = Windows default communications/console mic.</summary>
        public string MicDeviceId = "";
        public string Hotkey = "Alt+F10";
        public string OutputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Clips");
        public bool StartWithWindows = false;
        public bool PlaySoundOnSave = true;
        /// <summary>Save clips into a subfolder named after the game in the foreground.</summary>
        public bool OrganizeByGame = true;

        public static string AppDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiteClip");
        public static string LocalDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteClip");
        public static string FilePath => Path.Combine(AppDataDir, "settings.ini");

        public Settings Clone() => (Settings)MemberwiseClone();

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                var fields = new Dictionary<string, FieldInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance)) fields[f.Name] = f;
                foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line.Substring(0, eq).Trim();
                    var val = line.Substring(eq + 1).Trim();
                    if (!fields.TryGetValue(key, out var fi)) continue;
                    try
                    {
                        object v;
                        if (fi.FieldType == typeof(string)) v = val;
                        else if (fi.FieldType == typeof(int)) v = int.Parse(val, CultureInfo.InvariantCulture);
                        else if (fi.FieldType == typeof(bool)) v = bool.Parse(val);
                        else if (fi.FieldType.IsEnum) v = Enum.Parse(fi.FieldType, val, true);
                        else continue;
                        fi.SetValue(s, v);
                    }
                    catch { /* ignore bad values, keep default */ }
                }
            }
            catch (Exception ex) { Log.Write("Failed to load settings: " + ex.Message); }
            s.Sanitize();
            return s;
        }

        public void Sanitize()
        {
            ClipSeconds = Math.Max(5, Math.Min(600, ClipSeconds));
            Fps = Math.Max(10, Math.Min(240, Fps));
            BitrateMbps = Math.Max(2, Math.Min(200, BitrateMbps));
            if (OutputHeight < 0) OutputHeight = 0;
            if (MonitorIndex < 0) MonitorIndex = 0;
            if (string.IsNullOrWhiteSpace(Hotkey)) Hotkey = "Alt+F10";
            if (string.IsNullOrWhiteSpace(OutputFolder))
                OutputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Clips");
            if (MicDeviceId == null) MicDeviceId = "";
        }

        public void Save()
        {
            Directory.CreateDirectory(AppDataDir);
            var sb = new StringBuilder();
            sb.AppendLine("# LiteClip settings. Edit from the tray menu > Settings, or by hand while LiteClip is closed.");
            foreach (var f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                var v = f.GetValue(this);
                sb.Append(f.Name).Append('=').AppendLine(Convert.ToString(v, CultureInfo.InvariantCulture));
            }
            File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
        }

        /// <summary>True when the change requires restarting the capture pipeline.</summary>
        public bool PipelineDiffers(Settings o) =>
            ClipSeconds != o.ClipSeconds || Fps != o.Fps || OutputHeight != o.OutputHeight ||
            BitrateMbps != o.BitrateMbps || Codec != o.Codec || Effort != o.Effort || Encoder != o.Encoder || MonitorIndex != o.MonitorIndex ||
            Capture != o.Capture || CaptureCursor != o.CaptureCursor || RecordSystemAudio != o.RecordSystemAudio ||
            Mic != o.Mic || MicDeviceId != o.MicDeviceId;
    }

    public static class Log
    {
        static readonly object Lock = new object();
        public static string FilePath => Path.Combine(Settings.LocalDir, "liteclip.log");

        public static void Write(string msg)
        {
            try
            {
                lock (Lock)
                {
                    Directory.CreateDirectory(Settings.LocalDir);
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                    {
                        var old = FilePath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(FilePath, old);
                    }
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + msg + Environment.NewLine);
                }
            }
            catch { }
        }
    }
}
