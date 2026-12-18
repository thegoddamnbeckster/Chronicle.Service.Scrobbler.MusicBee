using System;

namespace Chronicle.MusicBee
{
    public enum PlayerState { Stopped, Loading, Playing, Paused }

    /// <summary>What the player says a file is. Names are exactly as tagged.</summary>
    public sealed class TrackInfo
    {
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public string Title { get; set; } = "";
    }

    /// <summary>One reading of the player.</summary>
    public sealed class Observation
    {
        public PlayerState State { get; set; }
        public string FileUrl { get; set; } = "";
        public int PositionMs { get; set; }
        public int DurationMs { get; set; }
        public bool ScrobbleEnabled { get; set; } = true;
        /// <summary>Reads the tags; called only when a new play begins.</summary>
        public Func<TrackInfo?> ReadTrack { get; set; } = () => null;
    }

    /// <summary>What goes to Chronicle. A live report feeds Now Playing and can never mark a play; a completion is the play.</summary>
    public sealed class Report
    {
        public bool IsCompletion { get; set; }
        /// <summary>The track has ended (finished, skipped, paused or stopped): Now Playing drops this device at once. Names nothing.</summary>
        public bool IsStop { get; set; }
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public string Title { get; set; } = "";
        public double ProgressPercent { get; set; }
        public double WatchedPercent { get; set; }
        /// <summary>Completion only: when the play started (UTC). Live reports carry none (Chronicle's clock).</summary>
        public DateTime? TimestampUtc { get; set; }
        public string DeviceName { get; set; } = "";
    }

    public sealed class TrackerOptions
    {
        public double FirstReportDelaySec { get; set; } = 3;
        public double LiveIntervalSec { get; set; } = 30;
        public double MinTrackSec { get; set; } = 30;
        public double FinalReportMinGapSec { get; set; } = 15;
        /// <summary>One tick never counts as more play time than this, so a stalled UI thread cannot invent listening.</summary>
        public double MaxTickSec { get; set; } = 5;
    }
}
