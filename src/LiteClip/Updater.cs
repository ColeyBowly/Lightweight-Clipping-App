using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace LiteClip
{
    /// <summary>
    /// Updates LiteClip from the project's GitHub releases. Nothing is downloaded until the user asks.
    /// Windows lets a running exe or DLL be moved (just not overwritten), so the old files are moved into a
    /// backup folder, the new ones are copied in, and the new exe is started. Any failure puts the old files back.
    /// </summary>
    public sealed class Updater
    {
        public const string LatestReleaseUrl = "https://api.github.com/repos/ColeyBowly/Lightweight-Clipping-App/releases/latest";
        const string BackupName = "_previous";

        public sealed class Release
        {
            public Version Version;
            public string Notes, AssetUrl, Sha256;
            public long Size;
        }

        readonly string _api, _installDir, _workDir;
        readonly Version _current;
        static readonly object Busy = new object();

        public Updater(string api, string installDir, string workDir, Version current)
        {
            _api = api; _installDir = installDir; _workDir = workDir; _current = Normalize(current);
        }

        public static Updater ForApp() => new Updater(LatestReleaseUrl, AppDomain.CurrentDomain.BaseDirectory,
            Path.Combine(Settings.LocalDir, "update"), typeof(Updater).Assembly.GetName().Version);

        static Version Normalize(Version v) => new Version(v.Major, v.Minor, Math.Max(0, v.Build));

        /// <summary>The newest release if it's newer than this copy, otherwise null.</summary>
        public Release Check()
        {
            string json;
            try
            {
                using (var resp = Open(_api))
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) json = r.ReadToEnd();
            }
            catch (WebException ex)
            {
                Log.Write("Update check failed: " + ex.Message);
                var code = (ex.Response as HttpWebResponse)?.StatusCode;
                if (code == HttpStatusCode.NotFound) throw new Exception("No update has been published yet.");
                if (code == HttpStatusCode.Forbidden) throw new Exception("GitHub is limiting requests right now. Try again in an hour.");
                throw new Exception("Couldn't reach the update server. Check your internet connection.");
            }
            var rel = Parse(json);
            return rel != null && rel.Version > _current ? rel : null;
        }

        /// <summary>
        /// Reads GitHub's release JSON. Prefers the small "LiteClip-update-*.zip" (no ffmpeg) over the full zip.
        /// </summary>
        public static Release Parse(string json)
        {
            var o = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
            string tag = Get(o, "tag_name") as string;
            if (tag == null || !Version.TryParse(tag.TrimStart('v', 'V'), out var v)) return null;
            var assets = (Get(o, "assets") as System.Collections.IEnumerable ?? new object[0]).OfType<Dictionary<string, object>>()
                .Where(a => (Get(a, "name") as string ?? "").StartsWith("LiteClip-", StringComparison.OrdinalIgnoreCase)
                         && ((string)Get(a, "name")).EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => ((string)Get(a, "name")).StartsWith("LiteClip-update-", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (assets.Count == 0) return null; // release is still being uploaded
            var pick = assets[0];
            string digest = Get(pick, "digest") as string ?? "";
            return new Release
            {
                Version = Normalize(v),
                Notes = Get(o, "body") as string ?? "",
                AssetUrl = Get(pick, "browser_download_url") as string,
                Sha256 = digest.StartsWith("sha256:") ? digest.Substring(7) : null,
                Size = Convert.ToInt64(Get(pick, "size") ?? 0),
            };
        }

        static object Get(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) ? v : null;

        static WebResponse Open(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "LiteClip";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 30000;
            return req.GetResponse();
        }

        /// <summary>Downloads, verifies and installs a release. The caller then starts the new exe and exits.</summary>
        public void Install(Release rel, Action<double> progress)
        {
            if (!System.Threading.Monitor.TryEnter(Busy)) throw new Exception("An update is already being installed.");
            try
            {
                Log.Write($"Updating {_current} -> {rel.Version} from {rel.AssetUrl}");
                if (string.IsNullOrEmpty(rel.Sha256)) throw new Exception("This update has no checksum, so it can't be verified. Nothing was changed.");
                if (Directory.Exists(_workDir)) Directory.Delete(_workDir, true);
                Directory.CreateDirectory(_workDir);
                string zip = Path.Combine(_workDir, "update.zip"), staged = Path.Combine(_workDir, "files");
                Download(rel, zip, progress);

                using (var s = File.OpenRead(zip))
                using (var sha = SHA256.Create())
                {
                    string got = BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "");
                    if (!got.Equals(rel.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("The download was damaged. Nothing was changed, please try again.");
                }
                ZipFile.ExtractToDirectory(zip, staged);
                // The zip holds a single "LiteClip" folder.
                string exe = Directory.GetFiles(staged, "LiteClip.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (exe == null) throw new Exception("The update file is missing LiteClip.exe. Nothing was changed.");
                Swap(Path.GetDirectoryName(exe));
                Log.Write("Update installed");
                try { Directory.Delete(_workDir, true); } catch { }
            }
            finally { System.Threading.Monitor.Exit(Busy); }
        }

        static void Download(Release rel, string to, Action<double> progress)
        {
            using (var resp = Open(rel.AssetUrl))
            using (var src = resp.GetResponseStream())
            using (var dst = File.Create(to))
            {
                long total = resp.ContentLength > 0 ? resp.ContentLength : rel.Size, done = 0;
                var buf = new byte[1 << 16];
                double last = 0;
                for (int n; (n = src.Read(buf, 0, buf.Length)) > 0;)
                {
                    dst.Write(buf, 0, n);
                    done += n;
                    double p = total > 0 ? Math.Min(1, (double)done / total) : 0;
                    if (p - last >= 0.01) { last = p; progress?.Invoke(p); }
                }
            }
        }

        void Swap(string from)
        {
            string backup = Path.Combine(_installDir, BackupName);
            var moved = new List<(string live, string old)>();
            var added = new List<string>();
            try
            {
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                Directory.CreateDirectory(backup);
                foreach (var src in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                {
                    string rel = src.Substring(from.Length).TrimStart('\\', '/');
                    string live = Path.Combine(_installDir, rel), old = Path.Combine(backup, rel);
                    if (File.Exists(live))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(old));
                        Retry(() => File.Move(live, old));
                        moved.Add((live, old));
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(live));
                    added.Add(live);
                    File.Copy(src, live, true);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Update failed, putting the old version back: " + ex);
                foreach (var f in added) try { File.Delete(f); } catch { }
                foreach (var (live, old) in moved)
                    try { Retry(() => File.Move(old, live)); } catch (Exception e2) { Log.Write("Couldn't restore " + live + ": " + e2.Message); }
                if (ex is UnauthorizedAccessException)
                    throw new Exception("Windows won't let LiteClip change its own folder. Move the LiteClip folder somewhere like Documents and try again.");
                throw new Exception("The update couldn't be installed, so the old version was kept: " + ex.Message);
            }
        }

        // Antivirus often holds a file open for a moment.
        static void Retry(Action a)
        {
            for (int i = 0; ; i++)
            {
                try { a(); return; }
                catch (IOException) when (i < 8) { System.Threading.Thread.Sleep(150); }
            }
        }

        /// <summary>Removes the previous version's files. Called at startup, when nothing uses them any more.</summary>
        public static void CleanUp(string installDir)
        {
            try
            {
                string b = Path.Combine(installDir, BackupName);
                // Only remove a folder that an update made.
                if (File.Exists(Path.Combine(b, "LiteClip.exe"))) Directory.Delete(b, true);
            }
            catch (Exception ex) { Log.Write("Couldn't remove the old version yet: " + ex.Message); }
        }

        /// <summary>Starts the freshly installed exe, which waits for this process to exit first.</summary>
        public static void LaunchNew(string installDir) =>
            Process.Start(new ProcessStartInfo(Path.Combine(installDir, "LiteClip.exe"), "--after-update " + Process.GetCurrentProcess().Id)
            { UseShellExecute = false, WorkingDirectory = installDir })?.Dispose();
    }
}
