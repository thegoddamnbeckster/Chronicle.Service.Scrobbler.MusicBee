using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Chronicle.MusicBee;

namespace MusicBeePlugin
{
    /// <summary>
    /// The plugin's page in MusicBee's preferences: the server address, the device name, pairing (the user approves a code in a
    /// browser; the plugin never sees a password), and a status line. Everything runs on MusicBee's UI thread; the network calls
    /// are awaited, never blocked on.
    /// </summary>
    internal sealed class ConfigPanel
    {
        public const int PanelHeight = 330;

        private readonly Plugin _plugin;
        private readonly PluginSettings _settings;
        private readonly ISecretProtector _protector;
        private readonly TextBox _server = new TextBox { Width = 330 };
        private readonly TextBox _device = new TextBox { Width = 330 };
        private readonly CheckBox _enabled = new CheckBox { Text = "Report what I play to Chronicle", AutoSize = true };
        private readonly NumericUpDown _delay = new NumericUpDown { Minimum = (decimal)PluginSettings.MinFirstDelay, Maximum = (decimal)PluginSettings.MaxFirstDelay, Width = 60 };
        private readonly Button _pair = new Button { Text = "Connect to Chronicle…", AutoSize = true };
        private readonly Button _disconnect = new Button { Text = "Disconnect", AutoSize = true };
        private readonly Label _status = new Label { AutoSize = false, Width = 520, Height = 54 };
        private readonly Label _code = new Label { AutoSize = true, Font = new Font(SystemFonts.DefaultFont.FontFamily, 14, FontStyle.Bold) };
        private readonly LinkLabel _link = new LinkLabel { AutoSize = true };
        private readonly PictureBox _qr = new PictureBox { Width = 110, Height = 110, SizeMode = PictureBoxSizeMode.Zoom };
        private readonly System.Windows.Forms.Timer _refresh = new System.Windows.Forms.Timer { Interval = 2000 };
        private CancellationTokenSource? _pairing;

        public ConfigPanel(Plugin plugin, Panel host, PluginSettings settings, ISecretProtector protector)
        {
            _plugin = plugin; _settings = settings; _protector = protector;
            host.Controls.Clear();
            var y = 6;
            Label L(string t, int top) { var l = new Label { Text = t, AutoSize = true, Left = 4, Top = top + 3 }; host.Controls.Add(l); return l; }
            void At(Control c, int left, int top) { c.Left = left; c.Top = top; host.Controls.Add(c); }

            L("Chronicle address", y); At(_server, 150, y); y += 28;
            L("This device is called", y); At(_device, 150, y); y += 28;
            At(_enabled, 150, y); y += 26;
            L("Start reporting after", y); At(_delay, 150, y); At(new Label { Text = "seconds of listening (a track skipped sooner is not reported)", AutoSize = true }, 218, y + 3); y += 30;
            At(_pair, 4, y); At(_disconnect, 170, y); y += 34;
            At(_code, 4, y); At(_link, 4, y + 28); At(_qr, 400, y - 6); y += 56;
            At(_status, 4, y);

            _server.Text = settings.ServerUrl;
            _device.Text = settings.DeviceName;
            _enabled.Checked = settings.Enabled;
            _delay.Value = (decimal)Math.Max(PluginSettings.MinFirstDelay, Math.Min(PluginSettings.MaxFirstDelay, settings.FirstReportDelaySec));
            _link.LinkClicked += (s, e) => { try { Process.Start(_link.Text); } catch (Exception) { } };
            _pair.Click += async (s, e) => await PairAsync();
            _disconnect.Click += (s, e) => { _pairing?.Cancel(); _plugin.KeyPaired(""); ClearPairing(); Refresh(); };
            _refresh.Tick += (s, e) => Refresh();
            host.Disposed += (s, e) => { _refresh.Stop(); _refresh.Dispose(); _pairing?.Cancel(); };
            _refresh.Start();
            Refresh();
        }

        public void Apply(PluginSettings target)
        {
            target.ServerUrl = _server.Text.Trim();
            target.DeviceName = string.IsNullOrWhiteSpace(_device.Text) ? Environment.MachineName + " · MusicBee" : _device.Text.Trim();
            target.Enabled = _enabled.Checked;
            target.FirstReportDelaySec = (double)_delay.Value;
        }

