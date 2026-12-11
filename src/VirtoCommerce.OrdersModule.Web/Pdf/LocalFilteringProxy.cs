using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

internal static class LocalFilteringProxy
{
    private static readonly TimeSpan SetupStepTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RelayTimeout = TimeSpan.FromSeconds(20);
    private const int MaxRequestHeadBytes = 16 * 1024;

    private static readonly byte[] _badRequestResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    private static readonly byte[] _forbiddenResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    private static readonly byte[] _badGatewayResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    private static readonly byte[] _connectionEstablishedResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");

    private static readonly Lazy<string> _address = new(StartListener, LazyThreadSafetyMode.PublicationOnly);

    public static string Address => _address.Value;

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
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = HandleAsync(client);
        }
    }

    private static async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var clientStream = client.GetStream();

                ProxyRequestHead head;
                using (var headCts = new CancellationTokenSource(SetupStepTimeout))
                {
                    head = await ReadRequestHeadAsync(clientStream, headCts.Token);
                }

                if (head == null)
                {
                    await WriteResponseAsync(clientStream, _badRequestResponse);
                    return;
                }

                IPAddress targetAddress;
                using (var resolveCts = new CancellationTokenSource(SetupStepTimeout))
                {
                    targetAddress = await ResolveAllowedAddressAsync(head.Host, resolveCts.Token);
                }

                if (targetAddress == null)
                {
                    await WriteResponseAsync(clientStream, _forbiddenResponse);
                    return;
                }

                using var upstreamClient = new TcpClient();
                try
                {
                    using var connectCts = new CancellationTokenSource(SetupStepTimeout);
                    await upstreamClient.ConnectAsync(targetAddress, head.Port, connectCts.Token);
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    await WriteResponseAsync(clientStream, _badGatewayResponse);
                    return;
                }

                var upstreamStream = upstreamClient.GetStream();

                if (head.IsConnect)
                {
                    await WriteResponseAsync(clientStream, _connectionEstablishedResponse);
                }
                else
                {
                    await upstreamStream.WriteAsync(head.RawHead);
                    await upstreamStream.FlushAsync();
                }

                using var relayCts = new CancellationTokenSource(RelayTimeout);
                var clientToUpstream = RelayAsync(clientStream, upstreamStream, relayCts.Token);
                var upstreamToClient = RelayAsync(upstreamStream, clientStream, relayCts.Token);
                await Task.WhenAny(clientToUpstream, upstreamToClient);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // Either side dropped the connection or the relay timeout fired - nothing left to respond to.
            }
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, byte[] response)
    {
        try
        {
            await stream.WriteAsync(response);
            await stream.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            // Denied/failed either way: the renderer dropped the connection before or after reading the response.
        }
    }

    private static async Task RelayAsync(NetworkStream from, NetworkStream to, CancellationToken token)
    {
        try
        {
            await from.CopyToAsync(to, token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // The other direction's relay (or the timeout) already ended the connection.
        }
    }

    private static async Task<ProxyRequestHead> ReadRequestHeadAsync(NetworkStream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var readBuffer = new byte[4096];
        int terminatorIndex;

        while ((terminatorIndex = IndexOfHeaderTerminator(buffer)) < 0)
        {
            if (buffer.Length >= MaxRequestHeadBytes)
            {
                return null;
            }

            var read = await stream.ReadAsync(readBuffer, token);
            if (read == 0)
            {
                return null;
            }

            buffer.Write(readBuffer, 0, read);
        }

        var rawHead = buffer.ToArray();
        var headText = Encoding.ASCII.GetString(rawHead, 0, terminatorIndex + 4);
        var lines = headText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        var requestLineParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length < 2)
        {
            return null;
        }

        var method = requestLineParts[0];
        var target = requestLineParts[1];

        if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            var hostAndPort = target.Split(':');
            if (hostAndPort.Length != 2 || !int.TryParse(hostAndPort[1], out var connectPort))
            {
                return null;
            }

            return new ProxyRequestHead(hostAndPort[0], connectPort, isConnect: true, rawHead);
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return new ProxyRequestHead(uri.Host, uri.Port, isConnect: false, rawHead);
    }

    private static int IndexOfHeaderTerminator(MemoryStream buffer)
    {
        var data = buffer.GetBuffer();
        var length = (int)buffer.Length;
        for (var i = 0; i + 3 < length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task<IPAddress> ResolveAllowedAddressAsync(string host, CancellationToken token)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, token);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                return null;
            }
        }

        return Array.Find(addresses, address => !IsBlockedAddress(address));
    }

    /// <summary>
    /// True for an address an invoice template must never be allowed to reach even when external resources
    /// are enabled - loopback, link-local (which is where a cloud's instance-metadata endpoint lives, e.g.
    /// 169.254.169.254), and the private/carrier-grade-NAT ranges internal services typically sit on.
    /// </summary>
    internal static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] switch
            {
                0 => true, // 0.0.0.0/8
                10 => true, // 10.0.0.0/8
                100 => bytes[1] is >= 64 and <= 127, // 100.64.0.0/10 (CGNAT)
                169 => bytes[1] == 254, // 169.254.0.0/16 (link-local, cloud metadata)
                172 => bytes[1] is >= 16 and <= 31, // 172.16.0.0/12
                192 => bytes[1] == 168, // 192.168.0.0/16
                >= 224 => true, // multicast and reserved
                _ => false,
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return true;
            }

            var firstByte = address.GetAddressBytes()[0];
            return (firstByte & 0xfe) == 0xfc; // fc00::/7 (unique local)
        }

        return true;
    }

    private sealed class ProxyRequestHead(string host, int port, bool isConnect, byte[] rawHead)
    {
        public string Host { get; } = host;
        public int Port { get; } = port;
        public bool IsConnect { get; } = isConnect;
        public byte[] RawHead { get; } = rawHead;
    }
}
