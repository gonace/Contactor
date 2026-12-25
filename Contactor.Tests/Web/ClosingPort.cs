using System.Net;
using System.Net.Sockets;

namespace Contactor.Tests.Web;

/// <summary>
/// A port on 127.0.0.1 that takes every connection and closes it at once, for the tests' searches: an address whose
/// Devantech command port has nothing behind it answers at once (no Devantech board), on any system, so a test never
/// waits for a refused connection. Started once, and kept while the tests run.
/// </summary>
internal static class ClosingPort
{
    private static readonly Lazy<int> Shared = new(Start);

    /// <summary>The port.</summary>
    public static int Port => Shared.Value;

    private static int Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                tcp.Client.Close(0);
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
