// The server's log outlives the round (20 Nov). The backend starts the slot's server again after every show, and MelonLoader
// then keeps only a few old logs (by name, so the newest went first): the log of the round just played was gone by the time
// anyone asked for it (Fall Ball, 19 Nov). So a few seconds after each round ends, everything the log got since the last
// copy goes to UserData/RoundLogs/<date>_<time>_<round>.log (the newest 60 are kept: 15 lost the ones from earlier in an
// evening of testing, 22 Nov; the bot brains' own logs are kept for good in UserData/AILogs, see AiLogs.cs).
using System;
using System.IO;
using System.Linq;
using MelonLoader;
using UnityEngine;

namespace KudoServer
{
    public static class KeepLogs
    {
        private static long _from;                     // where in Latest.log the last copy stopped
        private static float _copyAt = -1f;
        private static string _round;
        private const int Keep = 60;

        private static string Src => Path.Combine(MelonLoader.Utils.MelonEnvironment.MelonLoaderDirectory, "Latest.log");
        private static string Dir => Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "RoundLogs");

        public static void RoundEnded(string round) { _round = round; _copyAt = Time.realtimeSinceStartup + 3f; }

        public static void Tick()
        {
            if (_copyAt < 0f || Time.realtimeSinceStartup < _copyAt) return;
            _copyAt = -1f;
            try
            {
                Directory.CreateDirectory(Dir);
                string name = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{(string.IsNullOrEmpty(_round) ? "round" : _round)}.log";
                string dst = Path.Combine(Dir, name);
                long copied;
                using (var src = new FileStream(Src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (_from > src.Length) _from = 0;           // (a new log since)
                    src.Seek(_from, SeekOrigin.Begin);
                    using (var o = File.Create(dst)) src.CopyTo(o);
                    copied = src.Length - _from;
                    _from = src.Length;
                }
                foreach (var old in new DirectoryInfo(Dir).GetFiles("*.log").OrderByDescending(f => f.Name).Skip(Keep)) { try { old.Delete(); } catch { } }
                MelonLogger.Msg($"[logs] this round's log kept: UserData/RoundLogs/{name} ({copied / 1024} KB)");
            }
            catch (Exception e) { MelonLogger.Warning("[logs] keeping the round's log: " + e.Message); }
        }
    }
}
