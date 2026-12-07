using System.Reflection;

namespace Clc.Sip.MockServer;

internal static class Program
{
    private const string Help = """
        Usage: sip-mock-server [options]

        --profile both|standard|polaris   Profiles to serve (default both)
        --standard-port PORT             Standard SIP2 port (default 6001, 0 assigns a free port)
        --polaris-port PORT              Polaris port (default 6002, 0 assigns a free port)
        --strict-auth                    Require seeded credentials and records
        --delimiter CHAR                 Field separator (one of | ^ ~ ;, default |)
        --encoding NAME                  UTF-8 (default), ISO-8859-1, US-ASCII,
                                         Windows-1252, UTF-16 or UTF-16BE
        --log quiet|normal|verbose        Transaction logging (default normal)
        --fault none|bad-checksum|disconnect
                                         Fault on the first successful checkout per connection
        --help                           Show this help
        --version                        Show the version

        Permissive authentication accepts arbitrary credentials by default for local simulation.
        All listeners bind to IPv4 loopback. Press Ctrl+C to stop.
        """;

    internal static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Help);
            return 0;
        }
        if (args is ["--version"])
        {
            Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]);
            return 0;
        }

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += OnCancel;
        try
        {
            var options = ServerOptions.Parse(args);
            await using var server = new SipMockServer(options, log: Console.Out, cancellationToken: shutdown.Token);
            foreach (var (profile, port) in server.Ports)
            {
                Console.WriteLine($"{(profile == SipProfile.Standard ? "Standard SIP2" : "Polaris")} listening on 127.0.0.1:{port}");
            }
            Console.WriteLine($"Wire settings {options.TextEncoding.WebName}, delimiter '{options.Delimiter}'");
            Console.WriteLine(options.StrictAuth
                ? "Strict authentication requires seeded credentials and records."
                : "Permissive authentication accepts arbitrary credentials for local simulation.");
            if (options.Fault != Fault.None)
            {
                Console.WriteLine($"Checkout fault enabled ({options.Fault}).");
            }
            Console.WriteLine($"Demo login {DemoData.User} / {DemoData.Password}, institution {DemoData.Institution}, terminal and location {DemoData.MainBranch}");
            Console.WriteLine($"Demo patron {DemoData.PrimaryPatron} / {DemoData.PrimaryPin}, available item {DemoData.FirstItem}");
            Console.WriteLine("Press Ctrl+C to stop. Restarting resets the fictional library state.");
            await server.Completion;
            return 0;
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine($"{error.Message} Run with --help for usage.");
            return 2;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }

        void OnCancel(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        }
    }
}
