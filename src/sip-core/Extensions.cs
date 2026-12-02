using System.Globalization;

namespace Clc.Sip
{
    public static class Extensions
    {
        public static string ToSipString(this DateTime dt)
        {
            return dt.ToString("yyyyMMdd    HHmmss", CultureInfo.InvariantCulture);
        }

        public static string ToY_N(this bool b)
        {
            return b ? "Y" : "N";
        }
    }
}
