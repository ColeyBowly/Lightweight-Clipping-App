using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace LiteClip
{
    /// <summary>Finds Medal's clips on disk and copies or moves them into the LiteClip library.</summary>
    public static class MedalImport
    {
        public sealed class Found { public string Path; public string Game; public long Size; public DateTime Created; }

        static readonly string[] SkipDirs = { "screenshots", "thumbnails", "thumbnail", "cache", "temp", "tmp", ".thumbnails", "montages" };

        /// <summary>Medal's clip folder: from Medal's own settings if possible, else its usual defaults.</summary>
        public static string FindFolder()
        {
            var candidates = new List<string>();
            try
            {
                string settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Medal", "store", "settings.json");
                if (File.Exists(settings))
                {
                    var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(settings)) as Dictionary<string, object>;
                    if (json != null && json.TryGetValue("recorder", out var rec) && rec is Dictionary<string, object> r &&
                        r.TryGetValue("clipFolder", out var cf) && cf is string folder && folder.Length > 0)
                        candidates.Add(folder);
                }
            }
            catch (Exception ex) { Log.Write("Reading Medal settings failed: " + ex.Message); }
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Medal"));
            candidates.Add(@"C:\Medal");
            return candidates.FirstOrDefault(Directory.Exists);
        }

        public static List<Found> Scan(string root)
        {
            var result = new List<Found>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return result;
            string clipsRoot = Directory.Exists(Path.Combine(root, "Clips")) ? Path.Combine(root, "Clips") : root;
            var stack = new Stack<string>();
            stack.Push(clipsRoot);
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try
                {
                    foreach (var sub in Directory.GetDirectories(dir))
                        if (!SkipDirs.Contains(Path.GetFileName(sub).ToLowerInvariant())) stack.Push(sub);
                    foreach (var f in Directory.GetFiles(dir, "*.mp4"))
                    {
                        var fi = new FileInfo(f);
                        if (fi.Length < 1024) continue;
                        string rel = f.Substring(clipsRoot.Length).TrimStart('\\', '/');
                        string game = rel.Contains(Path.DirectorySeparatorChar) ? rel.Split(Path.DirectorySeparatorChar)[0] : "Medal";
                        var created = fi.CreationTime < fi.LastWriteTime ? fi.CreationTime : fi.LastWriteTime;
                        result.Add(new Found { Path = f, Game = GameDetect.SafeFolderName(game), Size = fi.Length, Created = created });
                    }
                }
                catch (Exception ex) { Log.Write("Medal scan skipped " + dir + ": " + ex.Message); }
            }
            return result;
        }

        public sealed class Result { public int Imported, Skipped, Failed; }

        public static Result Import(List<Found> clips, string libraryRoot, bool move, Action<double> progress)
        {
            var res = new Result();
            long total = Math.Max(1, clips.Sum(c => c.Size)), done = 0;
            foreach (var c in clips.OrderBy(x => x.Created))
            {
                try
                {
                    string dir = Path.Combine(libraryRoot, c.Game);
                    Directory.CreateDirectory(dir);
                    string baseName = $"{c.Game} {c.Created:yyyy-MM-dd HH-mm-ss}";
                    string dst = Path.Combine(dir, baseName + ".mp4");
                    if (File.Exists(dst) && new FileInfo(dst).Length == c.Size) { res.Skipped++; continue; } // already imported
                    for (int i = 2; File.Exists(dst); i++) dst = Path.Combine(dir, $"{baseName} ({i}).mp4");

                    if (move) File.Move(c.Path, dst);
                    else File.Copy(c.Path, dst);
                    File.SetCreationTime(dst, c.Created);
                    File.SetLastWriteTime(dst, c.Created);
                    res.Imported++;
                }
                catch (Exception ex) { res.Failed++; Log.Write("Import failed for " + c.Path + ": " + ex.Message); }
                finally
                {
                    done += c.Size;
                    progress?.Invoke((double)done / total);
                }
            }
            Log.Write($"Medal import: {res.Imported} imported, {res.Skipped} already there, {res.Failed} failed ({(move ? "moved" : "copied")})");
            return res;
        }
    }
}
