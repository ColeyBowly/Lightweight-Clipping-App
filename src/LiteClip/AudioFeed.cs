using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LiteClip
{
    /// <summary>
    /// Captures one WASAPI endpoint (system loopback or a microphone) and streams raw PCM
    /// into a named pipe that ffmpeg reads as an input.
    ///
    /// The stream is kept locked to the wall clock: sample N of the stream always corresponds to
    /// time startTime + N / sampleRate. Gaps (e.g. loopback delivers nothing while the PC is silent)
    /// are filled with silence and excess data is dropped, so audio and video stay in sync for hours.
    /// </summary>
    public sealed class AudioFeed : IDisposable
    {
        public string PipeName { get; }
        public string PipePath => @"\\.\pipe\" + PipeName;
        public WaveFormat Format { get; private set; }
        public string Name { get; }

        readonly bool _loopback;
        readonly string _deviceId;
        IWaveIn _capture;
        WasapiOut _silencePlayer; // keeps the loopback stream flowing while nothing is playing
        NamedPipeServerStream _pipe;
        Thread _pump;
        volatile bool _stop;

        /// <summary>
        /// Raised (once) when the feed can't continue: Windows ended the audio stream, which happens when the PC
        /// sleeps, or the stream fell so far behind the clock that padding it would stall the video.
        /// </summary>
        public event Action<string> Failed;
        int _failed;
        const double MaxGapSeconds = 5;

        void Fail(string why)
        {
            if (_stop || Interlocked.Exchange(ref _failed, 1) != 0) return;
            Log.Write($"Audio[{Name}] {why}");
            Failed?.Invoke(why);
        }

        readonly object _bufLock = new object();
        byte[] _buf = new byte[1 << 20];
        int _bufLen;
        bool _connected;

        public AudioFeed(string name, bool loopback, string deviceId)
        {
            Name = name;
            _loopback = loopback;
            _deviceId = deviceId;
            PipeName = "liteclip_" + name + "_" + Process.GetCurrentProcess().Id + "_" + Environment.TickCount;
        }

        /// <summary>ffmpeg raw demuxer format name for the capture format.</summary>
        public string FfmpegSampleFormat
        {
            get
            {
                var f = Format;
                bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat ||
                               (f is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
                if (isFloat) return f.BitsPerSample == 64 ? "f64le" : "f32le";
                switch (f.BitsPerSample)
                {
                    case 16: return "s16le";
                    case 24: return "s24le";
                    case 32: return "s32le";
                    default: return "u8";
                }
            }
        }

        /// <summary>Opens the device and the pipe. Call before launching ffmpeg.</summary>
        public void Open()
        {
            var enumerator = new MMDeviceEnumerator();
            MMDevice device;
            if (_loopback)
                device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            else if (!string.IsNullOrEmpty(_deviceId))
            {
                try { device = enumerator.GetDevice(_deviceId); }
                catch { device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console); }
            }
            else
                device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);

            Log.Write($"Audio[{Name}] device: {device.FriendlyName}");

            if (_loopback)
            {
                var cap = new WasapiLoopbackCapture(device);
                _capture = cap;
                Format = cap.WaveFormat;
                try
                {
                    _silencePlayer = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
                    _silencePlayer.Init(new SilenceProvider(Format));
                    _silencePlayer.Play();
                }
                catch (Exception ex)
                {
                    Log.Write($"Audio[{Name}] silence keep-alive failed (gaps will be padded instead): {ex.Message}");
                    _silencePlayer?.Dispose();
                    _silencePlayer = null;
                }
            }
            else
            {
                var cap = new WasapiCapture(device, true, 20);
                _capture = cap;
                Format = cap.WaveFormat;
            }
            Log.Write($"Audio[{Name}] format: {Format.SampleRate} Hz, {Format.Channels} ch, {Format.BitsPerSample} bit, {FfmpegSampleFormat}");

            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += (s, e) => { if (e.Exception != null) Fail("stopped: " + e.Exception.Message.Trim()); };

            _pipe = new NamedPipeServerStream(PipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 1 << 20);
        }

        /// <summary>Starts capturing; the stream's sample 0 corresponds to <paramref name="clock"/>'s zero.</summary>
        public void Start(Stopwatch clock)
        {
            _capture.StartRecording();
            _pump = new Thread(() => PumpLoop(clock)) { IsBackground = true, Name = "AudioPump-" + Name, Priority = ThreadPriority.AboveNormal };
            _pump.Start();
        }

        void OnData(object sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0) return;
            lock (_bufLock)
            {
                if (!_connected) return; // ffmpeg is not reading yet; the pump fills silence up to "now" on connect
                if (_bufLen + e.BytesRecorded > _buf.Length)
                {
                    // ffmpeg is stalled; drop the oldest data rather than growing forever.
                    int keep = Math.Max(0, _buf.Length - e.BytesRecorded);
                    Buffer.BlockCopy(_buf, _bufLen - Math.Min(_bufLen, keep), _buf, 0, Math.Min(_bufLen, keep));
                    _bufLen = Math.Min(_bufLen, keep);
                }
                Buffer.BlockCopy(e.Buffer, 0, _buf, _bufLen, Math.Min(e.BytesRecorded, _buf.Length - _bufLen));
                _bufLen += Math.Min(e.BytesRecorded, _buf.Length - _bufLen);
            }
        }

        void PumpLoop(Stopwatch clock)
        {
            try
            {
                var ar = _pipe.BeginWaitForConnection(null, null);
                while (!ar.AsyncWaitHandle.WaitOne(100)) if (_stop) return;
                _pipe.EndWaitForConnection(ar);
                lock (_bufLock) { _connected = true; _bufLen = 0; }
                Log.Write($"Audio[{Name}] ffmpeg connected");

                int block = Format.BlockAlign;
                double bytesPerSec = Format.AverageBytesPerSecond;
                long written = 0;
                long lowWater = (long)(bytesPerSec * 0.08);   // pad silence if we fall 80 ms behind
                long highWater = (long)(bytesPerSec * 0.25);  // drop data if we get 250 ms ahead
                var chunk = new byte[1 << 20];
                var zeros = new byte[1 << 16];

                while (!_stop)
                {
                    long target = (long)(clock.Elapsed.TotalSeconds * bytesPerSec) / block * block;
                    if (target - written > bytesPerSec * MaxGapSeconds && written > 0) { Fail("fell behind the clock (did the PC sleep?)"); return; }
                    int n;
                    lock (_bufLock)
                    {
                        n = _bufLen;
                        Buffer.BlockCopy(_buf, 0, chunk, 0, n);
                        _bufLen = 0;
                    }
                    n = n / block * block;

                    if (written + n > target + highWater)
                    {
                        long allowed = Math.Max(0, target - written);
                        allowed = allowed / block * block;
                        if (n > allowed) n = (int)allowed;
                    }
                    if (n > 0) { _pipe.Write(chunk, 0, n); written += n; }

                    if (written < target - lowWater)
                    {
                        long pad = (target - (long)(bytesPerSec * 0.03)) - written; // leave 30 ms headroom for late data
                        pad = pad / block * block;
                        while (pad > 0)
                        {
                            int p = (int)Math.Min(pad, zeros.Length / block * block);
                            _pipe.Write(zeros, 0, p);
                            written += p; pad -= p;
                        }
                    }
                    Thread.Sleep(10);
                }
            }
            catch (IOException) { /* ffmpeg exited, pipe broken */ }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { Log.Write($"Audio[{Name}] pump error: {ex}"); }
        }

        public void Dispose()
        {
            _stop = true;
            try { _capture?.StopRecording(); } catch { }
            try { _silencePlayer?.Stop(); } catch { }
            try { _pump?.Join(500); } catch { }
            try { _capture?.Dispose(); } catch { }
            try { _silencePlayer?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
        }
    }
}
