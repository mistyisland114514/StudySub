using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("HostPipeWriterProbe")]

internal sealed class FramedPipeWriteException : IOException
{
    internal string Stage { get; }
    internal string OriginalExceptionType { get; }
    internal int OriginalHResult { get; }

    internal FramedPipeWriteException(string stage, Exception inner)
        : base($"Named-pipe frame write failed during {stage} ({inner.GetType().FullName}, HRESULT 0x{inner.HResult:X8}).", inner)
    {
        Stage = stage;
        OriginalExceptionType = inner.GetType().FullName ?? inner.GetType().Name;
        OriginalHResult = inner.HResult;
    }
}

internal static class FramedPipeWriter
{
    internal static async Task WriteFrameAndAcknowledgeAsync(
        Stream output,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken,
        Func<Task> sendAcknowledgement)
    {
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        try { await output.WriteAsync(header, cancellationToken); }
        catch (Exception error) { throw new FramedPipeWriteException("length-header", error); }

        try { await output.WriteAsync(payload, cancellationToken); }
        catch (Exception error) { throw new FramedPipeWriteException("pcm-payload", error); }

        try { await output.FlushAsync(cancellationToken); }
        catch (Exception error) { throw new FramedPipeWriteException("flush", error); }

        await sendAcknowledgement();
    }
}
