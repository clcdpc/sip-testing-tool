using System.Globalization;

namespace Clc.Sip
{
    public static class Extensions
    {
        public static string ToSipString(this DateTime dt)
        {
            return dt.ToString("yyyyMMdd    HHmmss", CultureInfo.InvariantCulture);
        }

        internal static string ToSipString(this DateTimeOffset instant, TimeZoneInfo zone)
        {
            var local = TimeZoneInfo.ConvertTime(instant, zone).DateTime;
            return zone.IsAmbiguousTime(local)
                ? instant.UtcDateTime.ToString("yyyyMMdd   'Z'HHmmss", CultureInfo.InvariantCulture)
                : local.ToSipString();
        }

        public static string ToY_N(this bool b)
        {
            return b ? "Y" : "N";
        }
    }
}
