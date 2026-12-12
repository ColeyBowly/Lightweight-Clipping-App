using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace LiteClip
{
    /// <summary>
    /// The clip library: scans the clips folder (one subfolder per game), caches media info and
    /// thumbnails, keeps favorites, and performs clip edits (trim, compress, rename, delete...).
    /// Only used while the main window is open, except for <see cref="NoteNewClip"/>.
    /// </summary>
    public sealed class ClipLibrary
    {
        public static string ThumbDir => Path.Combine(Settings.LocalDir, "thumbs");
        public static string TempDir => Path.Combine(Settings.LocalDir, "tmp");
        static string MetaPath => Path.Combine(Settings.AppDataDir, "library.json");
        static string CachePath => Path.Combine(Settings.LocalDir, "mediacache.json");

        public event Action<string, string> ThumbReady; // clip id, thumb file name

        readonly object _lock = new object();
        readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        Meta _meta;
        Dictionary<string, CacheEntry> _cache;
        bool _cacheDirty;
        string _root;

        public class Meta { public List<string> Favorites = new List<string>(); }
        public class CacheEntry { public string Key; public double Duration; public int AudioTracks; public int Width; public int Height; public double Fps; public string Codec; }

        public ClipLibrary(string root)
        {
            _root = root;
            Directory.CreateDirectory(ThumbDir);
            Directory.CreateDirectory(TempDir);
            try { _meta = File.Exists(MetaPath) ? _json.Deserialize<Meta>(File.ReadAllText(MetaPath)) : new Meta(); } catch { _meta = new Meta(); }
            if (_meta.Favorites == null) _meta.Favorites = new List<string>();
            try
            {
                var list = File.Exists(CachePath) ? _json.Deserialize<List<CacheEntry>>(File.ReadAllText(CachePath)) : null;
                _cache = (list ?? new List<CacheEntry>()).Where(c => c?.Key != null).GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First());
            }
            catch { _cache = new Dictionary<string, CacheEntry>(); }
            foreach (var f in Directory.GetFiles(TempDir)) { try { File.Delete(f); } catch { } }
        }

        public string Root { get => _root; set => _root = value; }

        // ---------------------------------------------------------------- listing

        public List<Dictionary<string, object>> List()
        {
            var result = new List<Dictionary<string, object>>();
            if (!Directory.Exists(_root)) return result;
            var files = new DirectoryInfo(_root).EnumerateFiles("*.mp4", SearchOption.AllDirectories)
                .Where(f => !f.Name.StartsWith(".")).ToList();
            var needWork = new List<FileInfo>();
            HashSet<string> favs;
            lock (_lock) favs = new HashSet<string>(_meta.Favorites, StringComparer.OrdinalIgnoreCase);

            foreach (var f in files)
            {
                string id = RelId(f.FullName);
                var ce = GetCached(f);
                string thumb = ThumbName(f);
                bool hasThumb = File.Exists(Path.Combine(ThumbDir, thumb));
                if (ce == null || !hasThumb) needWork.Add(f);
                result.Add(Dto(f, id, ce, hasThumb ? thumb : null, favs.Contains(id)));
            }
            if (needWork.Count > 0) QueueWork(needWork);
            SaveCacheIfDirty();
            return result;
        }

        Dictionary<string, object> Dto(FileInfo f, string id, CacheEntry ce, string thumb, bool fav)
        {
            string parent = Path.GetDirectoryName(id);
            return new Dictionary<string, object>
            {
                ["id"] = id,
                ["name"] = Path.GetFileNameWithoutExtension(f.Name),
                ["game"] = string.IsNullOrEmpty(parent) ? "Unsorted" : parent.Split(Path.DirectorySeparatorChar)[0],
                ["created"] = (long)(f.CreationTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds,
                ["size"] = f.Length,
                ["duration"] = ce?.Duration ?? 0,
                ["tracks"] = ce?.AudioTracks ?? 0,
                ["width"] = ce?.Width ?? 0,
                ["height"] = ce?.Height ?? 0,
                ["fps"] = ce?.Fps ?? 0,
                ["codec"] = ce?.Codec ?? "",
                ["fav"] = fav,
                ["thumb"] = thumb,
                ["url"] = "https://clips.liteclip/" + string.Join("/", id.Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString)),
            };
        }

        public Dictionary<string, object> Get(string id)
        {
            var f = new FileInfo(FullPath(id));
            if (!f.Exists) return null;
            var ce = GetCached(f) ?? ProbeAndCache(f);
            var thumb = ThumbName(f);
            bool fav; lock (_lock) fav = _meta.Favorites.Contains(id, StringComparer.OrdinalIgnoreCase);
            SaveCacheIfDirty();
            return Dto(f, id, ce, File.Exists(Path.Combine(ThumbDir, thumb)) ? thumb : null, fav);
        }

        public string RelId(string full)
        {
            var root = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            full = Path.GetFullPath(full);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : Path.GetFileName(full);
        }

        public string FullPath(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Contains("..")) throw new ArgumentException("Bad clip id");
            return Path.Combine(_root, id.Replace('/', Path.DirectorySeparatorChar));
        }

        static string Key(FileInfo f) => f.FullName.ToLowerInvariant() + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks;

        static string ThumbName(FileInfo f)
        {
            using (var sha = SHA1.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes(Key(f)));
                return BitConverter.ToString(h, 0, 10).Replace("-", "").ToLowerInvariant() + ".jpg";
            }
        }

        CacheEntry GetCached(FileInfo f)
        {
            lock (_lock) return _cache.TryGetValue(Key(f), out var c) ? c : null;
        }

        CacheEntry ProbeAndCache(FileInfo f)
        {
            var mi = Ffmpeg.Probe(f.FullName);
            var ce = new CacheEntry { Key = Key(f), Duration = mi.Duration, AudioTracks = mi.AudioTracks, Width = mi.Width, Height = mi.Height, Fps = mi.Fps, Codec = mi.VideoCodec };
            lock (_lock) { _cache[ce.Key] = ce; _cacheDirty = true; }
            return ce;
        }

        void SaveCacheIfDirty()
        {
            lock (_lock)
            {
                if (!_cacheDirty) return;
                try { File.WriteAllText(CachePath, _json.Serialize(_cache.Values.ToList())); _cacheDirty = false; } catch { }
            }
        }

        void SaveMeta()
        {
            lock (_lock)
            {
                try { Directory.CreateDirectory(Settings.AppDataDir); File.WriteAllText(MetaPath, _json.Serialize(_meta)); } catch { }
            }
        }

        // ------------------------------------------------------- background thumbnails

        readonly Queue<FileInfo> _work = new Queue<FileInfo>();
        readonly HashSet<string> _queued = new HashSet<string>();
        Thread _worker;
        volatile bool _closed;

        void QueueWork(IEnumerable<FileInfo> files)
        {
            lock (_work)
            {
                // newest first so the top of the grid fills in first
                foreach (var f in files.OrderByDescending(x => x.CreationTimeUtc))
                    if (_queued.Add(f.FullName)) _work.Enqueue(f);
                if (_worker == null || !_worker.IsAlive)
                {
                    _worker = new Thread(WorkLoop) { IsBackground = true, Name = "Thumbs", Priority = ThreadPriority.BelowNormal };
                    _worker.Start();
                }
            }
        }

        void WorkLoop()
        {
            while (!_closed)
            {
                FileInfo f;
                lock (_work)
                {
                    if (_work.Count == 0) { _worker = null; return; }
                    f = _work.Dequeue();
                    _queued.Remove(f.FullName);
                }
                try
                {
                    f.Refresh();
                    if (!f.Exists) continue;
                    var ce = GetCached(f) ?? ProbeAndCache(f);
                    var thumb = ThumbName(f);
                    var tpath = Path.Combine(ThumbDir, thumb);
                    if (!File.Exists(tpath))
                    {
                        double at = ce.Duration > 0 ? Math.Min(3, ce.Duration / 3) : 0;
                        Ffmpeg.Run($"-ss {Ffmpeg.Sec(at)} -i \"{f.FullName}\" -frames:v 1 -vf scale=480:-2 -q:v 4 \"{tpath}\"", out _, timeoutMs: 30000);
                    }
                    SaveCacheIfDirty();
                    ThumbReady?.Invoke(RelId(f.FullName), File.Exists(tpath) ? thumb : null);
                }
                catch (Exception ex) { Log.Write("Thumb failed for " + f.FullName + ": " + ex.Message); }
            }
        }

        public void Close() { _closed = true; SaveCacheIfDirty(); }

        // ---------------------------------------------------------------- edits

        public void SetFavorite(string id, bool fav)
        {
            lock (_lock)
            {
                _meta.Favorites.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (fav) _meta.Favorites.Add(id);
            }
            SaveMeta();
        }

        public string Rename(string id, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName)) throw new Exception("Enter a name.");
            newName = GameDetect.SafeFolderName(newName).Trim();
            var src = FullPath(id);
            var dst = Path.Combine(Path.GetDirectoryName(src), newName + ".mp4");
            if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase)) return id;
            if (File.Exists(dst)) throw new Exception("A clip with that name already exists.");
            File.Move(src, dst);
            var newId = RelId(dst);
            MoveFavorite(id, newId);
            return newId;
        }

        public string MoveToGame(string id, string game)
        {
            game = GameDetect.SafeFolderName(game);
            var src = FullPath(id);
            var dir = Path.Combine(_root, game);
            Directory.CreateDirectory(dir);
            var dst = UniquePath(Path.Combine(dir, Path.GetFileName(src)));
            File.Move(src, dst);
            var newId = RelId(dst);
            MoveFavorite(id, newId);
            return newId;
        }

        void MoveFavorite(string oldId, string newId)
        {
            bool was;
            lock (_lock) was = _meta.Favorites.RemoveAll(x => x.Equals(oldId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (was) SetFavorite(newId, true);
        }

        public void Delete(string id)
        {
            var path = FullPath(id);
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            SetFavorite(id, false);
            // remove now-empty game folder
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(_root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
                    !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch { }
        }

        static string UniquePath(string path)
        {
            if (!File.Exists(path)) return path;
            string dir = Path.GetDirectoryName(path), name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            for (int i = 2; ; i++)
            {
                var p = Path.Combine(dir, $"{name} ({i}){ext}");
                if (!File.Exists(p)) return p;
            }
        }

        string Sibling(string id, string suffix) => UniquePath(Path.Combine(Path.GetDirectoryName(FullPath(id)),
            Path.GetFileNameWithoutExtension(FullPath(id)) + suffix + ".mp4"));

        /// <summary>Cuts [start,end]. Fast mode copies streams (cuts snap to the nearest keyframe, at most 1 s off);
        /// precise mode re-encodes with NVENC.</summary>
        public string Trim(string id, double start, double end, bool precise, Action<double> progress)
        {
            var src = FullPath(id);
            var dst = Sibling(id, " (trim)");
            double len = Math.Max(0.1, end - start);
            string args;
            if (precise)
            {
                var info = Ffmpeg.Probe(src);
                string enc = info.VideoCodec.StartsWith("hevc") ? "hevc_nvenc" : "h264_nvenc";
                double mbps = info.Duration > 0 ? new FileInfo(src).Length * 8 / info.Duration / 1e6 : 20;
                args = $"-ss {Ffmpeg.Sec(start)} -i \"{src}\" -t {Ffmpeg.Sec(len)} -map 0:v -map 0:a? -c:v {enc} -preset p5 -rc vbr -b:v {Math.Max(4, (int)mbps)}M -c:a aac -b:a 160k -movflags +faststart \"{dst}\"";
            }
            else
            {
                args = $"-ss {Ffmpeg.Sec(start)} -i \"{src}\" -t {Ffmpeg.Sec(len)} -map 0 -c copy -avoid_negative_ts make_zero -movflags +faststart \"{dst}\"";
            }
            if (!Ffmpeg.Run(args, out string err, len, progress)) { TryDelete(dst); throw new Exception(LastLine(err)); }
            return RelId(dst);
        }

        /// <summary>Re-encodes with NVENC to fit under a target size (for Discord's upload limits).</summary>
        public string Compress(string id, double targetMB, Action<double> progress)
        {
            var src = FullPath(id);
            var info = Ffmpeg.Probe(src);
            if (info.Duration <= 0) throw new Exception("Couldn't read the clip's length.");
            double audioKbps = 128;
            double totalKbps = targetMB * 8 * 1024 * 0.93 / info.Duration; // 7% headroom for container overhead
            double videoKbps = Math.Max(150, totalKbps - audioKbps);
            int h = info.Height;
            if (videoKbps < 1200) h = Math.Min(h, 480);
            else if (videoKbps < 2500) h = Math.Min(h, 720);
            else if (videoKbps < 5000) h = Math.Min(h, 1080);
            string scale = h > 0 && h < info.Height ? $"-vf scale=-2:{h}" : "";
            string fps = info.Fps > 61 ? "-r 60" : "";
            var dst = Sibling(id, $" ({targetMB:0}MB)");
            int v = (int)videoKbps;
            // single-track audio so it plays everywhere: mix mic + game if the clip has two tracks
            string audio = info.AudioTracks >= 2
                ? $"-filter_complex \"[0:a:0][0:a:1]amix=inputs=2:normalize=0[a]\" -map 0:v -map \"[a]\""
                : "-map 0:v -map 0:a?";
            string args = $"-i \"{src}\" {audio} {scale} {fps} -c:v h264_nvenc -preset p6 -tune hq -multipass fullres -rc vbr -b:v {v}k -maxrate {v}k -bufsize {v * 2}k -c:a aac -b:a {audioKbps}k -movflags +faststart \"{dst}\"";
            if (!Ffmpeg.Run(args, out string err, info.Duration, progress)) { TryDelete(dst); throw new Exception(LastLine(err)); }
            return RelId(dst);
        }

        /// <summary>Bakes game/mic volumes into a single audio track.</summary>
        public string ExportMix(string id, double gameVol, double micVol, Action<double> progress)
        {
            var src = FullPath(id);
            var info = Ffmpeg.Probe(src);
            var dst = Sibling(id, " (mix)");
            var inv = CultureInfo.InvariantCulture;
            string args = $"-i \"{src}\" -filter_complex \"[0:a:0]volume={gameVol.ToString("0.###", inv)}[g];[0:a:1]volume={micVol.ToString("0.###", inv)}[m];[g][m]amix=inputs=2:normalize=0[a]\" -map 0:v -map \"[a]\" -c:v copy -c:a aac -b:a 192k -movflags +faststart \"{dst}\"";
            if (!Ffmpeg.Run(args, out string err, info.Duration, progress)) { TryDelete(dst); throw new Exception(LastLine(err)); }
            return RelId(dst);
        }

        /// <summary>Extracts the mic track (track 2) so the player can play it alongside the video with its own volume.</summary>
        public string ExtractMicTrack(string id)
        {
            var src = FullPath(id);
            string name = "mic_" + Math.Abs(src.GetHashCode()).ToString(CultureInfo.InvariantCulture) + "_" + Environment.TickCount + ".m4a";
            var dst = Path.Combine(TempDir, name);
            if (!Ffmpeg.Run($"-i \"{src}\" -map 0:a:1 -c copy \"{dst}\"", out string err, timeoutMs: 60000)) throw new Exception(LastLine(err));
            return name;
        }

        static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

        static string LastLine(string err)
        {
            var lines = (err ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return lines.Count > 0 ? lines[lines.Count - 1] : "ffmpeg failed";
        }

        public long TotalBytes()
        {
            try { return Directory.Exists(_root) ? new DirectoryInfo(_root).EnumerateFiles("*.mp4", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
            catch { return 0; }
        }
    }
}
