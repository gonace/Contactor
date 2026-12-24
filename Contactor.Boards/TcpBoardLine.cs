using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Contactor.Boards;

/// <summary>
/// Makes and ends a client's TCP connections to its board, so that nothing the board hasn't got is sent later: a command
/// stuck in the network would otherwise switch a relay after the app gave up on it (issue #709). One per client.
/// </summary>
/// <remarks>
/// <see cref="End"/> aborts the connection, since the system goes on sending after a normal close. The abort can be lost in
/// the same network, and the board then thinks the old connection is still open; one that takes a single connection would
/// refuse the app until its idle timeout. So the next connection comes from the same local port: a board that still has the
/// old one answers for that, the system tells it that the connection is gone, and the connect goes on (RFC 9293, 3.5.1).
/// </remarks>
public sealed class TcpBoardLine
{
    // The local port of the last connection that ended without the board having closed it, or 0.
    private int _port;
    private int _tries;

    /// <summary>
    /// A client to connect with. After a connection the app gave up on, two of three are from the same local port: should
    /// something between the app and the board not let that through, the third does.
    /// </summary>
    public TcpClient Create()
    {
        var port = Volatile.Read(ref _port);
        var samePort = Interlocked.Increment(ref _tries) % 3 != 0;
        var tcp = new TcpClient { NoDelay = true };
        if (port == 0 || !samePort)
        {
            return tcp;
        }

        try
        {
            tcp.Client.Bind(new IPEndPoint(tcp.Client.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, port));
            return tcp;
        }
        catch (SocketException)
        {
            // Something else has the port now.
            tcp.Dispose();
            return new TcpClient { NoDelay = true };
        }
    }

    /// <summary>
    /// The connection of one HTTP request, as a <see cref="SocketsHttpHandler.ConnectCallback"/>: closed without an answer,
    /// it is aborted (<see cref="TcpRequestStream"/>).
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var tcp = Create();
        try
        {
            await tcp.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new TcpRequestStream(this, tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Closes a connection the board answered on the normal way. It takes connections, so none it lost the end of is in the
    /// way, and the next one is from any port.
    /// </summary>
    internal void Close(TcpClient tcp)
    {
        Volatile.Write(ref _port, 0);
        tcp.Dispose();
    }

    /// <summary>Aborts the connection and disposes <paramref name="tcp"/>; what the board hasn't got is thrown away.</summary>
    public void End(TcpClient tcp)
    {
        ArgumentNullException.ThrowIfNull(tcp);

        // Null once disposed.
        if (tcp.Client is { } socket)
        {
            Remember(socket);

            // With 0 s the socket throws away what isn't delivered. Before Dispose, which would end it the normal way.
            socket.Close(timeout: 0);
        }

        tcp.Dispose();
    }

    private void Remember(Socket socket)
    {
        try
        {
            if (!socket.Connected || socket.LocalEndPoint is not IPEndPoint local)
            {
                return;
            }

            // Readable with nothing to read: the board closed it, so it knows. Its side may then keep the port for a while,
            // so that port isn't used again. An older one is kept: a board that holds that connection closes others at once.
            if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
            {
                Interlocked.CompareExchange(ref _port, 0, local.Port);
                return;
            }

            Volatile.Write(ref _port, local.Port);
            Volatile.Write(ref _tries, 0);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Gone already.
        }
    }
}
