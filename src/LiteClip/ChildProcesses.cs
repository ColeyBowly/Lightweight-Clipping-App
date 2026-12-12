using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace LiteClip
{
    /// <summary>
    /// Makes sure ffmpeg never outlives LiteClip: every ffmpeg we start goes into a Windows job object
    /// that kills it when LiteClip exits (even on a crash), and leftovers from older runs are killed on start.
    /// </summary>
    public static class ChildProcesses
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [StructLayout(LayoutKind.Sequential)]
        struct BASIC_LIMIT { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        struct EXTENDED_LIMIT { public BASIC_LIMIT Basic; public IO_COUNTERS Io; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }

        const int JobObjectExtendedLimitInformation = 9;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
        static readonly IntPtr Job = CreateJob();

        static IntPtr CreateJob()
        {
            try
            {
                var job = CreateJobObject(IntPtr.Zero, null);
                var info = new EXTENDED_LIMIT();
                info.Basic.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int len = Marshal.SizeOf(typeof(EXTENDED_LIMIT));
                var ptr = Marshal.AllocHGlobal(len);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)len))
                        Log.Write("Job object setup failed: " + Marshal.GetLastWin32Error());
                }
                finally { Marshal.FreeHGlobal(ptr); }
                return job;
            }
            catch (Exception ex) { Log.Write("Job object unavailable: " + ex.Message); return IntPtr.Zero; }
        }

        /// <summary>Call right after Process.Start.</summary>
        public static void Adopt(Process p)
        {
            if (Job == IntPtr.Zero) return;
            try { if (!AssignProcessToJobObject(Job, p.Handle)) Log.Write("Couldn't attach ffmpeg to job: " + Marshal.GetLastWin32Error()); }
            catch { }
        }

        /// <summary>Kills ffmpeg processes started from our folder by an earlier LiteClip that crashed.</summary>
        public static void KillLeftovers()
        {
            string ours = Path.GetFullPath(Ffmpeg.Path);
            foreach (var p in Process.GetProcessesByName("ffmpeg"))
            {
                try
                {
                    string path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    if (path != null && string.Equals(Path.GetFullPath(path), ours, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Write($"Killing leftover ffmpeg (pid {p.Id}) from an earlier run");
                        p.Kill();
                        p.WaitForExit(3000);
                    }
                }
                catch (Exception ex) { Log.Write("Couldn't kill leftover ffmpeg: " + ex.Message); }
                finally { p.Dispose(); }
            }
        }
    }
}
