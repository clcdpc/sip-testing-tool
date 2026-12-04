namespace Clc.Sip;

internal static class SipChecksum
{
    internal static string Calculate(ReadOnlySpan<byte> bytes)
    {
        var sum = 0;
        foreach (var value in bytes)
        {
            sum = (sum + value) & 0xFFFF;
        }
        return Format(sum);
    }

    internal static string Format(int byteSum) => ((-byteSum) & 0xFFFF).ToString("X4");
}
