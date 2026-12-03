using System.Text.RegularExpressions;
using Clc.Sip;

namespace sip_console;

public class SipResponse
{
    public SipConsoleCommand Command { get; init; }
    public string Received { get; init; }
    public long ResponseTime { get; init; }
    public SipChecksumStatus ChecksumStatus { get; init; }
    public bool IsSuccess => FailureReason == null;

    private readonly Lazy<string> failure;
    internal string FailureReason => failure.Value;

    private string Evaluate(Regex matcher)
    {
        if (ChecksumStatus == SipChecksumStatus.Missing)
            return "The required response checksum is missing.";
        if (ChecksumStatus == SipChecksumStatus.Invalid)
            return "The response checksum is invalid or malformed.";

        try
        {
            return matcher != null && !matcher.IsMatch(Received) ? "The response did not match the success expression." : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return "Response matching exceeded its deadline.";
        }
    }

    public SipResponse()
    {
        failure = new(() => Evaluate(Command.CreateSuccessMatcher()));
    }

    public SipResponse(SipConsoleCommand command, string received, long responseTime)
        : this(command, received, responseTime, command.CreateSuccessMatcher()) { }

    internal SipResponse(SipConsoleCommand command, string received, long responseTime, Regex matcher)
    {
        Command = command;
        Received = received;
        ResponseTime = responseTime;
        failure = new(() => Evaluate(matcher));
    }

    public override string ToString() => $"{Command.Name} - {IsSuccess} - {Received}";
}
