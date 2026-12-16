using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>
/// Shared loopback-listener plumbing for <see cref="LocalDenyProxy"/> and <see cref="LocalFilteringProxy"/>:
/// lazily starting a listener (without caching a failed start forever), and an accept loop that tolerates a
/// transient <see cref="SocketException"/> instead of exiting. Each proxy supplies its own per-connection
/// handler delegate, so request parsing/DNS stays out of the deny proxy.
/// </summary>
internal static class LocalProxyListener
{
    private static readonly TimeSpan AcceptErrorBackoff = TimeSpan.FromMilliseconds(250);

    public static string StartListener(ref string cachedAddress, Lock startLock, Func<TcpClient, Task> handleConnection, ILogger logger)
    {
        if (cachedAddress != null)
        {
            return cachedAddress;
        }

        lock (startLock)
        {
            return cachedAddress ??= Start(handleConnection, logger);
        }
    }

    private static string Start(Func<TcpClient, Task> handleConnection, ILogger logger)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            logger.LogError(ex, "Could not start the loopback SOCKS5 listener for the invoice PDF renderer proxy.");
            throw;
        }

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => AcceptLoopAsync(listener, handleConnection, logger));
        }

        return $"socks5://127.0.0.1:{port}";
    }

    private static async Task AcceptLoopAsync(TcpListener listener, Func<TcpClient, Task> handleConnection, ILogger logger)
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
            catch (SocketException ex)
            {
                // Transient (e.g. EMFILE/ECONNABORTED) - the listener itself is still usable, so keep accepting.
                // A short backoff avoids spinning a core on a persistent resource shortage, where the next
                // AcceptTcpClientAsync would otherwise fail again immediately.
                logger.LogWarning(ex, "Transient error accepting a PDF renderer proxy connection; still accepting new connections.");
                await Task.Delay(AcceptErrorBackoff);
                continue;
            }

            _ = handleConnection(client);
        }
    }
}
