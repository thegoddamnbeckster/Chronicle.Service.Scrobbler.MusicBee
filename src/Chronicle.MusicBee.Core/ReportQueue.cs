using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Chronicle.MusicBee
{
    /// <summary>
    /// Finished plays waiting to reach Chronicle (a live report is worth nothing later and is never queued). One JSON object per
    /// line, rewritten atomically, oldest first, capped. Survives MusicBee closing.
    /// </summary>
    public sealed class ReportQueue
    {
        public const int DefaultCapacity = 2000;
        private readonly string _path;
        private readonly int _capacity;
        private readonly object _lock = new object();
        private readonly List<Report> _items = new List<Report>();

        public ReportQueue(string path, int capacity = DefaultCapacity)
        {
            _path = path; _capacity = capacity;
            if (File.Exists(path))
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8).Where(l => l.Length > 0))
                    if (Parse(line) is { } r) _items.Add(r);
        }

        public int Count { get { lock (_lock) return _items.Count; } }

        public void Enqueue(Report r)
        {
            lock (_lock)
            {
                // The same play (same artist, album, title and start) is one entry however many times it is offered.
                if (_items.Any(x => x.TimestampUtc == r.TimestampUtc && x.Title == r.Title && x.Album == r.Album && x.Artist == r.Artist)) return;
                _items.Add(r);
                while (_items.Count > _capacity) _items.RemoveAt(0);
                Save();
            }
        }

        public Report? Peek() { lock (_lock) return _items.FirstOrDefault(); }

        public void RemoveFirst() { lock (_lock) { if (_items.Count > 0) { _items.RemoveAt(0); Save(); } } }

        private void Save()
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = _path + ".tmp";
            File.WriteAllLines(temp, _items.Select(Write), new UTF8Encoding(false));
            if (File.Exists(_path)) File.Replace(temp, _path, null); else File.Move(temp, _path);
        }

        private static string Write(Report r) => Json.Write(new Dictionary<string, object?>
        {
            ["a"] = r.Artist, ["b"] = r.Album, ["t"] = r.Title, ["p"] = r.ProgressPercent, ["w"] = r.WatchedPercent,
            ["s"] = r.TimestampUtc.HasValue ? Json.Time(r.TimestampUtc.Value) : null, ["d"] = r.DeviceName,
        });

        private static Report? Parse(string line)
        {
            var o = Json.ReadObject(line);
            var ts = Json.Str(o, "s");
            if (Json.Str(o, "t") is not { } title || ts == null
                || !DateTime.TryParse(ts, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when))
                return null;
            return new Report
            {
                IsCompletion = true, Title = title, Artist = Json.Str(o, "a") ?? "", Album = Json.Str(o, "b") ?? "",
                ProgressPercent = Json.Num(o, "p") ?? 0, WatchedPercent = Json.Num(o, "w") ?? 50,
                TimestampUtc = DateTime.SpecifyKind(when, DateTimeKind.Utc), DeviceName = Json.Str(o, "d") ?? "",
            };
        }
    }
}
