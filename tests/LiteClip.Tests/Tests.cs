using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using LiteClip;

// Plain test runner: exits non-zero if anything fails. No test framework, so it runs anywhere .NET Framework does.
static class Tests
{
    static int _failed;

    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--sleep") { Thread.Sleep(60000); return 0; } // stands in for a running LiteClip.exe

        Run("reads a release, prefers the small update", () =>
        {
            var r = Updater.Parse(Json("v1.2.0", "abc", "http://x/full.zip", "http://x/update.zip"));
            Eq("1.2.0", r.Version.ToString()); Eq("http://x/update.zip", r.AssetUrl); Eq("abc", r.Sha256);
        });
        Run("ignores a release with no files or a bad tag", () =>
        {
            Eq(null, Updater.Parse("{\"tag_name\":\"v9.0.0\",\"assets\":[]}"));
            Eq(null, Updater.Parse("{\"tag_name\":\"nightly\",\"assets\":[]}"));
        });
        Run("installs an update over a running copy", () => Update(badHash: false, lockFile: false));
        Run("refuses a damaged download", () => Update(badHash: true, lockFile: false));
        if (Path.DirectorySeparatorChar == '\\')
            Run("puts the old version back when a file is locked", () => Update(badHash: false, lockFile: true));
        Run("same or older version is not an update", () =>
        {
            using (var s = new Server())
            {
                s.Json = Json("v1.0.0", "abc", s.Url + "f", s.Url + "u");
                Eq(null, new Updater(s.Url + "latest", Path.GetTempPath(), Path.GetTempPath(), new Version(1, 0, 0, 0)).Check());
            }
        });
        Run("bug report hides the Windows user name", () =>
        {
            Eq(@"saved %USERPROFILE%\Videos\a.mp4", BugReport.Redact(@"saved c:\users\Jane Doe\Videos\a.mp4", @"C:\Users\Jane Doe"));
            Eq(@"D:\Users\***\x", BugReport.Redact(@"D:\Users\Sam\x", @"C:\Users\Jane"));
        });
        Run("bug report fits in a Discord message", () =>
        {
            var m = BugReport.Format(new string('a', 5000), new string('b', 500), new string('c', 5000));
            if (m.Length > 2000) throw new Exception("too long: " + m.Length);
        });
        Run("bug report is delivered with the log, and refusals are reported", () =>
        {
            using (var s = new Server())
            {
                s.Status = 404;
                Throws(() => BugReport.Send(s.Url + "hook", "broken \"quotes\" @everyone", "Sam", "details", "log line"));
                s.Status = 204;
                BugReport.Send(s.Url + "hook", "broken \"quotes\" @everyone", "Sam", "details", "log line");
                Has(s.LastBody, "name=payload_json"); Has(s.LastBody, "\"parse\":[]"); Has(s.LastBody, "liteclip-log.txt"); Has(s.LastBody, "log line");
                Throws(() => BugReport.Send(s.Url + "hook", "again", "", "", null)); // cooldown
            }
        });

        Console.WriteLine(_failed == 0 ? "All tests passed" : _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }

