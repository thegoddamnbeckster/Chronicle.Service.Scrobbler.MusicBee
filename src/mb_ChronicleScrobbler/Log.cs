using System;
using System.IO;

namespace MusicBeePlugin
{
    /// <summary>A small log beside the settings. It records what the plugin did and which errors happened, never a title, a name or a key.</summary>
    internal static class Log
    {
        private static string _path = "";
        private static readonly object Gate = new object();

        public static void Init(string dir) { _path = Path.Combine(dir, "ChronicleScrobbler.log"); }

        public static void Write(string text)
        {
            if (_path.Length == 0) return;
            try
            {
                lock (Gate)
                {
                    var info = new FileInfo(_path);
                    if (info.Exists && info.Length > 200_000) File.Delete(_path);
                    File.AppendAllText(_path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + Environment.NewLine);
                }
            }
            catch (Exception) { }
        }
    }
}
