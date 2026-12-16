using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RFIDlibra
{
    /// <summary>Skriver ved start, hvornår Windows startede, hvornår brugeren loggede på, og hvorfra programmet kører -
    /// så loggen kan vise, om RFIDlibra startede sammen med login eller først senere.</summary>
    internal static class StartInfo
    {
        [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();

        public static string Describe()
        {
            DateTime now = DateTime.Now;
            string boot = "ukendt", login = "ukendt";
            try { boot = When(now.AddMilliseconds(-(double)GetTickCount64()), now); } catch { }
            try
            {
                int session = Process.GetCurrentProcess().SessionId;
                DateTime? first = null;
                foreach (Process p in Process.GetProcessesByName("explorer"))
                {
                    try
                    {
                        if (p.SessionId != session) continue;
                        DateTime t = p.StartTime;
                        if (first == null || t < first) first = t;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                if (first != null) login = When(first.Value, now);
            }
            catch { }
            return "Windows har kørt siden " + boot + ". Login (skrivebordet startede) " + login + ". Program: " + Application.ExecutablePath;
        }

        private static string When(DateTime t, DateTime now)
        {
            TimeSpan ago = now - t;
            string clock = t.Date == now.Date ? t.ToString("HH:mm") : t.ToString("d/M HH:mm");
            string span = ago.TotalMinutes < 1 ? "under 1 min. siden"
                        : ago.TotalHours < 1 ? (int)ago.TotalMinutes + " min. siden"
                        : ago.TotalDays < 1 ? (int)ago.TotalHours + " t. " + ago.Minutes + " min. siden"
                        : (int)ago.TotalDays + " dage siden";
            return clock + " (" + span + ")";
        }
    }
}
