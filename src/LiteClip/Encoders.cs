using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteClip
{
    public enum EncoderChoice { Auto, Nvidia, Amd, Intel, Cpu }

    /// <summary>
    /// Picks a video encoder that works on this PC: NVIDIA NVENC, AMD AMF, Intel Quick Sync, or the CPU
    /// (x264) as a last resort. Detection runs a tiny test encode with each hardware encoder once per launch.
    /// </summary>
    public static class Encoders
    {
        static readonly object Lock = new object();
        static List<EncoderChoice> _available;

        public static readonly EncoderChoice[] HardwareOrder = { EncoderChoice.Nvidia, EncoderChoice.Amd, EncoderChoice.Intel };

        public static string Label(EncoderChoice e)
        {
            switch (e)
            {
                case EncoderChoice.Nvidia: return "NVIDIA NVENC";
                case EncoderChoice.Amd: return "AMD AMF";
                case EncoderChoice.Intel: return "Intel Quick Sync";
                case EncoderChoice.Cpu: return "CPU (x264)";
                default: return "Automatic";
            }
        }

        static string H264(EncoderChoice e) =>
            e == EncoderChoice.Nvidia ? "h264_nvenc" : e == EncoderChoice.Amd ? "h264_amf" : e == EncoderChoice.Intel ? "h264_qsv" : "libx264";

        static string Hevc(EncoderChoice e) =>
            e == EncoderChoice.Nvidia ? "hevc_nvenc" : e == EncoderChoice.Amd ? "hevc_amf" : e == EncoderChoice.Intel ? "hevc_qsv" : "libx264"; // HEVC on CPU is too slow for live capture

        public static string CodecName(EncoderChoice e, bool hevc) => hevc ? Hevc(e) : H264(e);

        /// <summary>Hardware encoders that passed a test encode (in preference order). Always ends with Cpu.</summary>
        public static List<EncoderChoice> Available()
        {
            lock (Lock)
            {
                if (_available != null) return _available;
                var list = new List<EncoderChoice>();
                foreach (var e in HardwareOrder)
                {
                    string pre = e == EncoderChoice.Intel ? "-pix_fmt nv12 " : "";
                    bool ok = Ffmpeg.Run($"-loglevel error -f lavfi -i color=c=black:s=640x360:r=30:d=0.3 {pre}-c:v {H264(e)} -f null -", out string err, timeoutMs: 15000);
                    Log.Write($"Encoder test {H264(e)}: {(ok ? "works" : "not available")}");
                    if (ok) list.Add(e);
                }
                list.Add(EncoderChoice.Cpu);
                _available = list;
                return list;
            }
        }

        /// <summary>The encoder to use for a setting, skipping ones that already failed this session.</summary>
        public static EncoderChoice Resolve(EncoderChoice wanted, ICollection<EncoderChoice> failed)
        {
            var avail = Available().Where(e => failed == null || !failed.Contains(e) || e == EncoderChoice.Cpu).ToList();
            if (wanted != EncoderChoice.Auto && avail.Contains(wanted)) return wanted;
            return avail[0];
        }

        /// <summary>Best encoder for one-off file jobs (trim, compress).</summary>
        public static EncoderChoice ForFiles(Settings s) => Resolve(s.Encoder, null);

        /// <summary>Filters appended to the capture chain so frames reach the encoder in a format it accepts.</summary>
        public static string CaptureFilterTail(EncoderChoice e)
        {
            switch (e)
            {
                case EncoderChoice.Intel: return ",hwmap=derive_device=qsv,format=qsv";
                case EncoderChoice.Cpu: return ",hwdownload,format=bgra";
                default: return ""; // NVENC and AMF take the D3D11 capture frames directly
            }
        }

        /// <summary>Video encoder arguments for live capture.</summary>
        public static string CaptureArgs(EncoderChoice e, Settings s)
        {
            bool hevc = s.Codec == VideoCodec.HEVC;
            int br = s.BitrateMbps;
            string rate = $"-b:v {br}M -maxrate {br * 3 / 2}M -bufsize {br * 2}M -g {s.Fps}";
            switch (e)
            {
                case EncoderChoice.Nvidia:
                {
                    string preset = s.Effort == EncoderEffort.Quality ? "p6" : s.Effort == EncoderEffort.Balanced ? "p4" : "p1";
                    string extra = s.Effort == EncoderEffort.Light ? "-bf 0 -rc-lookahead 0 " : "";
                    return $"-c:v {CodecName(e, hevc)} -preset {preset} -tune hq {extra}-rc vbr {rate} -forced-idr 1";
                }
                case EncoderChoice.Amd:
                {
                    string q = s.Effort == EncoderEffort.Quality ? "quality" : s.Effort == EncoderEffort.Balanced ? "balanced" : "speed";
                    return $"-c:v {CodecName(e, hevc)} -quality {q} -rc vbr_peak -bf 0 {rate}";
                }
                case EncoderChoice.Intel:
                {
                    string p = s.Effort == EncoderEffort.Quality ? "slow" : s.Effort == EncoderEffort.Balanced ? "medium" : "veryfast";
                    return $"-c:v {CodecName(e, hevc)} -preset {p} {rate}";
                }
                default:
                    return $"-c:v libx264 -preset ultrafast -tune zerolatency -pix_fmt yuv420p {rate}";
            }
        }

        /// <summary>Video encoder arguments for re-encoding a saved file at a target bitrate.</summary>
        public static string FileArgs(EncoderChoice e, bool hevc, int kbps, bool twoPassQuality)
        {
            string rate = $"-b:v {kbps}k -maxrate {kbps}k -bufsize {kbps * 2}k";
            switch (e)
            {
                case EncoderChoice.Nvidia:
                    return $"-c:v {CodecName(e, hevc)} -preset p6 -tune hq {(twoPassQuality ? "-multipass fullres " : "")}-rc vbr {rate}";
                case EncoderChoice.Amd:
                    return $"-c:v {CodecName(e, hevc)} -quality quality -rc vbr_peak {rate}";
                case EncoderChoice.Intel:
                    return $"-c:v {CodecName(e, hevc)} -preset medium -pix_fmt nv12 {rate}";
                default:
                    return $"-c:v libx264 -preset veryfast -pix_fmt yuv420p {rate}";
            }
        }

        /// <summary>True when an ffmpeg error looks like the encoder or its hardware path failed.</summary>
        public static bool LooksLikeEncoderError(string err)
        {
            if (string.IsNullOrEmpty(err)) return false;
            string e = err.ToLowerInvariant();
            return e.Contains("nvenc") || e.Contains("amf") || e.Contains("qsv") || e.Contains("hwmap") ||
                   e.Contains("error while opening encoder") || e.Contains("could not open encoder") ||
                   e.Contains("no capable devices") || e.Contains("hwdownload") || e.Contains("mfx");
        }
    }
}
