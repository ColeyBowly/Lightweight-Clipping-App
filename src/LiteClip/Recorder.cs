using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LiteClip
{
    /// <summary>
    /// Runs the always-on replay buffer: one ffmpeg process that captures the screen on the GPU
    /// (Windows Graphics Capture or Desktop Duplication), encodes on the GPU (NVENC/AMF/Quick Sync, CPU as a fallback), and writes a ring of
    /// short MPEG-TS segments to disk. Saving a clip stitches the newest segments into an MP4.
    /// </summary>
    public sealed class Recorder : IDisposable
    {
        public const double SegmentSeconds = 2.0;

        public event Action<string> StatusChanged;
        public bool IsRunning => _proc != null && !_proc.HasExited;
        public string Status { get; private set; } = "Stopped";

        readonly object _lock = new object();
        Settings _settings;
        Process _proc;
        AudioFeed _system, _mic;
        bool _wantRunning;
        int _quickFailures;
        bool _useDdaFallback;
        EncoderChoice _encoder = EncoderChoice.Nvidia;
        readonly HashSet<EncoderChoice> _badEncoders = new HashSet<EncoderChoice>();
        public EncoderChoice ActiveEncoder => _encoder;
        DateTime _startedAt;
        Timer _restartTimer;
        Timer _confirmTimer;
        Timer _healthTimer;
        DateTime _lastHealthCheck, _lastRecovery = DateTime.MinValue;
        Stopwatch _runClock;
        DateTime _runStartUtc;
        static string BufferRoot => Path.Combine(Settings.LocalDir, "buffer");
        string _bufferDir = Path.Combine(BufferRoot, "run");

        public static string FfmpegPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");

        public void Start(Settings s)
        {
            lock (_lock)
            {
                _settings = s.Clone();
                _wantRunning = true;
                _quickFailures = 0;
                _useDdaFallback = false;
                StartProcess();
                _lastHealthCheck = DateTime.UtcNow;
                _healthTimer?.Dispose();
                _healthTimer = new Timer(_ => CheckForSleep(), null, HealthIntervalMs, HealthIntervalMs);
            }
        }

        const int HealthIntervalMs = 5000;

        /// <summary>
        /// A 5-second timer that fires much later than that means the PC was asleep. Sleep ends the audio
        /// stream and shifts the system clock, so capture has to start fresh.
        /// </summary>
        void CheckForSleep()
        {
            var now = DateTime.UtcNow;
            var gap = now - _lastHealthCheck;
            _lastHealthCheck = now;
            if (gap.TotalMilliseconds > HealthIntervalMs + 15000) Recover($"PC was asleep for {gap.TotalMinutes:0.0} min");
        }

        /// <summary>Restarts capture shortly, unless a restart is already on its way.</summary>
        void Recover(string why)
        {
            // Off this thread: it may be an audio thread, which the restart waits for.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_lock)
                {
                    if (!_wantRunning || _proc == null) return;
                    // Two causes for one sleep arrive close together. A device that keeps failing is retried slowly.
                    bool recent = (DateTime.UtcNow - _lastRecovery).TotalSeconds < 60;
                    _lastRecovery = DateTime.UtcNow;
                    Log.Write($"Restarting capture: {why}");
                    KillProcess();
                    SetStatus("Restarting capture...");
                    ScheduleRestart(recent ? 30000 : 2000);
                }
            });
        }

        public void Stop()
        {
            lock (_lock)
            {
                _wantRunning = false;
                _restartTimer?.Dispose(); _restartTimer = null;
                _confirmTimer?.Dispose(); _confirmTimer = null;
                _healthTimer?.Dispose(); _healthTimer = null;
                KillProcess();
                SetStatus("Paused");
            }
        }

        public void Restart(Settings s)
        {
            Log.Write("Restarting capture with new settings");
            lock (_lock) { KillProcess(); }
            Start(s);
        }

        void SetStatus(string s)
        {
            Status = s;
            Log.Write("Status: " + s);
            try { StatusChanged?.Invoke(s); } catch { }
        }

        bool UseWgc => _settings.Capture == CaptureMethod.WindowsGraphicsCapture ||
                       (_settings.Capture == CaptureMethod.Auto && !_useDdaFallback);

        void StartProcess()
        {
            if (!File.Exists(FfmpegPath))
            {
                SetStatus("ffmpeg.exe is missing next to LiteClip.exe");
                return;
            }
            try
            {
                // Fresh folder per capture run, so segments from another process can never get mixed in.
                CleanBufferRoot();
                _bufferDir = Path.Combine(BufferRoot, "run" + DateTime.Now.ToString("HHmmssfff"));
                Directory.CreateDirectory(_bufferDir);

                long skew = ClockSkewMicros();
                _encoder = Encoders.Resolve(_settings.Encoder, _badEncoders);
                var clock = Stopwatch.StartNew();
                // ffmpeg's wall clock can disagree with .NET's (seen: ~11 minutes on one PC), so convert
                // our start time into ffmpeg's clock before stamping video frames with it.
                long t0Micros = UnixMicrosNow() + skew;
                // Small correction: RTCTIME at t0 should equal pipe sample 0.
                _system = null; _mic = null;
                if (_settings.RecordSystemAudio)
                {
                    try { _system = new AudioFeed("system", true, null); _system.Open(); }
                    catch (Exception ex) { Log.Write("System audio unavailable: " + ex.Message); _system?.Dispose(); _system = null; }
                }
                if (_settings.Mic != MicMode.Off)
                {
                    try { _mic = new AudioFeed("mic", false, _settings.MicDeviceId); _mic.Open(); }
                    catch (Exception ex) { Log.Write("Microphone unavailable: " + ex.Message); _mic?.Dispose(); _mic = null; }
                }

                foreach (var feed in new[] { _system, _mic })
                {
                    if (feed == null) continue;
                    var f = feed;
                    f.Failed += why => { if (f == _system || f == _mic) Recover($"{f.Name} audio {why}"); };
                }
                _runClock = clock;
                _runStartUtc = DateTime.UtcNow - clock.Elapsed;

                string args = BuildArgs(t0Micros);
                Log.Write("ffmpeg " + args);

                var psi = new ProcessStartInfo(FfmpegPath, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = _bufferDir,
                };
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                var errTail = new Queue<string>();
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    Log.Write("[ffmpeg] " + e.Data);
                    lock (errTail) { errTail.Enqueue(e.Data); while (errTail.Count > 20) errTail.Dequeue(); }
                };
                p.OutputDataReceived += (s, e) => { };
                p.Exited += (s, e) => OnExited(p, errTail);
                p.Start();
                ChildProcesses.Adopt(p);
                try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                _proc = p;
                _startedAt = DateTime.UtcNow;

                _system?.Start(clock);
                _mic?.Start(clock);
                _ = clock; // t0 captured above
                SetStatus("Starting capture...");
                // Only report "Recording" once ffmpeg has actually written video to the buffer.
                var started = p;
                string recText = $"Recording ({(UseWgc ? "WGC" : "DDA")}, {DescribeRes()} @ {_settings.Fps} fps, {Encoders.Label(_encoder)})";
                _confirmTimer?.Dispose();
                int checks = 0;
                Timer t = null;
                t = new Timer(_ =>
                {
                    lock (_lock)
                    {
                        if (_proc != started || started.HasExited) { t.Dispose(); return; }
                        bool hasData = false;
                        try { hasData = new DirectoryInfo(_bufferDir).GetFiles("seg*.ts").Any(f => f.Length > 0); } catch { }
                        if (hasData) { t.Dispose(); _quickFailures = 0; SetStatus(recText); }
                        else if (++checks == 20) SetStatus("Starting capture... (no video yet, see log)");
                    }
                }, null, Timeout.Infinite, Timeout.Infinite);
                _confirmTimer = t;
                t.Change(500, 500);
            }
            catch (Exception ex)
            {
                Log.Write("Failed to start recorder: " + ex);
                SetStatus("Failed to start: " + ex.Message);
                ScheduleRestart(5000);
            }
        }

        static void CleanBufferRoot()
        {
            try
            {
                Directory.CreateDirectory(BufferRoot);
                foreach (var f in Directory.GetFiles(BufferRoot)) { try { File.Delete(f); } catch { } } // old flat layout
                foreach (var d in Directory.GetDirectories(BufferRoot)) { try { Directory.Delete(d, true); } catch { } }
            }
            catch { }
        }

        string DescribeRes() => EffectiveHeight > 0 ? EffectiveHeight + "p" : "native";

        /// <summary>Requested output height; CPU encoding is capped at 1080p to keep it usable.</summary>
        int EffectiveHeight =>
            _encoder == EncoderChoice.Cpu && (_settings.OutputHeight <= 0 || _settings.OutputHeight > 1080) ? 1080 : _settings.OutputHeight;

        /// <summary>
        /// Measures (ffmpeg's RTCTIME) minus (.NET's UtcNow) in microseconds by having ffmpeg print the
        /// wall-clock time of frames produced in real time. Line delivery only adds latency, so the
        /// largest (pts - arrival) is the closest estimate.
        /// </summary>
        static long ClockSkewMicros()
        {
            long best = long.MinValue;
            int samples = 0;
            try
            {
                var psi = new ProcessStartInfo(FfmpegPath,
                    "-hide_banner -nostdin -f lavfi -i \"nullsrc=s=16x16:r=50:d=0.8,realtime\" -vf \"settb=1/1000000,setpts=RTCTIME,showinfo\" -f null -")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                };
                var rx = new System.Text.RegularExpressions.Regex(@"\bpts:\s*(\d{10,})");
                using (var p = new Process { StartInfo = psi })
                {
                    p.ErrorDataReceived += (o, e) =>
                    {
                        if (e.Data == null) return;
                        long arrival = UnixMicrosNow();
                        var m = rx.Match(e.Data);
                        if (m.Success && long.TryParse(m.Groups[1].Value, out long pts))
                        {
                            long d = pts - arrival;
                            lock (rx) { if (d > best) best = d; samples++; }
                        }
                    };
                    p.Start();
                    p.BeginErrorReadLine();
                    p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } }
                    p.WaitForExit();
                }
            }
            catch (Exception ex) { Log.Write("Clock check failed: " + ex.Message); }
            if (samples >= 3)
            {
                Log.Write($"ffmpeg clock offset: {best / 1000.0:0.0} ms ({samples} samples)");
                return best;
            }
            Log.Write("ffmpeg clock offset: couldn't measure, assuming 0");
            return 0;
        }

        static long UnixMicrosNow() =>
            (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks / 10;

        string BuildArgs(long t0)
        {
            var s = _settings;
            var inv = CultureInfo.InvariantCulture;
            var a = new StringBuilder();
            a.Append("-hide_banner -loglevel warning -y ");

            int inputIndex = 0;
            int sysIdx = -1, micIdx = -1;
            foreach (var feed in new[] { _system, _mic })
            {
                if (feed == null) continue;
                a.Append($"-f {feed.FfmpegSampleFormat} -ar {feed.Format.SampleRate} -ac {feed.Format.Channels} -i \"{feed.PipePath}\" ");
                if (feed == _system) sysIdx = inputIndex; else micIdx = inputIndex;
                inputIndex++;
            }

            // ---- video graph (stays on the GPU end to end) ----
            string src;
            if (UseWgc)
            {
                src = $"gfxcapture=monitor_idx={s.MonitorIndex}:max_framerate={s.Fps}:capture_cursor={(s.CaptureCursor ? 1 : 0)}";
                var size = TargetSize();
                if (size.HasValue) src += $":width={size.Value.w}:height={size.Value.h}:resize_mode=scale_aspect";
            }
            else
            {
                // Desktop Duplication has no GPU scaler in ffmpeg, so it records at native resolution
                // (the CPU path scales after downloading the frames).
                src = $"ddagrab=output_idx={s.MonitorIndex}:framerate={s.Fps}:draw_mouse={(s.CaptureCursor ? 1 : 0)}";
            }
            string tail = Encoders.CaptureFilterTail(_encoder);
            if (_encoder == EncoderChoice.Cpu && !UseWgc && TargetSize().HasValue) tail += $",scale=-2:{TargetSize().Value.h}";
            // Read the wall clock once, on the first frame, to line video up with the audio pipes. After that
            // follow the capture source's own timestamps, which run on the same steady clock (QPC) as the audio.
            // Stamping every frame with the wall clock made clips stutter: when Windows corrects the time (after
            // sleep, for example), video gets ahead of audio and ffmpeg holds capture back until audio catches up.
            var graph = new List<string>
            {
                $"{src},settb=1/1000000,setpts={VideoClock(t0)},fps={s.Fps}{tail}[v]"
            };

            string aSys = null, aMic = null;
            if (sysIdx >= 0)
            {
                graph.Add($"[{sysIdx}:a]asetpts=N/SR/TB,aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[asys]");
                aSys = "[asys]";
            }
            if (micIdx >= 0)
            {
                graph.Add($"[{micIdx}:a]asetpts=N/SR/TB,aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[amic]");
                aMic = "[amic]";
            }
            var audioMaps = new List<string>();
            if (aSys != null && aMic != null && s.Mic == MicMode.Mixed)
            {
                graph.Add($"{aSys}{aMic}amix=inputs=2:duration=longest:normalize=0[amix]");
                audioMaps.Add("[amix]");
            }
            else
            {
                if (aSys != null) audioMaps.Add(aSys);
                if (aMic != null) audioMaps.Add(aMic);
            }

            // The video source gets its own filter graph. If it shares a graph with the audio inputs,
            // ffmpeg only polls the capture source when audio arrives, which drops the frame rate to ~6 fps.
            a.Append("-filter_complex \"").Append(graph[0]).Append("\" ");
            if (graph.Count > 1) a.Append("-filter_complex \"").Append(string.Join(";", graph.Skip(1))).Append("\" ");
            a.Append("-map \"[v]\" ");
            foreach (var m in audioMaps) a.Append($"-map \"{m}\" ");

            a.Append(Encoders.CaptureArgs(_encoder, s)).Append(' ');
            if (audioMaps.Count > 0) a.Append("-c:a aac -b:a 160k ");

            int wrap = (int)Math.Ceiling(s.ClipSeconds / SegmentSeconds) + 4;
            a.Append($"-f segment -segment_time {SegmentSeconds.ToString(inv)} -segment_wrap {wrap} -segment_format mpegts -reset_timestamps 0 ");
            a.Append($"\"{Path.Combine(_bufferDir, "seg%04d.ts")}\"");
            return a.ToString();
        }

        public static string VideoClock(long t0) => $"PTS-STARTPTS+if(N\\,ld(0)\\,st(0\\,RTCTIME-{t0}))";

        (int w, int h)? TargetSize()
        {
            if (EffectiveHeight <= 0) return null;
            try
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                var scr = _settings.MonitorIndex < screens.Length ? screens[_settings.MonitorIndex] : System.Windows.Forms.Screen.PrimaryScreen;
                int nh = scr.Bounds.Height, nw = scr.Bounds.Width;
                if (EffectiveHeight >= nh) return null; // never upscale
                int h = EffectiveHeight / 2 * 2;
                int w = (int)Math.Round(h * (double)nw / nh / 2.0) * 2;
                return (w, h);
            }
            catch { return null; }
        }

        void OnExited(Process p, Queue<string> errTail)
        {
            lock (_lock)
            {
                if (p != _proc) return; // a process we already replaced
                int code = -1; try { code = p.ExitCode; } catch { }
                string tail; lock (errTail) tail = string.Join(" | ", errTail);
                Log.Write($"ffmpeg exited with code {code}: {tail}");
                DisposeFeeds();
                _proc = null;
                if (!_wantRunning) return;

                bool quick = (DateTime.UtcNow - _startedAt).TotalSeconds < 10 || !Status.StartsWith("Recording");
                if (quick) _quickFailures++; else _quickFailures = 0;

                bool captureError = tail.IndexOf("gfxcapture", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    tail.IndexOf("Graphics", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    tail.IndexOf("filter", StringComparison.OrdinalIgnoreCase) >= 0;
                if (quick && captureError && _settings.Capture == CaptureMethod.Auto && !_useDdaFallback && _quickFailures >= 2)
                {
                    Log.Write("Windows Graphics Capture keeps failing, falling back to Desktop Duplication.");
                    _useDdaFallback = true;
                    _quickFailures = 0;
                }
                if (quick && _encoder != EncoderChoice.Cpu && Encoders.LooksLikeEncoderError(tail) && _quickFailures >= 2)
                {
                    Log.Write($"{Encoders.Label(_encoder)} keeps failing, trying the next encoder.");
                    _badEncoders.Add(_encoder);
                    _quickFailures = 0;
                }
                string reason = ShortError(tail);
                SetStatus("Capture stopped" + (reason != null ? ": " + reason : "") + ". Retrying...");
                ScheduleRestart(_quickFailures > 3 ? 15000 : 3000);
            }
        }

        static string ShortError(string tail)
        {
            if (string.IsNullOrEmpty(tail)) return null;
            if (Encoders.LooksLikeEncoderError(tail)) return "video encoder error (see log)";
            var parts = tail.Split('|');
            var last = parts[parts.Length - 1].Trim();
            return last.Length > 80 ? last.Substring(0, 80) + "..." : last;
        }

        void ScheduleRestart(int ms)
        {
            _restartTimer?.Dispose();
            _restartTimer = new Timer(_ =>
            {
                lock (_lock)
                {
                    if (!_wantRunning || IsRunning) return;
                    StartProcess();
                }
            }, null, ms, Timeout.Infinite);
        }

        void KillProcess()
        {
            var p = _proc;
            _proc = null;
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        try { p.StandardInput.Write("q"); p.StandardInput.Flush(); } catch { }
                        if (!p.WaitForExit(1500)) p.Kill();
                    }
                }
                catch { }
                try { p.Dispose(); } catch { }
            }
            DisposeFeeds();
        }

        void DisposeFeeds()
        {
            _system?.Dispose(); _system = null;
            _mic?.Dispose(); _mic = null;
        }

        /// <summary>Saves the last N seconds to an MP4. Returns the output path.</summary>
        public sealed class SaveResult { public string Path; public string Warning; }

        static string LastLine(string err)
        {
            var lines = (err ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return lines.Count > 0 ? lines[lines.Count - 1] : "unknown error";
        }

        public Task<SaveResult> SaveClipAsync(Settings s, string subfolder = null)
        {
            // Snapshot the segment list right now, before the ring overwrites anything.
            List<string> files;
            lock (_lock)
            {
                if (!Directory.Exists(_bufferDir)) throw new InvalidOperationException("Nothing recorded yet.");
                files = new DirectoryInfo(_bufferDir).GetFiles("seg*.ts")
                    .Where(f => f.Length > 0)
                    .OrderBy(f => f.LastWriteTimeUtc)
                    .Select(f => f.FullName).ToList();
            }
            if (files.Count == 0) throw new InvalidOperationException("Nothing recorded yet.");
            var clock = _runClock;
            if (clock != null)
                Log.Write($"Saving: capture has run {clock.Elapsed.TotalHours:0.0} h, system clock moved {(DateTime.UtcNow - _runStartUtc - clock.Elapsed).TotalMilliseconds:0} ms since it started");

            int need = (int)Math.Ceiling(s.ClipSeconds / SegmentSeconds) + 1;
            if (files.Count > need) files = files.Skip(files.Count - need).ToList();

            return Task.Run(() =>
            {
                string dir = string.IsNullOrEmpty(subfolder) ? s.OutputFolder : Path.Combine(s.OutputFolder, subfolder);
                Directory.CreateDirectory(dir);
                string outPath = Path.Combine(dir, (subfolder ?? "Clip") + " " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".mp4");
                string tmpDir = Path.Combine(Settings.LocalDir, "save");
                Directory.CreateDirectory(tmpDir);
                string tmp = Path.Combine(tmpDir, "joined_" + Environment.TickCount + ".ts");
                string warning = null;
                try
                {
                    // Copy the segments out first (MPEG-TS can be byte-concatenated), so ffmpeg's ring
                    // buffer can keep overwriting while we remux.
                    using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        foreach (var f in files)
                        {
                            try
                            {
                                using (var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
                                    src.CopyTo(dst);
                            }
                            catch (Exception ex) { Log.Write("Skipping segment " + f + ": " + ex.Message); }
                        }
                    }

                    string tag = s.Codec == VideoCodec.HEVC ? "-tag:v hvc1 " : "";
                    string trim = $"-sseof -{s.ClipSeconds} ";
                    // Try the full clip first; if the audio in the buffer is unusable, still save the video.
                    var attempts = new[]
                    {
                        (trim, "-map 0", false),
                        ("", "-map 0", false),
                        (trim, "-map 0:v", true),
                        ("", "-map 0:v", true),
                    };
                    string lastErr = null;
                    bool ok = false, videoOnly = false;
                    foreach (var (ss, map, vOnly) in attempts)
                    {
                        string args = $"-loglevel error {ss}-i \"{tmp}\" {map} -c copy {tag}-movflags +faststart \"{outPath}\"";
                        if (Ffmpeg.Run(args, out string err, timeoutMs: 120000) && new FileInfo(outPath).Length > 0) { ok = true; videoOnly = vOnly; break; }
                        Log.Write($"Save attempt failed ({ss}{map}): {err}");
                        lastErr = err;
                        try { File.Delete(outPath); } catch { }
                    }
                    if (!ok) throw new Exception("ffmpeg couldn't write the clip: " + LastLine(lastErr));
                    if (videoOnly) warning = "Saved without sound: the audio in the replay buffer was unreadable. Details are in the log.";
                    Log.Write("Saved clip " + outPath + (warning != null ? " (video only)" : ""));
                    return new SaveResult { Path = outPath, Warning = warning };
                }
                finally
                {
                    try { File.Delete(tmp); } catch { }
                }
            });
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
