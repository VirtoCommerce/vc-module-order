using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>
/// Shared loopback-listener plumbing for <see cref="LocalDenyProxy"/> and <see cref="LocalFilteringProxy"/>:
/// lazily starting a listener (without caching a failed start forever), and an accept loop that tolerates a
/// transient <see cref="SocketException"/> instead of exiting. Each proxy supplies its own per-connection
/// handler delegate, so request parsing/DNS stays out of the deny proxy.
/// </summary>
internal static class LocalProxyListener
{
    public static string StartListener(ref string cachedAddress, Lock startLock, Func<TcpClient, Task> handleConnection)
    {
        if (cachedAddress != null)
        {
            return cachedAddress;
        }

        lock (startLock)
        {
            return cachedAddress ??= Start(handleConnection);
        }
    }

    private static string Start(Func<TcpClient, Task> handleConnection)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => AcceptLoopAsync(listener, handleConnection));
        }

        return $"socks5://127.0.0.1:{port}";
    }

    private static async Task AcceptLoopAsync(TcpListener listener, Func<TcpClient, Task> handleConnection)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // Transient (e.g. EMFILE/ECONNABORTED) - the listener itself is still usable, so keep accepting.
                continue;
            }

            _ = handleConnection(client);
        }
    }
}
