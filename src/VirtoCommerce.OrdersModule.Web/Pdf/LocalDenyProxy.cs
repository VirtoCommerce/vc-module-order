using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

internal static class LocalDenyProxy
{
    private static readonly byte[] _forbiddenResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    private static string _address;
    private static readonly Lock _startLock = new();

    public static string Address
    {
        get
        {
            if (_address != null)
            {
                return _address;
            }

            lock (_startLock)
            {
                return _address ??= StartListener();
            }
        }
    }

    private static string StartListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(listener));

        return $"127.0.0.1:{port}";
    }

    private static async Task AcceptLoopAsync(TcpListener listener)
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

            _ = DenyAsync(client);
        }
    }

    private static async Task DenyAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                await stream.WriteAsync(_forbiddenResponse);
                await stream.FlushAsync();
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                // Denied either way: the renderer dropped the connection before or after reading the 403.
            }
        }
    }
}
