using System;
using System.Threading;
using System.Threading.Tasks;

namespace Chronicle.MusicBee
{
    public enum LinkState { Idle, Connected, Retrying, Unauthorized }

    public sealed class SenderStatus
    {
        public LinkState State;
        public int Queued;
        public string LastError = "";
        public DateTime? LastSuccessUtc;
    }

    /// <summary>
    /// Everything that touches the network, on one background thread: completions go to the durable queue first (so none is lost)
    /// and are sent oldest first; the newest live report is sent if it is still fresh. 401 stops everything and keeps the queue;
    /// 429 and 5xx back off (30 s doubling to 10 minutes, or Retry-After); any other 4xx drops that one report.
    /// </summary>
    public sealed class Sender : IDisposable
    {
        private readonly IScrobbleTransport _transport;
        private readonly ReportQueue _queue;
        private readonly Func<DateTime> _now;
        private readonly string _device;
        private readonly object _lock = new object();
        private Report? _pendingLive;
        private DateTime _pendingLiveAt;
        private DateTime _nextAttempt = DateTime.MinValue;
        private int _failures;
        private bool _unauthorized;
        private readonly SenderStatus _status = new SenderStatus();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private Thread? _thread;
        private volatile bool _stop;

        /// <summary>A live report older than this is no longer "now playing" and is not sent.</summary>
        public static readonly TimeSpan LiveFreshness = TimeSpan.FromSeconds(60);

        public Sender(IScrobbleTransport transport, ReportQueue queue, string deviceName, Func<DateTime>? now = null)
        {
            _transport = transport; _queue = queue; _device = deviceName; _now = now ?? (() => DateTime.UtcNow);
        }

        public SenderStatus Status
        {
            get { lock (_lock) return new SenderStatus { State = _status.State, Queued = _queue.Count, LastError = _status.LastError, LastSuccessUtc = _status.LastSuccessUtc }; }
        }

        public void Submit(Report r)
        {
            r.DeviceName = _device;
            if (r.IsCompletion) _queue.Enqueue(r);
            else lock (_lock) { _pendingLive = r; _pendingLiveAt = _now(); }
            _signal.Set();
        }

        /// <summary>The key was replaced or the user chose to try again.</summary>
        public void ResumeAfterRepair() { lock (_lock) { _unauthorized = false; _failures = 0; _nextAttempt = DateTime.MinValue; } _signal.Set(); }

        /// <summary>One pass: the freshest live report, then the queue from the oldest. Returns true when work remains.</summary>
        public async Task<bool> ProcessOnceAsync(CancellationToken ct)
        {
            lock (_lock) { if (_unauthorized || _now() < _nextAttempt) return _queue.Count > 0; }

            Report? live;
            lock (_lock) { live = _pendingLive; _pendingLive = null; if (live != null && _now() - _pendingLiveAt > LiveFreshness) live = null; }
            if (live != null && !await Apply(await _transport.SendAsync(live, ct).ConfigureAwait(false), isLive: true)) return _queue.Count > 0;

            for (var sent = 0; sent < 25 && _queue.Peek() is { } head; sent++)
            {
                var result = await _transport.SendAsync(head, ct).ConfigureAwait(false);
                if (!await Apply(result, isLive: false)) break;
                _queue.RemoveFirst();
            }
            return _queue.Count > 0;
        }

        // False: stop this pass (and keep the report if it is a queued one).
        private Task<bool> Apply(SendResult r, bool isLive)
        {
            lock (_lock)
            {
                switch (r.Outcome)
                {
                    case SendOutcome.Ok:
                        _failures = 0; _status.State = LinkState.Connected; _status.LastError = ""; _status.LastSuccessUtc = _now();
                        return Task.FromResult(true);
                    case SendOutcome.Drop:
                        _status.LastError = r.Detail;               // this one report is refused for good; the link itself is fine
                        return Task.FromResult(true);
                    case SendOutcome.Unauthorized:
                        _unauthorized = true; _status.State = LinkState.Unauthorized; _status.LastError = "401";
                        return Task.FromResult(false);
                    default:
                        _failures++;
                        var wait = r.Wait ?? TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, _failures - 1), 600));
                        _nextAttempt = _now() + wait;
                        _status.State = LinkState.Retrying; _status.LastError = r.Detail;
                        return Task.FromResult(false);
                }
            }
        }

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Chronicle scrobbler" };
            _thread.Start();
        }

        private void Loop()
        {
            while (!_stop)
            {
                _signal.WaitOne(2000);
                if (_stop) break;
                try { ProcessOnceAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception ex) { lock (_lock) _status.LastError = ex.GetType().Name; }
            }
        }

        /// <summary>Tries to send what is owed before MusicBee closes; anything left stays in the queue for next time.</summary>
        public void Stop(TimeSpan flushFor)
        {
            var until = DateTime.UtcNow + flushFor;
            try
            {
                while (DateTime.UtcNow < until && ProcessOnceAsync(CancellationToken.None).GetAwaiter().GetResult() && _status.State != LinkState.Retrying && !_unauthorized) { }
            }
            catch (Exception) { }
            _stop = true; _signal.Set();
        }

        public void Dispose() { _stop = true; _signal.Set(); _signal.Dispose(); }
    }
}
