using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LiteClip
{
    /// <summary>Helpers for running short ffmpeg jobs (remux, trim, compress, thumbnails).</summary>
    public static class Ffmpeg
    {
        public static string Path => System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");

        /// <summary>Runs ffmpeg and waits. <paramref name="progress"/> gets 0..1 when a duration is known.</summary>
        public static bool Run(string args, out string error, double durationSec = 0, Action<double> progress = null, int timeoutMs = 30 * 60 * 1000)
        {
            var psi = new ProcessStartInfo(Path, "-hide_banner -nostdin -y " + (progress != null ? "-progress pipe:1 -nostats " : "") + args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8,
            };
            var err = new StringBuilder();
            using (var p = new Process { StartInfo = psi })
            {
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (err) { if (err.Length < 64000) err.AppendLine(e.Data); } };
                p.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null || progress == null || durationSec <= 0) return;
                    if (e.Data.StartsWith("out_time_us=") || e.Data.StartsWith("out_time_ms="))
                    {
                        if (long.TryParse(e.Data.Substring(12), out long us) && us > 0)
                            progress(Math.Min(1.0, us / 1e6 / durationSec));
                    }
                };
                p.Start();
                ChildProcesses.Adopt(p);
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } error = "timed out"; return false; }
                p.WaitForExit();
                lock (err) error = err.ToString().Trim();
                return p.ExitCode == 0;
            }
        }

        public sealed class MediaInfo
        {
            public double Duration;
            public int AudioTracks;
            public int Width, Height;
            public double Fps;
            public string VideoCodec = "";
        }

        static readonly Regex DurRx = new Regex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);
        static readonly Regex VideoRx = new Regex(@"Stream #\d+:\d+.*?: Video: (\w+).*?, (\d{2,5})x(\d{2,5})", RegexOptions.Compiled);
        static readonly Regex FpsRx = new Regex(@"([\d.]+) fps", RegexOptions.Compiled);

        /// <summary>Reads basic stream info by parsing `ffmpeg -i` output (we don't ship ffprobe).</summary>
        public static MediaInfo Probe(string file)
        {
            var info = new MediaInfo();
            Run($"-i \"{file}\"", out string text, timeoutMs: 20000); // exits non-zero (no output file), that's expected
            var m = DurRx.Match(text);
            if (m.Success)
                info.Duration = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 +
                                double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            foreach (var line in text.Split('\n'))
            {
                if (!line.Contains("Stream #")) continue;
                if (line.Contains(": Audio:")) info.AudioTracks++;
                var v = VideoRx.Match(line);
                if (v.Success && info.Width == 0)
                {
                    info.VideoCodec = v.Groups[1].Value;
                    info.Width = int.Parse(v.Groups[2].Value);
                    info.Height = int.Parse(v.Groups[3].Value);
                    var f = FpsRx.Match(line);
                    if (f.Success) double.TryParse(f.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out info.Fps);
                }
            }
            return info;
        }

        public static string Sec(double s) => s.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
