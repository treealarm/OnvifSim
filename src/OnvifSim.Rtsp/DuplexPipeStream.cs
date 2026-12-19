using System.Buffers;
using System.IO.Pipelines;

namespace OnvifSim.Rtsp;

// A Stream over an IDuplexPipe: reads come from its Input, writes go to its Output. The RTSP
// connection can then run over a non-socket transport such as the RTSP-over-HTTP tunnel.
internal sealed class DuplexPipeStream(IDuplexPipe pipe) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => pipe.Output.FlushAsync().AsTask().GetAwaiter().GetResult();

    public override Task FlushAsync(CancellationToken cancellationToken) => pipe.Output.FlushAsync(cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var result = await pipe.Input.ReadAsync(cancellationToken);
            var sequence = result.Buffer;
            if (sequence.IsEmpty)
            {
                pipe.Input.AdvanceTo(sequence.Start, sequence.End);
                if (result.IsCompleted) return 0;
                continue;
            }
            int length = (int)Math.Min(buffer.Length, sequence.Length);
            sequence.Slice(0, length).CopyTo(buffer.Span);
            pipe.Input.AdvanceTo(sequence.GetPosition(length));
            return length;
        }
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await pipe.Output.WriteAsync(buffer, cancellationToken);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
