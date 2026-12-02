using System.Net;
using System.Net.Sockets;
using System.Text;
using Clc.Sip;

namespace Clc.Sip.Tests;

[TestClass]
[TestCategory("Regression")]
public sealed class SipResponseReaderTests
{
    [TestMethod]
    [DataRow(0)]
    [DataRow(12)]
    [DataRow(-1)]
    public async Task AFrameEndsAtItsCarriageReturn(int bytesInFirstRead)
    {
        const string validLookingPrefix = "98YAY0AZFDD1";
        const string body = validLookingPrefix + "AFFragmented response|AY1AZ";
        var frame = body + sip2.CalculateChecksum(body) + "\r";
        var firstRead = bytesInFirstRead < 0 ? frame.Length - 1 : bytesInFirstRead;
        using var stream = new ChunkedStream(frame, Encoding.UTF8, firstRead);
        var reader = new SipResponseReader();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var (response, checksumPrefixSum) = await reader.ReadAsync(stream, Encoding.UTF8, deadline.Token);

        Assert.AreEqual(frame, response);
        Assert.AreEqual(bytesInFirstRead == 0 ? 1 : 2, stream.ReadCount);
        using var client = new sip2();
        Assert.IsTrue(client.CheckChecksum(validLookingPrefix), "The first fragment must look checksum-valid on its own.");
        Assert.IsTrue(client.CheckChecksum(response));
        Assert.AreEqual(sip2.CalculateChecksum(body), ((-checksumPrefixSum) & 0xFFFF).ToString("X4"));
    }

    [TestMethod]
    [DataRow("98A\r98B\r", 1)]
    [DataRow("98A\r98B\r", 2)]
    [DataRow("98A\r\n98B\r", 1)]
    [DataRow("98A\r\n98B\r", 2)]
    public async Task FramesAndAnOptionalLineFeedCanSpanReads(string input, int totalReads)
    {
        var firstReadBytes = totalReads == 1 ? 0 : input.Length - 2;
        using var stream = new ChunkedStream(input, Encoding.UTF8, firstReadBytes);
        var reader = new SipResponseReader();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var expectedFirst = input.StartsWith("98A\r\n", StringComparison.Ordinal) ? "98A\r\n" : "98A\r";
        Assert.AreEqual(expectedFirst, (await reader.ReadAsync(stream, Encoding.UTF8, deadline.Token)).Text);
        Assert.AreEqual(1, stream.ReadCount);
        Assert.AreEqual("98B\r", (await reader.ReadAsync(stream, Encoding.UTF8, deadline.Token)).Text);
        Assert.AreEqual(totalReads, stream.ReadCount);
    }

    [TestMethod]
    [DataRow("\n98B\r")]
    [DataRow("98B\r")]
    [DataRow("")]
    public async Task ACarriageReturnAtTheFourKiBBoundaryPreservesQueuedBytes(string queuedTail)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);

        var frame = new string('A', 4095) + '\r';
        var bytes = Encoding.UTF8.GetBytes(frame + queuedTail);
        await peer.GetStream().WriteAsync(bytes, deadline.Token);
        while (client.Available < bytes.Length)
        {
            await Task.Delay(1, deadline.Token);
        }

        var reader = new SipResponseReader();
        var stream = client.GetStream();
        var first = await reader.ReadAsync(stream, Encoding.UTF8, deadline.Token);
        Assert.AreEqual(queuedTail.StartsWith('\n') ? frame + '\n' : frame, first.Text);

        if (queuedTail.Length == 0)
        {
            await peer.GetStream().WriteAsync("\n98B\r"u8.ToArray(), deadline.Token);
        }

        Assert.AreEqual("98B\r", (await reader.ReadAsync(stream, Encoding.UTF8, deadline.Token)).Text);
    }

    [TestMethod]
    [DataRow("utf-8", 0)]
    [DataRow("utf-16", 1)]
    [DataRow("utf-16", 2)]
    public async Task ALineFeedOnlyBelongsToTheResponseWhenFullyBuffered(string encodingName, int bufferedLineFeedBytes)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        const string frame = "98YAY0AZFDD1\r";
        var firstRead = encoding.GetByteCount(frame) + bufferedLineFeedBytes;
        using var stream = new ChunkedStream(frame + "\n" + frame, encoding, firstRead);
        var reader = new SipResponseReader();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var first = await reader.ReadAsync(stream, encoding, deadline.Token);
        var expectedFirst = bufferedLineFeedBytes == encoding.GetByteCount("\n") ? frame + "\n" : frame;
        Assert.AreEqual(expectedFirst, first.Text);
        Assert.AreEqual(1, stream.ReadCount);

        var second = await reader.ReadAsync(stream, encoding, deadline.Token);
        Assert.AreEqual(frame, second.Text);
        Assert.AreEqual(0x022F, first.ChecksumPrefixSum);
        Assert.AreEqual(first.ChecksumPrefixSum, second.ChecksumPrefixSum);
    }

    [TestMethod]
    [DataRow("utf-8")]
    [DataRow("utf-16")]
    [DataRow("utf-32")]
    public async Task DecodingHandlesCharactersAndTerminatorsSplitAcrossReads(string encodingName)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        const string frame = "98AF\u010D\U0001F642|\r";
        using var stream = new ChunkedStream(frame, encoding, 1, repeat: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Assert.AreEqual(frame, (await new SipResponseReader().ReadAsync(stream, encoding, deadline.Token)).Text);
    }

    [TestMethod]
    public async Task TheSizeLimitIncludesTheTerminator()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var body = new string('A', SipResponseReader.MaximumResponseBytes - 1);
        using var withinLimit = new ChunkedStream(body + "\r", Encoding.UTF8, 0);
        using var overLimit = new ChunkedStream(body + "A\r", Encoding.UTF8, 0);

        var (response, _) = await new SipResponseReader().ReadAsync(withinLimit, Encoding.UTF8, deadline.Token);
        Assert.AreEqual(SipResponseReader.MaximumResponseBytes, response.Length);
        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await new SipResponseReader().ReadAsync(overLimit, Encoding.UTF8, deadline.Token));
        StringAssert.Contains(error.Message, "1 MiB");
    }

    private sealed class ChunkedStream(string text, Encoding encoding, int chunkSize, bool repeat = false)
        : MemoryStream(encoding.GetBytes(text))
    {
        public int ReadCount { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (chunkSize > 0 && (ReadCount == 0 || repeat))
            {
                buffer = buffer[..Math.Min(buffer.Length, chunkSize)];
            }

            ReadCount++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
