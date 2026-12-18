using System;
using System.Collections.Generic;

namespace Chronicle.MusicBee
{
    /// <summary>
    /// Turns readings of the player into reports. No network, no MusicBee types.
    ///
    /// A track is reportable only when it is a file of at least 30 seconds with artist, album and title all tagged and scrobbling
    /// switched on. Live reports (every 30 s after 20 s of real playing) only feed Now Playing: they carry watchedPercent 100 and
    /// a progress below it. One completion report per play is made when the time actually played reaches Last.fm's mark (half the
    /// track or 4 minutes, whichever is first); it is stamped with the moment the play started, the time every other source uses.
    /// </summary>
    public sealed class PlaybackTracker
    {
        private sealed class Play
        {
            public string Url = "";
            public TrackInfo? Track;          // null: not reportable
            public int DurationMs;
            public DateTime StartUtc;
            public bool Started;
            public double PlayedSec;
            public double Pos, MaxPos;
            public bool Completed, Reported, StopSent;
            public DateTime? LastLive, LastTick;
            public PlayerState LastState;
            public double MarkSec;
            public double WatchedPercent;
        }

        private readonly TrackerOptions _o;
        private Play? _cur;

        public PlaybackTracker(TrackerOptions? options = null) { _o = options ?? new TrackerOptions(); }

        /// <summary>Last.fm's mark as the percentage the API takes: 50, or less for a track longer than 8 minutes.</summary>
        public static double WatchedPercentFor(int durationMs) =>
            Math.Max(1, Math.Min(100, Math.Min(50, 240000.0 / durationMs * 100)));

        public List<Report> Tick(Observation obs, DateTime nowUtc)
        {
            var output = new List<Report>();
            var active = obs.State != PlayerState.Stopped && !string.IsNullOrEmpty(obs.FileUrl);
            if (!active) { End(output, nowUtc); return output; }

            var posPct = obs.DurationMs > 0 ? Math.Max(0, Math.Min(100, obs.PositionMs * 100.0 / obs.DurationMs)) : 0;

            // A new file, or the same file played again (repeat-one: it was past the middle and is now back near the start).
            if (_cur != null && (!string.Equals(_cur.Url, obs.FileUrl, StringComparison.Ordinal) || (_cur.MaxPos >= 50 && posPct < 10)))
                End(output, nowUtc);
            _cur ??= Begin(obs, nowUtc);
            var p = _cur;

            if (p.LastTick.HasValue && p.LastState == PlayerState.Playing && obs.State == PlayerState.Playing)
                p.PlayedSec += Math.Max(0, Math.Min((nowUtc - p.LastTick.Value).TotalSeconds, _o.MaxTickSec));
            p.LastTick = nowUtc;
            p.LastState = obs.State;

            // Paused: tell Chronicle at once that this track is no longer playing; on resume the next report is immediate.
            if (obs.State == PlayerState.Paused && p.Track != null && p.Reported && !p.StopSent) { p.StopSent = true; output.Add(Stop()); }
            if (obs.State == PlayerState.Playing && p.StopSent) { p.StopSent = false; p.LastLive = null; }

            if (obs.State == PlayerState.Playing && !p.Started) { p.Started = true; p.StartUtc = nowUtc; }
            p.Pos = posPct;
            p.MaxPos = Math.Max(p.MaxPos, posPct);

            if (p.Track == null || !obs.ScrobbleEnabled) return output;

            if (!p.Completed && p.PlayedSec >= p.MarkSec)
            {
                p.Completed = true;
                output.Add(new Report
                {
                    IsCompletion = true, Artist = p.Track.Artist, Album = p.Track.Album, Title = p.Track.Title,
                    WatchedPercent = p.WatchedPercent,
                    // Never below the mark, so the server cannot read it as less than its own threshold.
                    ProgressPercent = Math.Min(100, Math.Max(p.Pos, p.WatchedPercent)),
                    TimestampUtc = p.StartUtc,
                });
            }

            if (obs.State == PlayerState.Playing && p.PlayedSec >= _o.FirstReportDelaySec
                && (!p.LastLive.HasValue || (nowUtc - p.LastLive.Value).TotalSeconds >= _o.LiveIntervalSec))
                output.Add(Live(p, nowUtc));

            return output;
        }

        /// <summary>The player is closing: anything owed is returned.</summary>
        public List<Report> Shutdown(DateTime nowUtc)
        {
            var output = new List<Report>();
            End(output, nowUtc);
            return output;
        }

        private Play Begin(Observation obs, DateTime now)
        {
            var p = new Play { Url = obs.FileUrl, DurationMs = obs.DurationMs, StartUtc = now };
            TrackInfo? track = null;
            try { track = obs.ReadTrack(); } catch (Exception) { /* an unreadable tag is "not sure": send nothing */ }
            if (track != null && obs.DurationMs >= _o.MinTrackSec * 1000
                && !string.IsNullOrWhiteSpace(track.Artist) && !string.IsNullOrWhiteSpace(track.Album) && !string.IsNullOrWhiteSpace(track.Title))
            {
                p.Track = new TrackInfo { Artist = track.Artist.Trim(), Album = track.Album.Trim(), Title = track.Title.Trim() };
                p.MarkSec = Math.Min(obs.DurationMs / 1000.0 / 2, 240);
                p.WatchedPercent = WatchedPercentFor(obs.DurationMs);
            }
            return p;
        }

        private void End(List<Report> output, DateTime now)
        {
            var p = _cur;
            _cur = null;
            // The track is over (it finished, was skipped, or playback ended): say so, instead of a last progress report.
            if (p?.Track != null && p.Reported && !p.StopSent) output.Add(Stop());
        }

        private static Report Stop() => new Report { IsStop = true };

        private static Report Live(Play p, DateTime now)
        {
            p.Reported = true;
            p.LastLive = now;
            return new Report
            {
                IsCompletion = false, Artist = p.Track!.Artist, Album = p.Track.Album, Title = p.Track.Title,
                WatchedPercent = 100, ProgressPercent = Math.Min(p.Pos, 99.9),
            };
        }
    }
}
