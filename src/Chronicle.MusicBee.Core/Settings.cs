using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Chronicle.MusicBee
{
    public interface ISecretProtector
    {
        string Protect(string plain);
        string? Unprotect(string protectedText);
    }

    /// <summary>Windows DPAPI for the current user: the API key on disk can be read only by this account on this PC.</summary>
    public sealed class DpapiProtector : ISecretProtector
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Chronicle.MusicBee");

        public string Protect(string plain) =>
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

        public string? Unprotect(string protectedText)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser)); }
            catch (Exception) { return null; }
        }
    }

    public sealed class PluginSettings
    {
        public string ServerUrl { get; set; } = "";
        public string DeviceName { get; set; } = Environment.MachineName + " · MusicBee";
        public bool Enabled { get; set; } = true;
        public double FirstReportDelaySec { get; set; } = 3;
        public string ProtectedApiKey { get; set; } = "";

        public const double MinFirstDelay = 1, MaxFirstDelay = 120;

        public void Clamp() => FirstReportDelaySec = Math.Max(MinFirstDelay, Math.Min(MaxFirstDelay, FirstReportDelaySec));

        public static PluginSettings Load(string path)
        {
            if (!File.Exists(path)) return new PluginSettings();
            var o = Json.ReadObject(File.ReadAllText(path, Encoding.UTF8));
            var s = new PluginSettings
            {
                ServerUrl = Json.Str(o, "serverUrl") ?? "",
                ProtectedApiKey = Json.Str(o, "apiKey") ?? "",
            };
            if (Json.Str(o, "deviceName") is { Length: > 0 } d) s.DeviceName = d;
            if (o.TryGetValue("enabled", out var e) && e is bool b) s.Enabled = b;
            if (Json.Num(o, "firstReportDelaySec") is { } f) s.FirstReportDelaySec = f;
            s.Clamp();
            return s;
        }

        public void Save(string path)
        {
            Clamp();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, Json.Write(new Dictionary<string, object?>
            {
                ["serverUrl"] = ServerUrl, ["deviceName"] = DeviceName, ["enabled"] = Enabled,
                ["firstReportDelaySec"] = FirstReportDelaySec, ["apiKey"] = ProtectedApiKey,
            }), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }

        public string? ApiKey(ISecretProtector p) => ProtectedApiKey.Length == 0 ? null : p.Unprotect(ProtectedApiKey);
        public void SetApiKey(string? key, ISecretProtector p) => ProtectedApiKey = string.IsNullOrEmpty(key) ? "" : p.Protect(key!);
    }
}
