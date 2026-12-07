using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Clc.Sip.MockServer;

internal sealed class SipMockServer : IAsyncDisposable
{
    private const int MaximumClientsPerProfile = 32;
    private readonly CancellationTokenSource shutdown;
    private readonly ServerOptions options;
    private readonly TimeProvider clock;
    private readonly TextWriter? log;

    internal IReadOnlyDictionary<SipProfile, int> Ports { get; }
    internal Task Completion { get; }

    internal SipMockServer(ServerOptions options, TimeProvider? clock = null, TextWriter? log = null,
        CancellationToken cancellationToken = default)
    {
        options.Validate();
        this.options = options;
        this.clock = clock ?? TimeProvider.System;
        this.log = log is null ? null : TextWriter.Synchronized(log);

        var bindings = new Dictionary<SipProfile, TcpListener>();
        var ports = new OrderedDictionary<SipProfile, int>();
        (SipProfile Profile, int? Port)[] requestedListeners =
        [
            (SipProfile.Standard, options.StandardPort),
            (SipProfile.Polaris, options.PolarisPort)
        ];
        try
        {
            // Claim fixed ports before the OS can assign them to a port-0 listener.
            foreach (var (profile, port) in requestedListeners.OrderBy(listener => listener.Port == 0))
            {
                Bind(profile, port);
            }
        }
        catch
        {
            foreach (var binding in bindings.Values)
            {
                binding.Stop();
            }
            throw;
        }
        Ports = ports;
        shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Completion = Task.WhenAll(bindings.Select(binding => ListenAsync(binding.Key, binding.Value)));

        void Bind(SipProfile profile, int? port)
        {
            if (port is not int number)
            {
                return;
            }

            var listener = new TcpListener(IPAddress.Loopback, number);
            bindings.Add(profile, listener);
            try
            {
                listener.Start(MaximumClientsPerProfile);
            }
            catch (SocketException error)
            {
                throw new InvalidOperationException($"Could not bind {profile} on 127.0.0.1:{number} ({error.SocketErrorCode}).", error);
            }
            ports.Add(profile, ((IPEndPoint)listener.LocalEndpoint).Port);
        }
    }

