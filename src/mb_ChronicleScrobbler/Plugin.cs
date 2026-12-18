using System;
using System.IO;
using System.Net;
using System.Windows.Forms;
using Chronicle.MusicBee;

namespace MusicBeePlugin
{
    /// <summary>
    /// Chronicle scrobbler for MusicBee. Reads the player once a second on MusicBee's own thread, turns that into reports
    /// (see PlaybackTracker) and hands them to a background sender. It never blocks MusicBee and never lets an exception out.
    /// </summary>
    public class Plugin
    {
        public enum PluginType { Unknown = 0, General = 1, LyricsRetrieval = 2, ArtworkRetrieval = 3, PanelView = 4, DataStream = 5, InstantMessenger = 6, Storage = 7 }
        public enum ReceiveNotificationFlags { StartupOnly = 0, PlayerEvents = 1, DataStreamEvents = 2, TagEvents = 4 }
        public enum PluginCloseReason { MusicBeeClosing = 1, UserDisabled = 2, StopNoUnload = 3 }
        public enum NotificationType
        {
            PluginStartup = 0, TrackChanged = 1, PlayStateChanged = 2, TrackChanging = 16, ShutdownStarted = 17,
        }

        public class PluginInfo
        {
            public short PluginInfoVersion;
            public PluginType Type;
            public string Name = "";
            public string Description = "";
            public string Author = "";
            public string TargetApplication = "";
            public short VersionMajor;
            public short VersionMinor;
            public short Revision;
            public short MinInterfaceVersion;
            public short MinApiRevision;
            public ReceiveNotificationFlags ReceiveNotifications;
            public int ConfigurationPanelHeight;
        }

        private readonly PluginInfo _about = new PluginInfo();
        private MusicBeeHost? _host;
        private PlaybackTracker? _tracker;
        private Sender? _sender;
        private ChronicleClient? _client;
        private PluginSettings _settings = new PluginSettings();
        private readonly ISecretProtector _protector = new DpapiProtector();
        private System.Threading.Timer? _timer;
        private int _pending;
        private ConfigPanel? _panel;
        private string _dir = "";
        private bool _firstTickLogged;
        private string _lastShape = "";

        private static string TagShape(Observation o)
        {
            var t = o.ReadTrack();
            return t == null ? "none" : (t.Artist.Trim().Length > 0 ? "A" : "-") + (t.Album.Trim().Length > 0 ? "B" : "-") + (t.Title.Trim().Length > 0 ? "T" : "-");
        }

        private string SettingsPath => Path.Combine(_dir, "ChronicleScrobbler.json");
        private string QueuePath => Path.Combine(_dir, "ChronicleScrobbler.queue.jsonl");

        public PluginInfo Initialise(IntPtr apiInterfacePtr)
        {
            _about.PluginInfoVersion = 1;
            _about.Name = "Chronicle scrobbler";
            _about.Description = "Reports what MusicBee plays to your Chronicle server: Now Playing while it plays, one play when it counts.";
            _about.Author = "Chronicle Contributors";
            _about.TargetApplication = "Chronicle";
            _about.Type = PluginType.General;
            _about.VersionMajor = 1; _about.VersionMinor = 0; _about.Revision = 0;
            _about.MinInterfaceVersion = MusicBeeHost.MinInterfaceVersion;
            _about.MinApiRevision = MusicBeeHost.MinApiRevision;
            _about.ReceiveNotifications = ReceiveNotificationFlags.PlayerEvents;
            _about.ConfigurationPanelHeight = ConfigPanel.PanelHeight;

            Log.Init(Path.GetTempPath());
            Log.Write("Initialise called");
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                _host = MusicBeeHost.Create(apiInterfacePtr, out var problem);
                if (_host == null) { Log.Write(problem); return _about; }

                _dir = _host.StoragePath();
                Log.Init(_dir);
                Log.Write("starting; MusicBee interface " + _host.InterfaceVersion + "." + _host.ApiRevision);
                _settings = PluginSettings.Load(SettingsPath);
                _tracker = NewTracker();
                StartSender();

                // MusicBee initialises plugins on a thread with no message loop, so a WinForms timer would never fire. A plain timer
                // wakes once a second and hands the reading to MusicBee's main window thread (one at a time, never queued up).
                _timer = new System.Threading.Timer(_ => Pulse(), null, 1000, 1000);
            }
            catch (Exception ex) { Log.Write("start failed: " + ex.GetType().Name + " " + ex.Message); }
            return _about;
        }

        private PlaybackTracker NewTracker() => new PlaybackTracker(new TrackerOptions { FirstReportDelaySec = _settings.FirstReportDelaySec });

