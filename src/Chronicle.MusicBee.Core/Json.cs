using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace Chronicle.MusicBee
{
    /// <summary>JSON through the framework's own serializer, so nothing but the plugin DLL has to sit in MusicBee's folder.</summary>
    internal static class Json
    {
        private static JavaScriptSerializer Make() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public static string Write(object value) => Make().Serialize(value);

        public static Dictionary<string, object?> ReadObject(string text)
        {
            try { return Make().Deserialize<Dictionary<string, object?>>(text) ?? new Dictionary<string, object?>(); }
            catch (Exception) { return new Dictionary<string, object?>(); }
        }

        public static Dictionary<string, object?>? Obj(Dictionary<string, object?> o, string key) =>
            o.TryGetValue(key, out var v) ? v as Dictionary<string, object?> : null;

        public static string? Str(Dictionary<string, object?>? o, string key) =>
            o != null && o.TryGetValue(key, out var v) ? v as string : null;

        public static double? Num(Dictionary<string, object?>? o, string key) =>
            o != null && o.TryGetValue(key, out var v) && v != null && !(v is string) && !(v is bool)
                ? Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) : (double?)null;

        public static string Time(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }
}