    private async Task ListenAsync(SipProfile profile, TcpListener listener)
    {
        var clients = new List<Task>();
        var token = shutdown.Token;
        try
        {
            var library = new MockLibrary(profile, options.Delimiter, clock, options.StrictAuth);
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                if (clients.Count >= MaximumClientsPerProfile)
                {
                    Log(profile, LogLevel.Normal, "Connection refused. Client limit reached.");
                    client.Dispose();
                    continue;
                }
                clients.Add(ServeAsync(client, profile, library, token));
            }
        }
        catch (Exception error) when (token.IsCancellationRequested && error is OperationCanceledException or SocketException)
        {
        }
        catch (SocketException error)
        {
            throw new InvalidOperationException($"{profile} listener stopped unexpectedly ({error.SocketErrorCode}).", error);
        }
        finally
        {
            shutdown.Cancel();
            listener.Stop();
            await Task.WhenAll(clients);
        }
    }

    private async Task ServeAsync(TcpClient client, SipProfile profile, MockLibrary library, CancellationToken shutdownToken)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken))
        {
            var token = deadline.Token;
            var wire = new SipFrameReader(options.TextEncoding);
            var terminal = new TerminalSession();
            byte[]? lastResponse = null;
            byte[]? lastTransactionResponse = null;
            var replayKey = RandomNumberGenerator.GetBytes(32);
            byte[]? lastFingerprint = null;
            char? lastSequence = null;
            bool? errorDetection = null;
            var faultApplied = false;

            Log(profile, LogLevel.Verbose, "Client connected.");
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                while (true)
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(5));
                    var frame = await wire.ReadAsync(stream, token);
                    if (frame is null)
                    {
                        break;
                    }
                    token.ThrowIfCancellationRequested();
                    var request = SipWire.Parse(frame.Value.Span, options, clock.LocalTimeZone, out var checksummed);
                    if (request is null || errorDetection is bool enabled && enabled != checksummed)
                    {
                        Log(profile, LogLevel.Normal, "Rejected a malformed frame or checksum mode mismatch. Requested SC resend (96).");
                        lastResponse = SipWire.Encode("96", options.TextEncoding, errorDetection == true || checksummed);
                        await stream.WriteAsync(lastResponse, token);
                        continue;
                    }

                    if (request.Code == "97")
                    {
                        Log(profile, LogLevel.Normal, "SIP 97. Resending the previous response, if available.");
                        lastResponse ??= SipWire.Encode("96", options.TextEncoding, checksummed);
                        await stream.WriteAsync(lastResponse, token);
                        continue;
                    }
                    errorDetection ??= checksummed;

                    // Compare exact retries without retaining credentials in the replay cache.
                    var fingerprint = request.Sequence.HasValue
                        ? HMACSHA256.HashData(replayKey, MemoryMarshal.AsBytes(request.Payload.AsSpan())) : null;
                    if (request.Sequence is char current && lastSequence is char previous)
                    {
                        if (current == previous && fingerprint.AsSpan().SequenceEqual(lastFingerprint))
                        {
                            Log(profile, LogLevel.Normal, $"SIP {request.Code}. Repeated request.");
                            if (lastTransactionResponse is not null)
                            {
                                lastResponse = lastTransactionResponse;
                                await stream.WriteAsync(lastResponse, token);
                            }
                            continue;
                        }
                        if (current != (previous == '9' ? '0' : previous + 1))
                        {
                            Log(profile, LogLevel.Normal, $"SIP {request.Code}. Unexpected sequence number. Requested SC resend (96).");
                            lastResponse = SipWire.Encode("96", options.TextEncoding, checksummed);
                            await stream.WriteAsync(lastResponse, token);
                            continue;
                        }
                    }

                    lastSequence = request.Sequence;
                    lastFingerprint = fingerprint;
                    lastTransactionResponse = null;
                    if (library.Execute(request, terminal) is not CommandReply reply)
                    {
                        Log(profile, LogLevel.Normal, $"SIP {request.Code}. Ignored unsupported command.");
                        continue;
                    }

                    Log(profile, LogLevel.Normal, $"SIP {request.Code} {(reply.Accepted ? "accepted" : "rejected")}. {reply.Outcome}");
                    lastResponse = lastTransactionResponse = SipWire.Encode(reply.Body, options.TextEncoding, checksummed, request.Sequence);
                    var packet = lastResponse;
                    if (!faultApplied && request.Code == "11" && reply.Accepted)
                    {
                        if (options.Fault == Fault.Disconnect)
                        {
                            Log(profile, LogLevel.Normal, "Simulated disconnect after checkout committed.");
                            return;
                        }
                        if (options.Fault == Fault.BadChecksum && checksummed)
                        {
                            Log(profile, LogLevel.Normal, "Simulated checksum failure after checkout committed.");
                            faultApplied = true;
                            packet = SipWire.Encode(reply.Body, options.TextEncoding, checksummed, request.Sequence, corruptChecksum: true);
                        }
                    }
                    await stream.WriteAsync(packet, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (!shutdownToken.IsCancellationRequested)
                {
                    Log(profile, LogLevel.Verbose, "Client timed out.");
                }
            }
            catch (InvalidDataException error)
            {
                Log(profile, LogLevel.Normal, error.Message);
            }
            catch (Exception error) when (error is IOException or SocketException)
            {
                Log(profile, LogLevel.Verbose, "Client disconnected during I/O.");
            }
            finally
            {
                Log(profile, LogLevel.Verbose, "Client disconnected.");
            }
        }
    }

    private void Log(SipProfile profile, LogLevel level, string message)
    {
        if (options.LogLevel >= level)
        {
            log?.WriteLine($"[{profile}] {message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        shutdown.Cancel();
        try
        {
            await Completion;
        }
        finally
        {
            shutdown.Dispose();
        }
    }
}
