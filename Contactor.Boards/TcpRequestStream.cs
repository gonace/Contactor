using System.Net.Sockets;

namespace Contactor.Boards;

/// <summary>
/// The connection of one HTTP request to a board, which <see cref="TcpBoardLine.ConnectAsync"/> gives the client's handler.
/// Closed without any answer, it is aborted, so a command stuck in the network isn't delivered later (issue #711). With an
/// answer the board has got the request, and it closes the normal way.
/// </summary>
internal sealed class TcpRequestStream : Stream
{
    private readonly TcpBoardLine _line;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _inner;
    private volatile bool _answered;
    private int _closed;

    public TcpRequestStream(TcpBoardLine line, TcpClient tcp)
    {
        _line = line;
        _tcp = tcp;
        _inner = tcp.GetStream();
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        _answered |= read > 0;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _answered |= read > 0;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return _inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return _inner.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
        {
            if (_answered)
            {
                _line.Close(_tcp);
            }
            else
            {
                _line.End(_tcp);
            }
        }

        base.Dispose(disposing);
    }
}
