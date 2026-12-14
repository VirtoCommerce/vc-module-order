using System;
using System.Collections.Generic;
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
    // An idle timeout, not an absolute one: it resets on every byte relayed, so a large resource that is
    // actively (if slowly) transferring is never cut off mid-transfer - only a relay with no activity at all
    // for this long is torn down.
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

    private static readonly byte[] _headerTerminator = "\r\n\r\n"u8.ToArray();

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
                    await upstreamStream.WriteAsync(head.ForwardHead);
                    await upstreamStream.FlushAsync();
                }

                // Only a CONNECT tunnel relays client-to-upstream bytes at all: a plain (non-CONNECT) request
                // is forwarded once as head.ForwardHead above (already rewritten there to say Connection: close),
                // and relaying no further client bytes afterward means a client that ignores that and tries to
                // reuse the connection anyway can never slip a second request - potentially aimed at a different
                // Host - past the one-time Host check this proxy already did.
                using var idleTimeout = new IdleRelayTimeout(RelayTimeout);
                var relayTasks = head.IsConnect
                    ? new[] { RelayAsync(clientStream, upstreamStream, idleTimeout), RelayAsync(upstreamStream, clientStream, idleTimeout) }
                    : new[] { RelayAsync(upstreamStream, clientStream, idleTimeout) };
                await Task.WhenAny(relayTasks);
                idleTimeout.Stop();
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

    private static async Task RelayAsync(NetworkStream from, NetworkStream to, IdleRelayTimeout idleTimeout)
    {
        var buffer = new byte[81920];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, idleTimeout.Token)) > 0)
            {
                await to.WriteAsync(buffer.AsMemory(0, read), idleTimeout.Token);
                idleTimeout.NoteActivity();
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // The other direction's relay (or the idle timeout) already ended the connection.
        }
    }

    /// <summary>
    /// Cancels its token once its configured idle window has passed with no call to
    /// <see cref="NoteActivity"/> - an idle timeout rather than an absolute one, so an actively (if slowly)
    /// transferring relay is never cut off mid-transfer.
    /// </summary>
    private sealed class IdleRelayTimeout : IDisposable
    {
        private readonly TimeSpan _idleTimeout;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _watchTask;
        private long _lastActivityTicks = Environment.TickCount64;

        public IdleRelayTimeout(TimeSpan idleTimeout)
        {
            _idleTimeout = idleTimeout;
            _watchTask = WatchAsync();
        }

        public CancellationToken Token => _cts.Token;

        public void NoteActivity() => Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);

        /// <summary>Ends the watch promptly once the relay itself is done, instead of waiting out the idle window.</summary>
        public void Stop() => _cts.Cancel();

        private async Task WatchAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token);
                    var idleFor = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks));
                    if (idleFor >= _idleTimeout)
                    {
                        await _cts.CancelAsync();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The relay finished (or was stopped) before the idle timeout fired.
            }
        }

        public void Dispose()
        {
            Stop();
            _cts.Dispose();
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
            if (!TryParseConnectTarget(target, out var connectHost, out var connectPort))
            {
                return null;
            }

            return new ProxyRequestHead(connectHost, connectPort, isConnect: true, rawHead);
        }

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var forwardHead = BuildForwardableHead(rawHead, terminatorIndex + 4, lines);
        return new ProxyRequestHead(uri.Host, uri.Port, isConnect: false, forwardHead);
    }

    /// <summary>
    /// A non-CONNECT request is forwarded once and then only relayed origin-to-client (see HandleAsync), so a
    /// kept-alive connection can never carry a second request past the one-time Host check - but without this,
    /// a client that itself expects to reuse the connection (Qt's HTTP/1.1 client, loading several resources
    /// from the same host) would just sit waiting on it instead, since nothing here ever reads the next request
    /// it sends. Rewriting the forwarded request to say `Connection: close` tells both ends not to try: the
    /// origin closes once it has answered, and the client opens a fresh connection - with its own Host check -
    /// for the next resource instead of reusing this one.
    /// </summary>
    internal static byte[] BuildForwardableHead(byte[] rawHead, int headerEndIndex, string[] lines)
    {
        var forwardLines = new List<string>(lines.Length + 1) { lines[0] };
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            forwardLines.Add(line);
        }

        forwardLines.Add("Connection: close");

        var headerBytes = Encoding.ASCII.GetBytes(string.Join("\r\n", forwardLines) + "\r\n\r\n");
        var bodyLength = rawHead.Length - headerEndIndex;
        if (bodyLength <= 0)
        {
            return headerBytes;
        }

        var result = new byte[headerBytes.Length + bodyLength];
        Buffer.BlockCopy(headerBytes, 0, result, 0, headerBytes.Length);
        Buffer.BlockCopy(rawHead, headerEndIndex, result, headerBytes.Length, bodyLength);
        return result;
    }

    /// <summary>
    /// Parses a CONNECT authority-form target ("host:port"), including the bracketed IPv6 literal form
    /// ("[::1]:443") - a plain `Split(':')` breaks on the extra colons an IPv6 address contains.
    /// </summary>
    private static bool TryParseConnectTarget(string target, out string host, out int port)
    {
        host = null;
        port = 0;

        if (target.StartsWith('['))
        {
            var closingBracketIndex = target.IndexOf(']');
            if (closingBracketIndex < 0 || closingBracketIndex + 2 >= target.Length || target[closingBracketIndex + 1] != ':')
            {
                return false;
            }

            host = target[..(closingBracketIndex + 1)];
            return int.TryParse(target.AsSpan(closingBracketIndex + 2), out port);
        }

        var lastColonIndex = target.LastIndexOf(':');
        if (lastColonIndex < 0)
        {
            return false;
        }

        host = target[..lastColonIndex];
        return int.TryParse(target.AsSpan(lastColonIndex + 1), out port);
    }

    private static int IndexOfHeaderTerminator(MemoryStream buffer)
    {
        var data = new ReadOnlySpan<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
        return data.IndexOf(_headerTerminator);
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

    // IPv4 range boundaries below, named after the octet(s) that identify each blocked range.
    private const byte AllZerosFirstOctet = 0; // 0.0.0.0/8
    private const byte ClassAPrivateFirstOctet = 10; // 10.0.0.0/8
    private const byte CarrierGradeNatFirstOctet = 100; // 100.64.0.0/10 (CGNAT)
    private const byte CarrierGradeNatSecondOctetMin = 64;
    private const byte CarrierGradeNatSecondOctetMax = 127;
    private const byte LinkLocalFirstOctet = 169; // 169.254.0.0/16 (link-local, cloud metadata)
    private const byte LinkLocalSecondOctet = 254;
    private const byte ClassBPrivateFirstOctet = 172; // 172.16.0.0/12
    private const byte ClassBPrivateSecondOctetMin = 16;
    private const byte ClassBPrivateSecondOctetMax = 31;
    private const byte ClassCPrivateFirstOctet = 192; // 192.168.0.0/16
    private const byte ClassCPrivateSecondOctet = 168;
    private const byte ClassCReservedSecondOctet = 0; // 192.0.0.0/24 and 192.0.2.0/24 share this second octet
    private const byte IetfProtocolAssignmentsThirdOctet = 0; // 192.0.0.0/24 (RFC 6890)
    private const byte TestNet1ThirdOctet = 2; // 192.0.2.0/24 (TEST-NET-1)
    private const byte BenchmarkingFirstOctet = 198; // 198.18.0.0/15 (benchmarking)
    private const byte BenchmarkingSecondOctetMin = 18;
    private const byte BenchmarkingSecondOctetMax = 19;
    private const byte MulticastAndReservedFirstOctetMin = 224;

    // fc00::/7 (IPv6 unique local) boundaries.
    private const byte UniqueLocalMask = 0xfe;
    private const byte UniqueLocalPrefix = 0xfc;

    // 2002::/16 (6to4 - wraps an IPv4 address, which may itself be internal).
    private const byte SixToFourFirstByte = 0x20;
    private const byte SixToFourSecondByte = 0x02;

    // 64:ff9b::/96 (NAT64 well-known prefix - also wraps an IPv4 address).
    private const int Nat64PrefixLength = 12;
    private static readonly byte[] _nat64Prefix = [0x00, 0x64, 0xff, 0x9b, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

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

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsBlockedIPv4Address(address),
            AddressFamily.InterNetworkV6 => IsBlockedIPv6Address(address),
            _ => true,
        };
    }

    private static bool IsBlockedIPv4Address(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] switch
        {
            AllZerosFirstOctet => true,
            ClassAPrivateFirstOctet => true,
            CarrierGradeNatFirstOctet => bytes[1] is >= CarrierGradeNatSecondOctetMin and <= CarrierGradeNatSecondOctetMax,
            LinkLocalFirstOctet => bytes[1] == LinkLocalSecondOctet,
            ClassBPrivateFirstOctet => bytes[1] is >= ClassBPrivateSecondOctetMin and <= ClassBPrivateSecondOctetMax,
            ClassCPrivateFirstOctet => bytes[1] switch
            {
                ClassCPrivateSecondOctet => true,
                ClassCReservedSecondOctet => bytes[2] is IetfProtocolAssignmentsThirdOctet or TestNet1ThirdOctet,
                _ => false,
            },
            BenchmarkingFirstOctet => bytes[1] is >= BenchmarkingSecondOctetMin and <= BenchmarkingSecondOctetMax,
            >= MulticastAndReservedFirstOctetMin => true,
            _ => false,
        };
    }

    private static bool IsBlockedIPv6Address(IPAddress address)
    {
        if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if ((bytes[0] & UniqueLocalMask) == UniqueLocalPrefix)
        {
            return true;
        }

        if (bytes[0] == SixToFourFirstByte && bytes[1] == SixToFourSecondByte)
        {
            return true;
        }

        return new ReadOnlySpan<byte>(bytes, 0, Nat64PrefixLength).SequenceEqual(_nat64Prefix);
    }

    private sealed class ProxyRequestHead(string host, int port, bool isConnect, byte[] rawHead)
    {
        public string Host { get; } = host;
        public int Port { get; } = port;
        public bool IsConnect { get; } = isConnect;
        public byte[] ForwardHead { get; } = rawHead;
    }
}
