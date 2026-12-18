using System;
using System.Collections.Generic;
using System.Linq;
using Chronicle.MusicBee;
using Xunit;

namespace Chronicle.MusicBee.Tests
{
    /// <summary>The tracker replayed over synthetic recordings of a player (no listening history).</summary>
    public class PlaybackTrackerTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 18, 20, 0, 0, DateTimeKind.Utc);

        private sealed class Player
        {
            public PlaybackTracker Tracker = new PlaybackTracker();
            public List<Report> Out = new List<Report>();
            public int Sec;
            public string Url = "a.mp3";
            public int DurationMs = 240000;
            public TrackInfo? Track = new TrackInfo { Artist = "Moby", Album = "Play", Title = "Porcelain" };
            public bool ScrobbleEnabled = true;
            public int PositionMs;
            public PlayerState State = PlayerState.Playing;

            public void Run(int seconds, PlayerState? state = null, bool advance = true)
            {
                for (var i = 0; i < seconds; i++)
                {
                    Sec++;
                    var s = state ?? State;
                    if (advance && s == PlayerState.Playing) PositionMs += 1000;
                    Out.AddRange(Tracker.Tick(new Observation
                    {
                        State = s, FileUrl = Url, PositionMs = PositionMs, DurationMs = DurationMs,
                        ScrobbleEnabled = ScrobbleEnabled, ReadTrack = () => Track,
                    }, T0.AddSeconds(Sec)));
                }
            }

            public void Change(string url, int durationMs, TrackInfo? track) { Url = url; DurationMs = durationMs; Track = track; PositionMs = 0; }
            public IEnumerable<Report> Lives => Out.Where(r => !r.IsCompletion);
            public IEnumerable<Report> Completions => Out.Where(r => r.IsCompletion);
        }

        [Fact]
        public void ANormalPlay_ReportsLiveEveryThirtySeconds_AndCompletesOnceAtHalf()
        {
            var p = new Player();
            p.Run(130);

            Assert.Single(p.Completions);
            var c = p.Completions.Single();
            Assert.Equal(T0.AddSeconds(1), c.TimestampUtc);          // the moment the play started
            Assert.Equal(50, c.WatchedPercent);
            Assert.True(c.ProgressPercent >= c.WatchedPercent);
            Assert.Equal("Moby", c.Artist); Assert.Equal("Play", c.Album); Assert.Equal("Porcelain", c.Title);
            // live reports: after 3 s of playing, then every 30 s
            Assert.Equal(5, p.Lives.Count());
            Assert.All(p.Lives, r => { Assert.Equal(100, r.WatchedPercent); Assert.True(r.ProgressPercent < r.WatchedPercent); Assert.Null(r.TimestampUtc); });
        }

        [Fact]
        public void ACompletion_IsNeverReportedTwice_ForOnePlay()
        {
            var p = new Player();
            p.Run(239);
            Assert.Single(p.Completions);
        }

        [Fact]
        public void ATenMinuteTrack_CountsAtFourMinutes_NotFive()
        {
            var p = new Player { DurationMs = 600000 };
            p.Run(239);
            Assert.Empty(p.Completions);
            p.Run(2);
            var c = Assert.Single(p.Completions);
            Assert.Equal(40, c.WatchedPercent);                       // 240 s of 600 s
        }

        [Fact]
        public void AThirtyOneSecondTrack_CountsAtHalf()
        {
            var p = new Player { DurationMs = 31000 };
            p.Run(15);
            Assert.Empty(p.Completions);
            p.Run(2);
            Assert.Single(p.Completions);
        }

        [Fact]
        public void ASkipBeforeTheFirstReport_SendsNothing()
        {
            var p = new Player();
            p.Run(2);
            p.Change("b.mp3", 200000, new TrackInfo { Artist = "A", Album = "B", Title = "C" });
            p.Run(2);
            Assert.Empty(p.Out);                                      // nothing was announced, so nothing needs ending
        }

        [Fact]
        public void ASkipAfterTheFirstReport_SaysTheTrackEnded_AndNoCompletion()
        {
            var p = new Player();
            p.Run(40);
            var before = p.Out.Count;
            p.Change("b.mp3", 200000, new TrackInfo { Artist = "A", Album = "B", Title = "C" });
            p.Run(1);

            Assert.Equal(before + 1, p.Out.Count);                    // the old track's end
            Assert.True(p.Out.Last().IsStop);
            Assert.Empty(p.Completions);
        }

        [Fact]
        public void PausedTime_IsNotListening_AndNothingIsSentWhilePaused()
        {
            var p = new Player();
            p.Run(100);
            Assert.Empty(p.Completions);
            var live = p.Out.Count;
            p.Run(600, PlayerState.Paused, advance: false);
            Assert.Equal(live + 1, p.Out.Count);                      // one stop at the pause, then silence
            Assert.True(p.Out.Last().IsStop);
            Assert.Empty(p.Completions);
            p.Run(30);
            Assert.Single(p.Completions);                             // 100 + 30 s of listening reached 120 s
        }

        [Fact]
        public void ASeekPastTheMiddle_WithoutListening_IsNotAPlay()
        {
            var p = new Player();
            p.Run(10);
            p.PositionMs = 200000;
            p.Run(5);
            Assert.Empty(p.Completions);
        }

        [Fact]
        public void ARepeatOfTheSameFile_IsANewPlay()
        {
            var p = new Player { DurationMs = 100000 };
            p.Run(60);                                                // completes at 50 s
            Assert.Single(p.Completions);
            p.PositionMs = 0;                                         // repeat-one: same file, back to the start
            p.Run(60);
            Assert.Equal(2, p.Completions.Count());
            Assert.NotEqual(p.Completions.First().TimestampUtc, p.Completions.Last().TimestampUtc);
        }

        [Fact]
        public void AStream_ATrackUnderThirtySeconds_AndATrackWithoutAnAlbum_AreNeverReported()
        {
            var stream = new Player { DurationMs = 0 };
            stream.Run(300);
            Assert.Empty(stream.Out);

            var shortTrack = new Player { DurationMs = 29000 };
            shortTrack.Run(29);
            Assert.Empty(shortTrack.Out);

            var noAlbum = new Player { Track = new TrackInfo { Artist = "A", Album = " ", Title = "T" } };
            noAlbum.Run(300);
            Assert.Empty(noAlbum.Out);

            var unreadable = new Player { Track = null };
            unreadable.Run(300);
            Assert.Empty(unreadable.Out);
        }

        [Fact]
        public void ScrobblingSwitchedOff_SendsNothing()
        {
            var p = new Player { ScrobbleEnabled = false };
            p.Run(300);
            Assert.Empty(p.Out);
        }

        [Fact]
        public void AStalledUiThread_CannotInventListening()
        {
            var p = new Player();
            p.Run(1);
            p.Sec += 3000;                                            // fifty minutes with no tick
            p.Run(1);
            Assert.Empty(p.Completions);
        }

        [Fact]
        public void ClosingMidTrack_AfterReporting_SendsTheLastLiveReport()
        {
            var p = new Player();
            p.Run(60);
            var last = p.Tracker.Shutdown(T0.AddSeconds(p.Sec + 20));
            var r = Assert.Single(last);
            Assert.True(r.IsStop);
        }

        [Fact]
        public void NoLiveReport_CanEverReachItsOwnMark_AndEveryCompletionIsAtOrAboveItsMark()
        {
            foreach (var dur in new[] { 31000, 90000, 240000, 480000, 1800000 })
            {
                var p = new Player { DurationMs = dur };
                p.Run(dur / 1000);
                Assert.All(p.Lives, r => Assert.True(r.ProgressPercent < r.WatchedPercent));
                Assert.All(p.Completions, r => Assert.True(r.ProgressPercent >= r.WatchedPercent));
            }
        }

        [Fact]
        public void ThePositionLeftOverFromThePreviousTrack_CountsForNothing()
        {
            var p = new Player();
            p.Run(30);
            p.Change("b.mp3", 200000, new TrackInfo { Artist = "A", Album = "B", Title = "C" });
            p.PositionMs = 150000;                                    // stale position: the new track has not really started
            p.Run(1);
            p.PositionMs = 1000;
            p.Run(10);
            Assert.Empty(p.Completions);
        }

        [Fact]
        public void ALoadingState_IsNotPlayingTime()
        {
            var p = new Player();
            p.Run(200, PlayerState.Loading, advance: false);
            Assert.Empty(p.Out);
        }

        [Fact]
        public void ATrackThatRunsOut_IsFollowedByAStop_ThenTheNextTrackAnnouncesItself()
        {
            var p = new Player { DurationMs = 60000 };
            p.Run(61);                                                // plays to the end, then the next file loads
            p.Change("b.mp3", 200000, new TrackInfo { Artist = "A", Album = "B", Title = "C" });
            p.Run(5);

            var kinds = p.Out.Select(r => r.IsStop ? "stop" : r.IsCompletion ? "done" : "live").ToArray();
            Assert.Contains("stop", kinds);
            Assert.Equal("live", kinds.Last());                       // the new track is announced within seconds
            Assert.Equal("C", p.Out.Last().Title);
        }

        [Fact]
        public void ResumingAfterAPause_AnnouncesTheTrackAgainAtOnce()
        {
            var p = new Player();
            p.Run(10);
            p.Run(5, PlayerState.Paused, advance: false);
            var before = p.Lives.Count();
            p.Run(1);
            Assert.Equal(before + 1, p.Lives.Count());
        }
    }
}
