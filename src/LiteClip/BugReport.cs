using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace LiteClip
{
    /// <summary>
    /// Sends a bug report to the developer's Discord channel through a webhook. The webhook URL is baked in at
    /// build time (LITECLIP_REPORT_URL) and isn't in the source. Without it, the UI hides the button.
    /// </summary>
    public static class BugReport
    {
        const int MaxLogBytes = 200 * 1024;
        public const int MaxText = 1400; // Discord caps a message at 2000 characters, details included

        static DateTime _lastSent = DateTime.MinValue;

        public static string Url { get; } = typeof(BugReport).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "ReportUrl")?.Value ?? "";

        public static bool Available => Url.StartsWith("https://");

        public static void Send(string url, string text, string from, string details, string log)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) throw new Exception("Write what went wrong first.");
            if ((DateTime.UtcNow - _lastSent).TotalSeconds < 30) throw new Exception("You just sent a report. Wait a few seconds before sending another.");
            var body = new Dictionary<string, object>
            {
                ["username"] = "LiteClip bug report",
                ["content"] = Format(text, from, details),
                ["allowed_mentions"] = new Dictionary<string, object> { ["parse"] = new string[0] }, // never ping anyone
            };
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
            using (var form = new MultipartFormDataContent())
            {
                form.Add(new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json"), "payload_json");
                if (!string.IsNullOrEmpty(log))
                    form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(log)), "files[0]", "liteclip-log.txt");
                HttpResponseMessage resp;
                try { resp = http.PostAsync(url, form).GetAwaiter().GetResult(); }
                catch (Exception ex)
                {
                    Log.Write("Bug report failed: " + ex.GetType().Name); // the message could contain the URL
                    throw new Exception("Couldn't send the report. Check your internet connection.");
                }
                using (resp)
                    if (!resp.IsSuccessStatusCode)
                    {
                        Log.Write("Bug report refused: HTTP " + (int)resp.StatusCode);
                        throw new Exception((int)resp.StatusCode == 429
                            ? "Too many reports are coming in right now. Try again in a minute."
                            : "The report couldn't be delivered. Try updating LiteClip.");
                    }
            }
            _lastSent = DateTime.UtcNow;
            Log.Write("Bug report sent");
        }

        public static string Format(string text, string from, string details)
        {
            string Cut(string s, int n) => s.Length > n ? s.Substring(0, n) + "..." : s;
            from = Cut((from ?? "").Trim(), 60);
            return $"**From:** {(from.Length > 0 ? from : "not given")}\n{Cut(text, MaxText)}\n```\n{Cut(details, 350)}\n```";
        }

        /// <summary>The end of the log, with the Windows user name taken out of any paths.</summary>
        public static string LogTail(string path, string profileDir)
        {
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (f.Length > MaxLogBytes) f.Seek(-MaxLogBytes, SeekOrigin.End);
                    using (var r = new StreamReader(f, Encoding.UTF8)) return Redact(r.ReadToEnd(), profileDir);
                }
            }
            catch { return null; }
        }

        public static string Redact(string s, string profileDir)
        {
            if (!string.IsNullOrEmpty(profileDir)) s = Regex.Replace(s, Regex.Escape(profileDir), "%USERPROFILE%", RegexOptions.IgnoreCase);
            return Regex.Replace(s, @"(?i)\b([a-z]:\\Users\\)[^\\\r\n""]+", "$1***");
        }
    }
}
