using System.Text.RegularExpressions;
using Clc.Sip;

namespace sip_console;

public class SipResponse
{
    public SipConsoleCommand Command { get; set; }
    public string Received { get; set; }
    public long ResponseTime { get; set; }
    public SipChecksumStatus ChecksumStatus { get; init; }
    public bool IsSuccess => FailureReason == null;

    internal string FailureReason => ChecksumStatus switch
    {
        SipChecksumStatus.Missing => "The required response checksum is missing.",
        SipChecksumStatus.Invalid => "The response checksum is invalid or malformed.",
        _ when !string.IsNullOrWhiteSpace(Command.SuccessRegex) && !Regex.IsMatch(Received, Command.SuccessRegex)
            => "The response did not match the success expression.",
        _ => null
    };

    public SipResponse()
    {
    }

    public SipResponse(SipConsoleCommand command, string received, long responseTime)
    {
        Command = command;
        Received = received;
        ResponseTime = responseTime;
    }

    public override string ToString() => $"{Command.Name} - {IsSuccess} - {Received}";
}
