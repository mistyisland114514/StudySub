using System.IO.Pipes;
using System.Text;

internal static class Program
{
    static async Task<byte[][]> ReadFramesAsync(Stream input, int count)
    {
        var frames = new List<byte[]>();
        for (var i = 0; i < count; i++)
        {
            var header = new byte[4];
            await input.ReadExactlyAsync(header);
            var size = BitConverter.ToInt32(header);
            if (size <= 0 || size > 65536) throw new InvalidDataException("Unexpected frame size.");
            var payload = new byte[size];
            await input.ReadExactlyAsync(payload);
            frames.Add(payload);
        }
        return frames.ToArray();
    }

    static async Task CheckNamedPipeFramesAndAckOrderAsync()
    {
        var pipeName = "studysub-writer-probe-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536);
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
        var connect = client.ConnectAsync(5000);
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await connect;

        var expected = new[] { Encoding.UTF8.GetBytes("one"), Enumerable.Range(0, 257).Select(i => (byte)i).ToArray() };
        var acknowledgements = 0;
        foreach (var payload in expected)
        {
            await FramedPipeWriter.WriteFrameAndAcknowledgeAsync(server, payload, CancellationToken.None, () =>
            {
                acknowledgements++;
                return Task.CompletedTask;
            });
        }
        var actual = await ReadFramesAsync(client, expected.Length).WaitAsync(TimeSpan.FromSeconds(5));
        if (acknowledgements != expected.Length) throw new InvalidOperationException("Each complete flushed frame must produce exactly one ACK callback.");
        if (!actual.Select(Convert.ToHexString).SequenceEqual(expected.Select(Convert.ToHexString)))
            throw new InvalidOperationException("Named-pipe frame payload did not match the input bytes.");
        Console.WriteLine("namedPipeFrames=2 payloadBytes=" + expected.Sum(frame => frame.Length) + " ackCallbacks=" + acknowledgements);
    }

    static async Task CheckWriteStageFailuresAsync()
    {
        foreach (var stage in new[] { "length-header", "pcm-payload", "flush" })
        {
            var stream = new FailingStream(stage);
            var acknowledged = false;
            try
            {
                await FramedPipeWriter.WriteFrameAndAcknowledgeAsync(stream, new byte[] { 1, 2, 3, 4 },
                    CancellationToken.None, () => { acknowledged = true; return Task.CompletedTask; });
                throw new InvalidOperationException("Expected the pipe write to fail at " + stage + ".");
            }
            catch (FramedPipeWriteException error)
            {
                if (error.Stage != stage || error.OriginalExceptionType != typeof(IOException).FullName)
                    throw new InvalidOperationException($"Expected {stage} IOException; got {error.Stage} {error.OriginalExceptionType}.");
                if (acknowledged) throw new InvalidOperationException("A failed frame must not be acknowledged.");
            }
        }
        Console.WriteLine("writeStageFailures=3 ackSuppressed=true");
    }

    static async Task CheckDisconnectedClientAsync()
    {
        var pipeName = "studysub-writer-disconnect-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536);
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
        var connect = client.ConnectAsync(5000);
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await connect;
        client.Dispose();
        var acknowledged = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await FramedPipeWriter.WriteFrameAndAcknowledgeAsync(server, new byte[65536], timeout.Token,
                () => { acknowledged = true; return Task.CompletedTask; });
            throw new InvalidOperationException("Disconnected named-pipe client unexpectedly accepted a full frame.");
        }
        catch (FramedPipeWriteException error)
        {
            if (error.Stage is not ("length-header" or "pcm-payload" or "flush"))
                throw new InvalidOperationException("Disconnect error did not identify a write phase.");
            if (acknowledged) throw new InvalidOperationException("A disconnected frame must not be acknowledged.");
            Console.WriteLine("disconnectedClientStage=" + error.Stage + " exception=" + error.OriginalExceptionType + " hresult=" + error.OriginalHResult);
        }
    }

    static async Task Main()
    {
        await CheckNamedPipeFramesAndAckOrderAsync();
        await CheckWriteStageFailuresAsync();
        await CheckDisconnectedClientAsync();
    }

    private sealed class FailingStream(string stage) : Stream
    {
        private int _writes;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { if (stage == "flush") throw new IOException("fixture failure"); }
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            if (stage == "flush") throw new IOException("fixture failure");
            return Task.CompletedTask;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _writes++;
            if ((stage == "length-header" && _writes == 1) || (stage == "pcm-payload" && _writes == 2))
                throw new IOException("fixture failure");
            return ValueTask.CompletedTask;
        }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
