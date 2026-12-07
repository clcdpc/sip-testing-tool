using System.Globalization;
using System.Text;

namespace Clc.Sip.MockServer;

internal enum SipProfile { Standard, Polaris }
internal enum LogLevel { Quiet, Normal, Verbose }
internal enum Fault { None, BadChecksum, Disconnect }

internal sealed record ServerOptions
{
    internal int? StandardPort { get; init; } = 6001;
    internal int? PolarisPort { get; init; } = 6002;
    internal char Delimiter { get; init; } = '|';
    internal Encoding TextEncoding { get; init; } = GetEncoding("utf-8");
    internal LogLevel LogLevel { get; init; } = LogLevel.Normal;
    internal Fault Fault { get; init; }
    internal bool StrictAuth { get; init; }

    internal static ServerOptions Parse(string[] args)
    {
        var options = new ServerOptions();
        var profile = "both";
        var seen = new HashSet<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (option == "--strict-auth")
            {
                if (!seen.Add(option))
                {
                    throw new ArgumentException("Specify --strict-auth once.");
                }
                options = options with { StrictAuth = true };
                continue;
            }
            if (option is not ("--profile" or "--standard-port" or "--polaris-port" or "--delimiter" or "--encoding" or "--log" or "--fault"))
            {
                throw new ArgumentException($"Unknown option {option}.");
            }
            if (!seen.Add(option) || i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Specify {option} once with a value.");
            }

            var value = args[++i];
            switch (option)
            {
                case "--profile":
                    profile = value is "both" or "standard" or "polaris" ? value
                        : throw new ArgumentException("--profile requires both, standard or polaris.");
                    break;
                case "--standard-port":
                    options = options with { StandardPort = ReadPort(option, value) };
                    break;
                case "--polaris-port":
                    options = options with { PolarisPort = ReadPort(option, value) };
                    break;
                case "--delimiter":
                    options = options with { Delimiter = value.Length == 1 ? value[0] : '\0' };
                    break;
                case "--encoding":
                    options = options with { TextEncoding = GetEncoding(value) };
                    break;
                case "--log":
                    options = options with { LogLevel = value switch
                    {
                        "quiet" => LogLevel.Quiet, "normal" => LogLevel.Normal, "verbose" => LogLevel.Verbose,
                        _ => throw new ArgumentException("--log requires quiet, normal or verbose.")
                    } };
                    break;
                case "--fault":
                    options = options with { Fault = value switch
                    {
                        "none" => Fault.None, "bad-checksum" => Fault.BadChecksum, "disconnect" => Fault.Disconnect,
                        _ => throw new ArgumentException("--fault requires none, bad-checksum or disconnect.")
                    } };
                    break;
            }
        }

        options = profile switch
        {
            "standard" => options with { PolarisPort = null },
            "polaris" => options with { StandardPort = null },
            _ => options
        };
        options.Validate();
        return options;
    }

    internal void Validate()
    {
        if (StandardPort is null && PolarisPort is null)
        {
            throw new ArgumentException("Enable at least one profile.");
        }
        if (StandardPort is < 0 or > 65535 || PolarisPort is < 0 or > 65535)
        {
            throw new ArgumentException("Invalid listener port.");
        }
        if (StandardPort is > 0 && StandardPort == PolarisPort)
        {
            throw new ArgumentException("Standard and Polaris cannot use the same listener port.");
        }
        if (Delimiter is not ('|' or '^' or '~' or ';'))
        {
            throw new ArgumentException("--delimiter requires one of |, ^, ~ or ;.");
        }
        if (TextEncoding.CodePage is not (65001 or 28591 or 20127 or 1252 or 1200 or 1201))
        {
            throw new ArgumentException("Use UTF-8, ISO-8859-1, US-ASCII, Windows-1252, UTF-16 or UTF-16BE.");
        }
    }

    private static int ReadPort(string option, string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 0 and <= 65535
            ? port : throw new ArgumentException($"{option} requires a port from 0 through 65535.");

    private static Encoding GetEncoding(string name)
    {
        try
        {
            return Encoding.GetEncoding(name, new EncoderReplacementFallback("?"), DecoderFallback.ExceptionFallback);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new ArgumentException("Unknown text encoding. Use --help for supported encodings.");
        }
    }

    static ServerOptions() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
}
