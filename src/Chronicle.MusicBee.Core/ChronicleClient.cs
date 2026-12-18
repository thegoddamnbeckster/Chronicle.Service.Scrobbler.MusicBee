using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Chronicle.MusicBee
{
    public enum SendOutcome { Ok, Retry, Drop, Unauthorized }

    public sealed class SendResult
    {
        public SendOutcome Outcome { get; set; }
        public TimeSpan? Wait { get; set; }
        /// <summary>An error class (a status code or an exception type), never any title, name or key.</summary>
        public string Detail { get; set; } = "";
        public DateTime? ServerDateUtc { get; set; }
    }

    public interface IScrobbleTransport
    {
        Task<SendResult> SendAsync(Report report, CancellationToken ct);
    }

    public sealed class PairingStart
    {
        public string Code = "", DisplayCode = "", VerificationUrl = "";
        public int ExpiresInSeconds;
    }

    public sealed class PairingPoll
    {
        public string Status = "";
        public string? ApiKey;
    }

    /// <summary>Chronicle's HTTP API as a scrobbler uses it: the scrobble call, and device pairing. The address is used as typed.</summary>
    public sealed class ChronicleClient : IScrobbleTransport, IDisposable
    {
        private readonly HttpClient _http;
        private readonly string _root;

        public ChronicleClient(string serverUrl, string? apiKey, HttpMessageHandler? handler = null)
        {
            var url = (serverUrl ?? "").Trim().TrimEnd('/');
            if (url.Length > 0 && url.IndexOf("://", StringComparison.Ordinal) < 0) url = "http://" + url;
            _root = url;
            _http = handler == null ? new HttpClient() : new HttpClient(handler);
            _http.Timeout = TimeSpan.FromSeconds(15);
            if (!string.IsNullOrEmpty(apiKey)) _http.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        }

        public static bool LooksLikeAddress(string text) =>
            Uri.TryCreate(text.IndexOf("://", StringComparison.Ordinal) < 0 ? "http://" + text.Trim() : text.Trim(), UriKind.Absolute, out var u)
            && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(u.Host);

        /// <summary>The newest difference between Chronicle's clock and this PC's, from the Date header of the last reply.</summary>
        public TimeSpan? ClockSkew { get; private set; }

        internal static Dictionary<string, object?> Payload(Report r)
        {
            var d = new Dictionary<string, object?>
            {
                ["title"] = r.Title, ["mediaType"] = "track", ["artistName"] = r.Artist, ["albumName"] = r.Album,
                ["progressPercent"] = Math.Round(r.ProgressPercent, 2), ["watchedPercent"] = Math.Round(r.WatchedPercent, 4),
                ["deviceName"] = r.DeviceName,
            };
            if (r.TimestampUtc.HasValue) d["timestamp"] = Json.Time(r.TimestampUtc.Value);
            return d;
        }

        public async Task<SendResult> SendAsync(Report report, CancellationToken ct)
        {
            try
            {
                if (report.IsStop)
                {
                    using var stop = new StringContent(Json.Write(new Dictionary<string, object?> { ["deviceName"] = report.DeviceName }), Encoding.UTF8, "application/json");
                    using var stopped = await _http.PostAsync(_root + "/api/v1/scrobble/stopped", stop, ct).ConfigureAwait(false);
                    NoteDate(stopped);
                    return Classify(stopped);
                }
                using var content = new StringContent(Json.Write(Payload(report)), Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync(_root + "/api/v1/scrobble", content, ct).ConfigureAwait(false);
                NoteDate(response);
                return Classify(response);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return new SendResult { Outcome = SendOutcome.Retry, Detail = ex.GetType().Name }; }
        }

        private void NoteDate(HttpResponseMessage response)
        {
            if (response.Headers.Date is { } d) ClockSkew = d.UtcDateTime - DateTime.UtcNow;
        }

        internal static SendResult Classify(HttpResponseMessage response)
        {
            var code = (int)response.StatusCode;
            var r = new SendResult { ServerDateUtc = response.Headers.Date?.UtcDateTime, Detail = "HTTP " + code };
            if (response.IsSuccessStatusCode) r.Outcome = SendOutcome.Ok;
            else if (response.StatusCode == HttpStatusCode.Unauthorized) r.Outcome = SendOutcome.Unauthorized;
            else if (code == 429)
            {
                r.Outcome = SendOutcome.Retry;
                r.Wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60);
            }
            else if (code == 408 || code >= 500) r.Outcome = SendOutcome.Retry;
            else r.Outcome = SendOutcome.Drop;           // any other 4xx: this report will never be accepted
            return r;
        }

        // ── pairing (the guide's "Pairing") ─────────────────────────────────

        public async Task<PairingStart> StartPairingAsync(string deviceName, CancellationToken ct)
        {
            using var content = new StringContent(Json.Write(new Dictionary<string, object?> { ["deviceName"] = deviceName }), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(_root + "/api/v1/auth/device", content, ct).ConfigureAwait(false);
            NoteDate(response);
            if (response.StatusCode == (HttpStatusCode)429)
                throw new PairingException("Too many pairing attempts. Try again in a few minutes.");
            var data = Json.Obj(Json.ReadObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false)), "data");
            if (!response.IsSuccessStatusCode || data == null)
                throw new PairingException("That address did not answer like Chronicle (HTTP " + (int)response.StatusCode + ").");
            return new PairingStart
            {
                Code = Json.Str(data, "code") ?? "", DisplayCode = Json.Str(data, "displayCode") ?? "",
                VerificationUrl = Json.Str(data, "verificationUrl") ?? "", ExpiresInSeconds = (int)(Json.Num(data, "expiresInSeconds") ?? 0),
            };
        }

        public async Task<PairingPoll> PollPairingAsync(string code, CancellationToken ct)
        {
            using var response = await _http.GetAsync(_root + "/api/v1/auth/device/" + Uri.EscapeDataString(code) + "/poll", ct).ConfigureAwait(false);
            if (response.StatusCode == (HttpStatusCode)429) return new PairingPoll { Status = "pending" };
            var data = Json.Obj(Json.ReadObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false)), "data");
            return new PairingPoll { Status = Json.Str(data, "status") ?? "unknown", ApiKey = Json.Str(data, "apiKey") };
        }

        public async Task<byte[]?> GetQrAsync(string code, CancellationToken ct)
        {
            using var response = await _http.GetAsync(_root + "/api/v1/auth/device/" + Uri.EscapeDataString(code) + "/qr", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false) : null;
        }

        /// <summary>Checks the key: the account name it belongs to, or null if Chronicle did not accept it.</summary>
        public async Task<string?> WhoAmIAsync(CancellationToken ct)
        {
            using var response = await _http.GetAsync(_root + "/api/v1/users/me", ct).ConfigureAwait(false);
            NoteDate(response);
            if (!response.IsSuccessStatusCode) return null;
            var data = Json.Obj(Json.ReadObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false)), "data");
            return Json.Str(data, "resolvedDisplayName") ?? Json.Str(data, "username") ?? "your account";
        }

        public void Dispose() => _http.Dispose();
    }

    public sealed class PairingException : Exception
    {
        public PairingException(string message) : base(message) { }
    }
}
