using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Chronicle.MusicBee;
using Xunit;

namespace Chronicle.MusicBee.Tests
{
    public class SenderQueueClientTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "mbtests-" + Guid.NewGuid().ToString("N"));
        public SenderQueueClientTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

        private static readonly DateTime T = new DateTime(2026, 12, 18, 20, 0, 0, DateTimeKind.Utc);

        private static Report Completion(string title, DateTime? start = null) => new Report
        {
            IsCompletion = true, Artist = "Moby", Album = "Play", Title = title, ProgressPercent = 52, WatchedPercent = 50, TimestampUtc = start ?? T,
        };

        private static Report Live(string title) => new Report { Artist = "Moby", Album = "Play", Title = title, ProgressPercent = 30, WatchedPercent = 100 };

        private sealed class FakeTransport : IScrobbleTransport
        {
            public Queue<SendResult> Results = new Queue<SendResult>();
            public List<Report> Sent = new List<Report>();
            public Task<SendResult> SendAsync(Report r, CancellationToken ct)
            {
                Sent.Add(r);
                return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : new SendResult { Outcome = SendOutcome.Ok });
            }
        }

        private static SendResult R(SendOutcome o, TimeSpan? wait = null) => new SendResult { Outcome = o, Wait = wait, Detail = o.ToString() };

        // ── queue ────────────────────────────────────────────────────────────

        [Fact]
        public void TheQueue_SurvivesARestart_InOrder_AndKeepsTheStartTime()
        {
            var path = Path.Combine(_dir, "q.jsonl");
            var q = new ReportQueue(path);
            q.Enqueue(Completion("One", T)); q.Enqueue(Completion("Two", T.AddMinutes(4)));

            var again = new ReportQueue(path);
            Assert.Equal(2, again.Count);
            var first = again.Peek()!;
            Assert.Equal("One", first.Title);
            Assert.Equal(T, first.TimestampUtc);
            Assert.True(first.IsCompletion);
        }

        [Fact]
        public void TheQueue_NeverHoldsTheSamePlayTwice_AndDropsTheOldestPastItsCap()
        {
            var q = new ReportQueue(Path.Combine(_dir, "q.jsonl"), capacity: 3);
            q.Enqueue(Completion("A")); q.Enqueue(Completion("A"));
            Assert.Equal(1, q.Count);
            for (var i = 0; i < 5; i++) q.Enqueue(Completion("T" + i, T.AddMinutes(i + 1)));
            Assert.Equal(3, q.Count);
            Assert.Equal("T2", q.Peek()!.Title);
        }

        // ── sender ───────────────────────────────────────────────────────────

        private Sender Make(FakeTransport t, Func<DateTime> now, out ReportQueue q)
        {
            q = new ReportQueue(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".jsonl"));
            return new Sender(t, q, "PC · MusicBee", now);
        }

        [Fact]
        public async Task ACompletion_IsQueuedFirst_ThenSent_AndCarriesTheDeviceName()
        {
            var t = new FakeTransport(); var clock = T;
            var s = Make(t, () => clock, out var q);
            s.Submit(Completion("One"));
            Assert.Equal(1, q.Count);

            await s.ProcessOnceAsync(default);

            Assert.Equal(0, q.Count);
            Assert.Equal("PC · MusicBee", t.Sent.Single().DeviceName);
            Assert.Equal(LinkState.Connected, s.Status.State);
        }

        [Fact]
        public async Task WhenChronicleIsDown_TheCompletionStays_AndIsRetriedAfterTheBackoff()
        {
            var t = new FakeTransport(); var clock = T;
            t.Results.Enqueue(R(SendOutcome.Retry));
            var s = Make(t, () => clock, out var q);
            s.Submit(Completion("One"));

            await s.ProcessOnceAsync(default);
            Assert.Equal(1, q.Count);
            Assert.Equal(LinkState.Retrying, s.Status.State);

            clock = clock.AddSeconds(10);                      // inside the 30 s backoff: nothing is tried
            await s.ProcessOnceAsync(default);
            Assert.Single(t.Sent);

            clock = clock.AddSeconds(31);
            await s.ProcessOnceAsync(default);
            Assert.Equal(0, q.Count);
            Assert.Equal(2, t.Sent.Count);
        }

        [Fact]
        public async Task TheBackoffDoubles_UpToTenMinutes_AndRetryAfterIsHonoured()
        {
            var t = new FakeTransport(); var clock = T;
            var s = Make(t, () => clock, out _);
            s.Submit(Completion("One"));
            foreach (var expected in new[] { 30, 60, 120, 240, 480, 600, 600 })
            {
                t.Results.Enqueue(R(SendOutcome.Retry));
                await s.ProcessOnceAsync(default);
                var before = t.Sent.Count;
                clock = clock.AddSeconds(expected - 1);
                await s.ProcessOnceAsync(default);
                Assert.Equal(before, t.Sent.Count);            // still waiting
                clock = clock.AddSeconds(2);
            }
            t.Results.Enqueue(R(SendOutcome.Retry, TimeSpan.FromSeconds(120)));
            await s.ProcessOnceAsync(default);
            var n = t.Sent.Count;
            clock = clock.AddSeconds(119);
            await s.ProcessOnceAsync(default);
            Assert.Equal(n, t.Sent.Count);
        }

        [Fact]
        public async Task A401_StopsEverything_KeepsTheQueue_AndResumesWhenRepaired()
        {
            var t = new FakeTransport(); var clock = T;
            t.Results.Enqueue(R(SendOutcome.Unauthorized));
            var s = Make(t, () => clock, out var q);
            s.Submit(Completion("One"));

            await s.ProcessOnceAsync(default);
            Assert.Equal(LinkState.Unauthorized, s.Status.State);
            clock = clock.AddHours(1);
            await s.ProcessOnceAsync(default);
            Assert.Single(t.Sent);                              // nothing more is tried
            Assert.Equal(1, q.Count);

            s.ResumeAfterRepair();
            await s.ProcessOnceAsync(default);
            Assert.Equal(0, q.Count);
        }

        [Fact]
        public async Task AnyOther4xx_DropsThatOneReport_AndCarriesOn()
        {
            var t = new FakeTransport(); var clock = T;
            t.Results.Enqueue(R(SendOutcome.Drop));
            var s = Make(t, () => clock, out var q);
            s.Submit(Completion("Bad")); s.Submit(Completion("Good", T.AddMinutes(5)));

            await s.ProcessOnceAsync(default);

            Assert.Equal(0, q.Count);
            Assert.Equal(new[] { "Bad", "Good" }, t.Sent.Select(r => r.Title).ToArray());
        }

        [Fact]
        public async Task OnlyTheNewestLiveReport_IsSent_AndAStaleOneIsNot()
        {
            var t = new FakeTransport(); var clock = T;
            var s = Make(t, () => clock, out _);
            s.Submit(Live("Old")); s.Submit(Live("New"));
            await s.ProcessOnceAsync(default);
            Assert.Equal("New", t.Sent.Single().Title);

            s.Submit(Live("Stale"));
            clock = clock.AddMinutes(5);
            await s.ProcessOnceAsync(default);
            Assert.Single(t.Sent);
        }

        [Fact]
        public async Task ALiveReport_IsNeverQueued_WhenChronicleIsDown()
        {
            var t = new FakeTransport(); var clock = T;
            t.Results.Enqueue(R(SendOutcome.Retry));
            var s = Make(t, () => clock, out var q);
            s.Submit(Live("Now"));
            await s.ProcessOnceAsync(default);
            Assert.Equal(0, q.Count);
        }

        // ── client ───────────────────────────────────────────────────────────

        private sealed class Handler : HttpMessageHandler
        {
            public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
            public HttpRequestMessage? Last; public string? LastBody;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Last = request;
                LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                return Respond(request);
            }
        }

        [Fact]
        public async Task ACompletion_IsPostedWithTheKey_TheThreeNames_TheMark_AndTheStartTime()
        {
            var h = new Handler();
            using var c = new ChronicleClient("chronicle.local:8888/", "chr_live_abc", h);
            var report = Completion("Porcelain", new DateTime(2026, 12, 18, 20, 31, 7, 412, DateTimeKind.Utc));
            report.DeviceName = "PC · MusicBee";

            var r = await c.SendAsync(report, default);

            Assert.Equal(SendOutcome.Ok, r.Outcome);
            Assert.Equal("http://chronicle.local:8888/api/v1/scrobble", h.Last!.RequestUri!.ToString());
            Assert.Equal("chr_live_abc", h.Last.Headers.GetValues("X-API-Key").Single());
            var body = Json.ReadObject(h.LastBody!);
            Assert.Equal("track", body["mediaType"]);
            Assert.Equal("Moby", body["artistName"]); Assert.Equal("Play", body["albumName"]); Assert.Equal("Porcelain", body["title"]);
            Assert.Equal(50.0, Convert.ToDouble(body["watchedPercent"]));
            Assert.Equal("2026-12-18T20:31:07.412Z", body["timestamp"]);
        }

        [Fact]
        public async Task AStop_GoesToTheStoppedCall_WithOnlyTheDeviceName()
        {
            var h = new Handler();
            using var c = new ChronicleClient("http://x", "k", h);
            var r = await c.SendAsync(new Report { IsStop = true, DeviceName = "PC · MusicBee" }, default);
            Assert.Equal(SendOutcome.Ok, r.Outcome);
            Assert.EndsWith("/api/v1/scrobble/stopped", h.Last!.RequestUri!.AbsolutePath);
            var body = Json.ReadObject(h.LastBody!);
            Assert.Single(body);
            Assert.Equal("PC · MusicBee", body["deviceName"]);
        }

        [Fact]
        public async Task AStop_IsNeverQueued_AndSupersedesALiveReportNotYetSent()
        {
            var t = new FakeTransport(); var clock = T;
            var s = Make(t, () => clock, out var q);
            s.Submit(Live("Now")); s.Submit(new Report { IsStop = true });
            await s.ProcessOnceAsync(default);
            Assert.True(t.Sent.Single().IsStop);
            Assert.Equal(0, q.Count);
        }

        [Fact]
        public void ALiveReport_CarriesNoTimestamp()
        {
            var body = ChronicleClient.Payload(Live("Song"));
            Assert.False(body.ContainsKey("timestamp"));
            Assert.Equal(100.0, Convert.ToDouble(body["watchedPercent"]));
        }

        [Theory]
        [InlineData(200, SendOutcome.Ok)]
        [InlineData(401, SendOutcome.Unauthorized)]
        [InlineData(429, SendOutcome.Retry)]
        [InlineData(408, SendOutcome.Retry)]
        [InlineData(503, SendOutcome.Retry)]
        [InlineData(422, SendOutcome.Drop)]
        [InlineData(404, SendOutcome.Drop)]
        public async Task EachStatus_IsHandledAsTheGuideSays(int status, SendOutcome expected)
        {
            var h = new Handler { Respond = _ => new HttpResponseMessage((HttpStatusCode)status) };
            using var c = new ChronicleClient("http://x", "k", h);
            Assert.Equal(expected, (await c.SendAsync(Completion("T"), default)).Outcome);
        }

        [Fact]
        public async Task ANetworkFailure_IsRetried_NotDropped()
        {
            var h = new Handler { Respond = _ => throw new HttpRequestException("down") };
            using var c = new ChronicleClient("http://x", "k", h);
            var r = await c.SendAsync(Completion("T"), default);
            Assert.Equal(SendOutcome.Retry, r.Outcome);
            Assert.DoesNotContain("T", r.Detail);               // an error class only, never a title
        }

        [Fact]
        public async Task TheClockSkew_IsReadFromTheDateHeader()
        {
            var h = new Handler { Respond = _ => { var m = new HttpResponseMessage(HttpStatusCode.OK); m.Headers.Date = DateTimeOffset.UtcNow.AddMinutes(-5); return m; } };
            using var c = new ChronicleClient("http://x", "k", h);
            await c.SendAsync(Completion("T"), default);
            Assert.InRange(c.ClockSkew!.Value.TotalMinutes, -5.1, -4.9);
        }

        [Fact]
        public async Task Pairing_ReadsTheCode_AndPollsForTheKey()
        {
            var h = new Handler();
            h.Respond = req => req.Method == HttpMethod.Post
                ? Ok("{\"success\":true,\"data\":{\"code\":\"abc\",\"displayCode\":\"AB-12\",\"verificationUrl\":\"http://x/a/abc\",\"expiresInSeconds\":600}}")
                : Ok("{\"success\":true,\"data\":{\"status\":\"approved\",\"apiKey\":\"chr_live_k\"}}");
            using var c = new ChronicleClient("http://x", null, h);

            var start = await c.StartPairingAsync("PC · MusicBee", default);
            var poll = await c.PollPairingAsync(start.Code, default);

            Assert.Equal("AB-12", start.DisplayCode);
            Assert.Equal("approved", poll.Status);
            Assert.Equal("chr_live_k", poll.ApiKey);
        }

        private static HttpResponseMessage Ok(string body) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

        [Theory]
        [InlineData("chronicle.local", true)]
        [InlineData("http://192.168.1.5:8888", true)]
        [InlineData("https://chronicle.example.com/app", true)]
        [InlineData("", false)]
        [InlineData("ftp://x", false)]
        public void AnAddress_IsUsedAsTyped(string text, bool ok) => Assert.Equal(ok, ChronicleClient.LooksLikeAddress(text));

        // ── settings ─────────────────────────────────────────────────────────

        private sealed class Plain : ISecretProtector
        {
            public string Protect(string plain) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("P:" + plain));
            public string? Unprotect(string text)
            {
                var plain = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(text));
                return plain.StartsWith("P:") ? plain.Substring(2) : null;
            }
        }

        [Fact]
        public void Settings_RoundTrip_KeepTheKeyOnlyInProtectedForm_AndClampTheDelay()
        {
            var path = Path.Combine(_dir, "s.json");
            var s = new PluginSettings { ServerUrl = "http://x", DeviceName = "PC · MusicBee", FirstReportDelaySec = 0 };
            s.SetApiKey("chr_live_secret", new Plain());
            s.Save(path);

            Assert.DoesNotContain("chr_live_secret", File.ReadAllText(path));
            var back = PluginSettings.Load(path);
            Assert.Equal("chr_live_secret", back.ApiKey(new Plain()));
            Assert.Equal(PluginSettings.MinFirstDelay, back.FirstReportDelaySec);
        }

        [Fact]
        public void TheRealProtector_RoundTrips_AndRefusesGarbage()
        {
            var p = new DpapiProtector();
            var text = p.Protect("chr_live_secret");
            Assert.DoesNotContain("chr_live_secret", text);
            Assert.Equal("chr_live_secret", p.Unprotect(text));
            Assert.Null(p.Unprotect("not base64!"));
        }
    }
}