        /// <summary>(Re)builds the connection from the saved settings: nothing runs until an address and a key are present.</summary>
        internal void StartSender()
        {
            try
            {
                _sender?.Stop(TimeSpan.FromSeconds(1));
                _client?.Dispose();
                _sender = null; _client = null;
                var key = _settings.ApiKey(_protector);
                if (!_settings.Enabled || string.IsNullOrWhiteSpace(_settings.ServerUrl) || string.IsNullOrEmpty(key)) return;
                _client = new ChronicleClient(_settings.ServerUrl, key);
                _sender = new Sender(_client, new ReportQueue(QueuePath), _settings.DeviceName);
                _sender.Start();
                Log.Write("connected to the configured Chronicle address; queue " + _sender.Status.Queued);
            }
            catch (Exception ex) { Log.Write("sender failed: " + ex.GetType().Name); }
        }

        private void Pulse()
        {
            try
            {
                if (System.Threading.Interlocked.Exchange(ref _pending, 1) == 1) return;
                var form = Application.OpenForms.Count > 0 ? Application.OpenForms[0] : null;
                if (form != null && form.IsHandleCreated && !form.IsDisposed)
                    form.BeginInvoke(new Action(() => { try { Tick(); } finally { _pending = 0; } }));
                else { try { Tick(); } finally { _pending = 0; } }
            }
            catch (Exception) { _pending = 0; }
        }

        private void Tick()
        {
            try
            {
                if (_host == null || _tracker == null || _sender == null) return;
                var obs = _host.Observe();
                if (!_firstTickLogged) { _firstTickLogged = true; Log.Write("reading the player"); }
                var shape = obs.State + "/" + (obs.DurationMs / 1000) + "s/scrobble=" + obs.ScrobbleEnabled + "/tags=" + TagShape(obs);
                if (shape != _lastShape) { _lastShape = shape; Log.Write("player: " + shape); }
                foreach (var r in _tracker.Tick(obs, DateTime.UtcNow)) { Log.Write("report: " + (r.IsCompletion ? "completion" : r.IsStop ? "stop" : "live")); _sender.Submit(r); }
            }
            catch (Exception ex) { Log.Write("tick failed: " + ex.GetType().Name); }
        }

        public void ReceiveNotification(string sourceFileUrl, NotificationType type)
        {
            try
            {
                switch (type)
                {
                    case NotificationType.TrackChanging:
                    case NotificationType.TrackChanged:
                    case NotificationType.PlayStateChanged:
                        Tick();
                        break;
                    case NotificationType.ShutdownStarted:
                        Finish();
                        break;
                }
            }
            catch (Exception ex) { Log.Write("notification failed: " + ex.GetType().Name); }
        }

        private void Finish()
        {
            _timer?.Dispose(); _timer = null;
            Tick();
            if (_tracker != null && _sender != null)
                foreach (var r in _tracker.Shutdown(DateTime.UtcNow)) _sender.Submit(r);
            _sender?.Stop(TimeSpan.FromSeconds(3));
            Log.Write("stopped");
        }

        public bool Configure(IntPtr panelHandle)
        {
            try
            {
                if (panelHandle == IntPtr.Zero) return false;
                _panel = new ConfigPanel(this, (Panel)Control.FromHandle(panelHandle), _settings, _protector);
                return true;
            }
            catch (Exception ex) { Log.Write("settings page failed: " + ex.GetType().Name); return false; }
        }

        public void SaveSettings()
        {
            try
            {
                if (_panel == null) return;
                _panel.Apply(_settings);
                _settings.Save(SettingsPath);
                _tracker = NewTracker();
                StartSender();
            }
            catch (Exception ex) { Log.Write("save failed: " + ex.GetType().Name); }
        }

        /// <summary>The pairing page stored a new key: save at once, the user should not have to press OK for a key to count.</summary>
        internal void KeyPaired(string key)
        {
            _settings.SetApiKey(key, _protector);
            _settings.Save(SettingsPath);
            StartSender();
        }

        internal SenderStatus? SenderStatus => _sender?.Status;
        internal TimeSpan? ClockSkew => _client?.ClockSkew;
        internal string SettingsFile => SettingsPath;

        public void Close(PluginCloseReason reason)
        {
            try { if (reason != PluginCloseReason.StopNoUnload) Finish(); } catch (Exception) { }
            _timer?.Dispose(); _timer = null;
        }

        public void Uninstall()
        {
            try { File.Delete(SettingsPath); File.Delete(QueuePath); } catch (Exception) { }
        }
    }
}