    static void Update(bool badHash, bool lockFile)
    {
        string root = Path.Combine(Path.GetTempPath(), "liteclip-test-" + Guid.NewGuid().ToString("N"));
        string app = Path.Combine(root, "app"), next = Path.Combine(root, "zip", "LiteClip");
        Directory.CreateDirectory(Path.Combine(app, "ui")); Directory.CreateDirectory(Path.Combine(next, "ui"));
        File.Copy(typeof(Tests).Assembly.Location, Path.Combine(app, "LiteClip.exe"));
        File.WriteAllText(Path.Combine(app, "ui", "app.js"), "old"); File.WriteAllText(Path.Combine(app, "ffmpeg.exe"), "ffmpeg");
        File.WriteAllText(Path.Combine(next, "LiteClip.exe"), "new exe");
        File.WriteAllText(Path.Combine(next, "ui", "app.js"), "new"); File.WriteAllText(Path.Combine(next, "ui", "extra.js"), "extra");
        string zip = Path.Combine(root, "u.zip");
        ZipFile.CreateFromDirectory(Path.Combine(root, "zip"), zip);
        string hash;
        using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(zip))).Replace("-", "").ToLowerInvariant();

        Process running = null; FileStream locked = null;
        try
        {
            if (Path.DirectorySeparatorChar == '\\')
                running = Process.Start(new ProcessStartInfo(Path.Combine(app, "LiteClip.exe"), "--sleep") { UseShellExecute = false });
            if (lockFile) locked = new FileStream(Path.Combine(app, "ui", "app.js"), FileMode.Open, FileAccess.Read, FileShare.Read);
            using (var s = new Server())
            {
                s.File = File.ReadAllBytes(zip);
                s.Json = Json("v2.0.0", badHash ? new string('0', 64) : hash, s.Url + "full", s.Url + "update");
                var u = new Updater(s.Url + "latest", app, Path.Combine(root, "work"), new Version(1, 0, 0, 0));
                var rel = u.Check();
                Eq("2.0.0", rel.Version.ToString());
                bool ok = !badHash && !lockFile;
                if (ok) u.Install(rel, null); else Throws(() => u.Install(rel, null));
                Eq(ok ? "new" : "old", File.ReadAllText(Path.Combine(app, "ui", "app.js")));
                Eq(ok, new FileInfo(Path.Combine(app, "LiteClip.exe")).Length == 7);
                Eq(ok, File.Exists(Path.Combine(app, "ui", "extra.js")));
                Eq("ffmpeg", File.ReadAllText(Path.Combine(app, "ffmpeg.exe")));
                if (running != null) Eq(false, running.HasExited);
                if (ok)
                {
                    if (running != null) { running.Kill(); running.WaitForExit(); Thread.Sleep(300); }
                    Updater.CleanUp(app);
                    Eq(false, Directory.Exists(Path.Combine(app, "_previous")));
                }
            }
        }
        finally
        {
            locked?.Dispose();
            try { if (running != null && !running.HasExited) { running.Kill(); running.WaitForExit(); } } catch { }
            Thread.Sleep(200);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    static string Json(string tag, string sha, string full, string update) =>
        "{\"tag_name\":\"" + tag + "\",\"body\":\"notes\",\"assets\":[" +
        "{\"name\":\"LiteClip-9.zip\",\"browser_download_url\":\"" + full + "\",\"digest\":\"sha256:" + sha + "\",\"size\":5}," +
        "{\"name\":\"LiteClip-update-9.zip\",\"browser_download_url\":\"" + update + "\",\"digest\":\"sha256:" + sha + "\",\"size\":5}]}";

    sealed class Server : IDisposable
    {
        readonly HttpListener _l = new HttpListener();
        public string Url, Json, LastBody;
        public byte[] File;
        public int Status = 200;
        public Server()
        {
            Url = "http://127.0.0.1:" + new Random().Next(20000, 60000) + "/";
            _l.Prefixes.Add(Url); _l.Start();
            new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        var c = _l.GetContext();
                        using (var r = new StreamReader(c.Request.InputStream)) LastBody = r.ReadToEnd();
                        var data = c.Request.RawUrl == "/latest" ? Encoding.UTF8.GetBytes(Json) : File ?? new byte[0];
                        c.Response.StatusCode = Status;
                        if (Status != 204) c.Response.OutputStream.Write(data, 0, data.Length);
                        c.Response.Close();
                    }
                }
                catch { }
            }) { IsBackground = true }.Start();
        }
        public void Dispose() { try { _l.Close(); } catch { } }
    }

    static void Run(string name, Action a)
    {
        try { a(); Console.WriteLine("ok    " + name); }
        catch (Exception ex) { _failed++; Console.WriteLine("FAIL  " + name + ": " + ex); }
    }
    static void Eq(object want, object got) { if (!Equals(want, got)) throw new Exception($"wanted {want ?? "null"}, got {got ?? "null"}"); }
    static void Has(string s, string part) { if (s == null || !s.Contains(part)) throw new Exception($"missing {part} in {s}"); }
    static void Throws(Action a) { try { a(); } catch { return; } throw new Exception("expected an error"); }
}
