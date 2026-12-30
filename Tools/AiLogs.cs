// Bot brain logs that are never lost or overwritten.
// Each brain's log (UserData/<Name>.log) only ever gets added to; and every round also gets its own copy,
// UserData/AILogs/<date>_<time>_<round>_<Name>.log, which nothing ever touches again (no clean-up: delete them by hand).
using System;
using System.Collections.Generic;
using System.IO;

namespace KudoServer
{
    public static class AiLogs
    {
        private static readonly Dictionary<string, string> _roundFile = new Dictionary<string, string>();
        private static string UserData => MelonLoader.Utils.MelonEnvironment.UserDataDirectory;
        private static string Dir => Path.Combine(UserData, "AILogs");
        private static string Main(string name) => Path.Combine(UserData, name + ".log");

        /// <summary>A new round for this log: its header, and a fresh copy of its own in UserData/AILogs.</summary>
        public static void Header(string name)
        {
            try
            {
                string round = string.IsNullOrEmpty(Show.CurrentRound) ? "round" : Show.CurrentRound;
                string head = $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {round} ====\n";
                File.AppendAllText(Main(name), "\n" + head);
                Directory.CreateDirectory(Dir);
                string path = Path.Combine(Dir, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{round}_{name}.log");
                File.AppendAllText(path, head);
                _roundFile[name] = path;
            }
            catch { }
        }

        public static void Line(string name, string msg)
        {
            try
            {
                string line = $"{DateTime.Now:HH:mm:ss.fff} {msg}\n";
                File.AppendAllText(Main(name), line);
                if (_roundFile.TryGetValue(name, out var path)) File.AppendAllText(path, line);
            }
            catch { }
        }
    }
}