        private void ClearPairing() { _code.Text = ""; _link.Text = ""; _qr.Image = null; }

        private void Refresh()
        {
            var hasKey = _settings.ApiKey(_protector) != null;
            _disconnect.Enabled = hasKey;
            var st = _plugin.SenderStatus;
            string text;
            if (!hasKey) text = "Not connected. Enter your Chronicle address, then choose Connect.";
            else if (st == null) text = "Connected, but reporting is switched off or the address is empty.";
            else
            {
                text = st.State == Chronicle.MusicBee.LinkState.Unauthorized
                    ? "Chronicle no longer accepts this device. Choose Connect to register it again; finished plays are kept until then."
                    : st.State == Chronicle.MusicBee.LinkState.Retrying ? "Chronicle cannot be reached right now (" + st.LastError + "). Finished plays are kept and sent when it is back."
                    : "Connected.";
                text += "  Waiting to send: " + st.Queued + ".";
                if (st.LastSuccessUtc.HasValue) text += "  Last sent " + st.LastSuccessUtc.Value.ToLocalTime().ToString("HH:mm:ss") + ".";
            }
            if (_plugin.ClockSkew is { } skew && Math.Abs(skew.TotalMinutes) > 2)
                text += "  This PC's clock differs from Chronicle's by " + Math.Round(Math.Abs(skew.TotalMinutes)) + " minutes, so the same play from another source may be counted twice.";
            _status.Text = text;
        }

        private async Task PairAsync()
        {
            if (!ChronicleClient.LooksLikeAddress(_server.Text)) { _status.Text = "Enter the address of your Chronicle server first (for example chronicle.local:8888)."; return; }
            _pairing?.Cancel();
            var cts = _pairing = new CancellationTokenSource();
            _pair.Enabled = false;
            try
            {
                using var client = new ChronicleClient(_server.Text, null);
                var start = await client.StartPairingAsync(string.IsNullOrWhiteSpace(_device.Text) ? "MusicBee" : _device.Text.Trim(), cts.Token);
                _code.Text = "Code: " + start.DisplayCode;
                _link.Text = start.VerificationUrl;
                try { var png = await client.GetQrAsync(start.Code, cts.Token); if (png != null) _qr.Image = Image.FromStream(new MemoryStream(png)); } catch (Exception) { }
                _status.Text = "Open the address below (or scan the code) and approve this device. Waiting…";
                try { Process.Start(start.VerificationUrl); } catch (Exception) { }

                var until = DateTime.UtcNow.AddSeconds(Math.Max(60, start.ExpiresInSeconds));
                while (DateTime.UtcNow < until && !cts.IsCancellationRequested)
                {
                    await Task.Delay(4000, cts.Token);
                    var poll = await client.PollPairingAsync(start.Code, cts.Token);
                    if (poll.Status == "approved" && !string.IsNullOrEmpty(poll.ApiKey))
                    {
                        Apply(_settings);                       // the address and device name as typed, before the key starts the sender
                        _plugin.KeyPaired(poll.ApiKey!);
                        using var check = new ChronicleClient(_server.Text, poll.ApiKey);
                        var who = await check.WhoAmIAsync(cts.Token);
                        ClearPairing();
                        _status.Text = who == null ? "Approved, but Chronicle did not accept the key. Try Connect again." : "Connected as " + who + ".";
                        return;
                    }
                    if (poll.Status == "denied" || poll.Status == "expired") { ClearPairing(); _status.Text = "The request was " + poll.Status + ". Choose Connect to try again."; return; }
                }
                ClearPairing();
                if (!cts.IsCancellationRequested) _status.Text = "That code ran out. Choose Connect to try again.";
            }
            catch (OperationCanceledException) { }
            catch (PairingException ex) { ClearPairing(); _status.Text = ex.Message; }
            catch (Exception ex) { ClearPairing(); _status.Text = "Could not reach Chronicle at that address (" + ex.GetType().Name + ")."; }
            finally { _pair.Enabled = true; }
        }
    }
}
