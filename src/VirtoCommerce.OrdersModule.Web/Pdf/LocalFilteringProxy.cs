using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>A SOCKS5 proxy that resolves the requested target and relays the connection through the first
/// resolved address that isn't loopback/private/link-local/metadata/multicast - backs the invoice PDF
/// renderer when <c>AllowExternalResources</c> is on.</summary>
internal static partial class LocalFilteringProxy
{
    private static readonly TimeSpan SetupStepTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RelayTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxRelayDuration = TimeSpan.FromMinutes(2);

    private static string _address;
    private static readonly Lock _startLock = new();
    private static ILogger _logger = NullLogger.Instance;

    public static string Address => LocalProxyListener.StartListener(ref _address, _startLock, client => HandleAsync(client), _logger);

    internal static void Initialize(ILogger logger) => _logger = logger ?? NullLogger.Instance;

    [LoggerMessage(Level = LogLevel.Information, Message = "Rejected a malformed SOCKS5 request from the invoice PDF renderer")]
    private static partial void LogMalformedRequest(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Denied invoice PDF renderer connection to {Target}: resolved to a disallowed address")]
    private static partial void LogDeniedByPolicy(ILogger logger, Socks5Request target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Denied invoice PDF renderer connection to {Target}: could not be resolved")]
    private static partial void LogUnresolvable(ILogger logger, Socks5Request target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Could not reach invoice PDF renderer target {Target}")]
    private static partial void LogHostUnreachable(ILogger logger, Exception exception, Socks5Request target);

    // Debug, not Information: an ordinary connection teardown (either side closing normally) raises the same
    // exception types as a genuinely broken relay, so this fires on every request and is meant for diagnosing
    // a specific failure (e.g. "why did this one image never make it into the PDF"), not for routine review.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Invoice PDF renderer relay {Direction} for {Target} ended")]
    private static partial void LogRelayEnded(ILogger logger, Exception exception, string direction, Socks5Request target);

    /// <summary>
    /// <paramref name="isBlockedAddress"/> defaults to the real <see cref="IsBlockedAddress"/> denylist, and
    /// <paramref name="isAllowedPort"/> to the real http/https-only allowlist; a test can pass its own predicates
    /// to let the relay reach a local test upstream that the real denylist/allowlist would reject.
    /// </summary>
    internal static async Task HandleAsync(TcpClient client, Func<IPAddress, bool> isBlockedAddress = null, Func<int, bool> isAllowedPort = null)
    {
        isBlockedAddress ??= IsBlockedAddress;
        isAllowedPort ??= IsAllowedPort;

        using (client)
        {
            try
            {
                client.NoDelay = true;
                var clientStream = client.GetStream();

                var request = await ReadRequestAsync(clientStream);
                if (request == null)
                {
                    return;
                }

                using var upstreamClient = await ConnectUpstreamAsync(clientStream, request, isBlockedAddress, isAllowedPort);
                if (upstreamClient == null)
                {
                    return;
                }

                await ReplyAsync(clientStream, Socks5Protocol.ReplySucceeded);
                await RelayBothDirectionsAsync(clientStream, upstreamClient.GetStream(), request);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // Either side dropped the connection or the relay timeout fired - nothing left to respond to.
            }
        }
    }

    // Null means there is nothing to relay: the greeting wasn't SOCKS5, or the request was malformed - the latter
    // has already been answered here.
    private static async Task<Socks5Request> ReadRequestAsync(NetworkStream clientStream)
    {
        Socks5Request request;
        using (var setupCts = new CancellationTokenSource(SetupStepTimeout))
        {
            if (!await Socks5Protocol.ReadGreetingAsync(clientStream, setupCts.Token))
            {
                return null;
            }

            await Socks5Protocol.WriteNoAuthReplyAsync(clientStream, setupCts.Token);
            request = await Socks5Protocol.ReadConnectRequestAsync(clientStream, setupCts.Token);
        }

        if (request == null)
        {
            LogMalformedRequest(_logger);
            await ReplyAsync(clientStream, Socks5Protocol.ReplyGeneralFailure);
        }

        return request;
    }

    // Null means the target was refused or unreachable, and the client has already been told so. Otherwise the
    // caller owns the returned, connected client.
    private static async Task<TcpClient> ConnectUpstreamAsync(NetworkStream clientStream, Socks5Request request, Func<IPAddress, bool> isBlockedAddress, Func<int, bool> isAllowedPort)
    {
        if (!isAllowedPort(request.Port))
        {
            LogDeniedByPolicy(_logger, request);
            await ReplyAsync(clientStream, Socks5Protocol.ReplyConnectionNotAllowed);
            return null;
        }

        IPAddress targetAddress;
        bool couldResolve;
        using (var resolveCts = new CancellationTokenSource(SetupStepTimeout))
        {
            (targetAddress, couldResolve) = await ResolveAllowedAddressAsync(request, isBlockedAddress, resolveCts.Token);
        }

        if (targetAddress == null)
        {
            // Distinguish "resolved, but every address was on the denylist" from "didn't resolve at all" -
            // the latter was never actually denied by policy, there was simply nothing to allow or deny.
            if (couldResolve)
            {
                LogDeniedByPolicy(_logger, request);
            }
            else
            {
                LogUnresolvable(_logger, request);
            }

            await ReplyAsync(clientStream, Socks5Protocol.ReplyConnectionNotAllowed);
            return null;
        }

        var upstreamClient = new TcpClient();
        try
        {
            using var connectCts = new CancellationTokenSource(SetupStepTimeout);
            await upstreamClient.ConnectAsync(targetAddress, request.Port, connectCts.Token);
            return upstreamClient;
        }
        catch (Exception ex)
        {
            upstreamClient.Dispose();

            if (ex is not (SocketException or OperationCanceledException))
            {
                throw;
            }

            LogHostUnreachable(_logger, ex, request);
            await ReplyAsync(clientStream, Socks5Protocol.ReplyHostUnreachable);
            return null;
        }
    }

    private static async Task ReplyAsync(NetworkStream clientStream, byte reply)
    {
        using var replyCts = new CancellationTokenSource(SetupStepTimeout);
        await Socks5Protocol.WriteReplyAsync(clientStream, reply, replyCts.Token);
    }

    // Waits for BOTH directions to end on their own - a one-sided half-close (the renderer finishing its
    // request and shutting down its write side while it still waits to read the response) is a normal, common
    // TCP pattern, not "the exchange is over": ending the still-active direction as soon as the other one's
    // read hits EOF cut the response short mid-transfer (observed as a resource silently missing from the
    // rendered PDF, with nothing logged, since nothing had actually failed). Each direction is still bounded
    // by its own idle (RelayTimeout, reset on every successful transfer on either side, since both share the
    // same token source) and absolute (MaxRelayDuration) timeout, so a genuinely one-sided-forever connection
    // still ends on its own.
    private static async Task RelayBothDirectionsAsync(NetworkStream clientStream, NetworkStream upstreamStream, Socks5Request request)
    {
        using var absoluteTimeout = new CancellationTokenSource(MaxRelayDuration);
        using var relayTimeout = CancellationTokenSource.CreateLinkedTokenSource(absoluteTimeout.Token);
        relayTimeout.CancelAfter(RelayTimeout);

        await Task.WhenAll(
            RelayAsync(clientStream, upstreamStream, relayTimeout, "renderer->target", request),
            RelayAsync(upstreamStream, clientStream, relayTimeout, "target->renderer", request));
    }

    private static async Task RelayAsync(NetworkStream from, NetworkStream to, CancellationTokenSource relayTimeout, string direction, Socks5Request request)
    {
        var buffer = new byte[81920];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, relayTimeout.Token)) > 0)
            {
                await to.WriteAsync(buffer.AsMemory(0, read), relayTimeout.Token);
                relayTimeout.CancelAfter(RelayTimeout);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // The other direction ending this same way is routine (its own EOF, or the idle/absolute timeout);
            // logged at Debug so an unexpected early end is still traceable without this being noise on every
            // ordinary request.
            LogRelayEnded(_logger, ex, direction, request);
        }
    }

    private const int HttpPort = 80;
    private const int HttpsPort = 443;

    // Ordinary external resources (images, stylesheets, fonts) only ever need http/https; any other port
    // narrows the proxy's reach to exactly that, rather than any port on an otherwise-allowed public address.
    // Internal (not private), like IsBlockedAddress below, so a test can exercise the predicate directly.
    internal static bool IsAllowedPort(int port) => port is HttpPort or HttpsPort;

    // The bool distinguishes "resolved, but every address was blocked" (true) from "didn't resolve at all"
    // (false) - the caller logs a different, accurate message for each instead of calling both "denied by
    // policy", which a genuine DNS failure never was.
    private static async Task<(IPAddress Address, bool CouldResolve)> ResolveAllowedAddressAsync(Socks5Request request, Func<IPAddress, bool> isBlockedAddress, CancellationToken token)
    {
        IPAddress[] addresses;
        if (request.Address != null)
        {
            addresses = [request.Address];
        }
        else
        {
            try
            {
                // ArgumentException: Dns.GetHostAddressesAsync rejects a malformed domain name (e.g. one with an
                // invalid character) before ever resolving it - treated the same as "couldn't resolve" rather than
                // left to propagate and fail the connection with no caller-visible reason.
                addresses = await Dns.GetHostAddressesAsync(request.DomainName, token);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
            {
                return (null, false);
            }
        }

        return (Array.Find(addresses, address => !isBlockedAddress(address)), true);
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
    private const byte SixToFourRelayFirstOctet = 192; // 192.88.99.0/24 (6to4 relay anycast, RFC 3068)
    private const byte SixToFourRelaySecondOctet = 88;
    private const byte SixToFourRelayThirdOctet = 99;

    // 168.63.129.16/32 (Azure host platform endpoint - WireServer/HostGAPlugin, a known SSRF target on Azure).
    private static readonly byte[] _azureWireServerAddress = [168, 63, 129, 16];

    // fc00::/7 (IPv6 unique local) boundaries.
    private const byte UniqueLocalMask = 0xfe;
    private const byte UniqueLocalPrefix = 0xfc;

    // 2002::/16 (6to4 - wraps an IPv4 address, which may itself be internal).
    private const byte SixToFourFirstByte = 0x20;
    private const byte SixToFourSecondByte = 0x02;

    // 64:ff9b::/96 (NAT64 well-known prefix - also wraps an IPv4 address).
    private const int Nat64PrefixLength = 12;
    private static readonly byte[] _nat64Prefix = [0x00, 0x64, 0xff, 0x9b, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

    // 64:ff9b:1::/48 (NAT64 local-use prefix, RFC 8215 - also wraps an IPv4 address).
    private const int Nat64LocalUsePrefixLength = 6;
    private static readonly byte[] _nat64LocalUsePrefix = [0x00, 0x64, 0xff, 0x9b, 0x00, 0x01];

    // 2001::/32 (Teredo, RFC 4380 - tunnels an obfuscated IPv4 address through NAT traversal).
    private const int TeredoPrefixLength = 4;
    private static readonly byte[] _teredoPrefix = [0x20, 0x01, 0x00, 0x00];

    // ::a.b.c.d/96 (IPv4-compatible, deprecated by RFC 4291 - also wraps an IPv4 address).
    private const int Ipv4CompatiblePrefixLength = 12;
    private static readonly byte[] _ipv4CompatiblePrefix = new byte[Ipv4CompatiblePrefixLength];

    // ::ffff:0:a.b.c.d/96 (IPv4-translated, RFC 2765/8215 - also wraps an IPv4 address).
    private const int Ipv4TranslatedPrefixLength = 12;
    private static readonly byte[] _ipv4TranslatedPrefix = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0x00, 0x00];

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

    private static readonly Func<byte[], bool>[] _blockedIPv4Predicates =
    [
        bytes => bytes[0] == AllZerosFirstOctet,
        bytes => bytes[0] == ClassAPrivateFirstOctet,
        IsCarrierGradeNat,
        IsLinkLocal,
        IsClassBPrivate,
        IsClassCPrivateOrReserved,
        IsBenchmarking,
        IsSixToFourRelayAnycast,
        IsAzureWireServer,
        bytes => bytes[0] >= MulticastAndReservedFirstOctetMin,
    ];

    private static bool IsBlockedIPv4Address(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return Array.Exists(_blockedIPv4Predicates, predicate => predicate(bytes));
    }

    private static bool IsCarrierGradeNat(byte[] bytes) =>
        bytes[0] == CarrierGradeNatFirstOctet && bytes[1] is >= CarrierGradeNatSecondOctetMin and <= CarrierGradeNatSecondOctetMax;

    private static bool IsLinkLocal(byte[] bytes) =>
        bytes[0] == LinkLocalFirstOctet && bytes[1] == LinkLocalSecondOctet;

    private static bool IsClassBPrivate(byte[] bytes) =>
        bytes[0] == ClassBPrivateFirstOctet && bytes[1] is >= ClassBPrivateSecondOctetMin and <= ClassBPrivateSecondOctetMax;

    private static bool IsClassCPrivateOrReserved(byte[] bytes) =>
        bytes[0] == ClassCPrivateFirstOctet &&
        (bytes[1] == ClassCPrivateSecondOctet ||
            (bytes[1] == ClassCReservedSecondOctet && bytes[2] is IetfProtocolAssignmentsThirdOctet or TestNet1ThirdOctet));

    private static bool IsBenchmarking(byte[] bytes) =>
        bytes[0] == BenchmarkingFirstOctet && bytes[1] is >= BenchmarkingSecondOctetMin and <= BenchmarkingSecondOctetMax;

    private static bool IsSixToFourRelayAnycast(byte[] bytes) =>
        bytes[0] == SixToFourRelayFirstOctet && bytes[1] == SixToFourRelaySecondOctet && bytes[2] == SixToFourRelayThirdOctet;

    private static bool IsAzureWireServer(byte[] bytes) => new ReadOnlySpan<byte>(bytes).SequenceEqual(_azureWireServerAddress);

    private static readonly Func<byte[], bool>[] _blockedIPv6BytePredicates =
    [
        IsUniqueLocal,
        IsSixToFour,
        IsNat64,
        IsNat64LocalUse,
        IsTeredo,
        IsIPv4Compatible,
        IsIPv4Translated,
    ];

    private static bool IsBlockedIPv6Address(IPAddress address)
    {
        if (IsBlockedIPv6SystemProperty(address))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        return Array.Exists(_blockedIPv6BytePredicates, predicate => predicate(bytes));
    }

    // IPv6Any ("::") is not checked here: its first 12 bytes are already all zero, so it's caught by
    // IsIPv4Compatible's ::a.b.c.d/96 prefix check below - a separate check here would be dead code.
    private static bool IsBlockedIPv6SystemProperty(IPAddress address) =>
        address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast;

    private static bool IsUniqueLocal(byte[] bytes) => (bytes[0] & UniqueLocalMask) == UniqueLocalPrefix;

    private static bool IsSixToFour(byte[] bytes) => bytes[0] == SixToFourFirstByte && bytes[1] == SixToFourSecondByte;

    private static bool IsNat64(byte[] bytes) => new ReadOnlySpan<byte>(bytes, 0, Nat64PrefixLength).SequenceEqual(_nat64Prefix);

    private static bool IsNat64LocalUse(byte[] bytes) => new ReadOnlySpan<byte>(bytes, 0, Nat64LocalUsePrefixLength).SequenceEqual(_nat64LocalUsePrefix);

    private static bool IsTeredo(byte[] bytes) =>
        new ReadOnlySpan<byte>(bytes, 0, TeredoPrefixLength).SequenceEqual(_teredoPrefix);

    private static bool IsIPv4Compatible(byte[] bytes) =>
        new ReadOnlySpan<byte>(bytes, 0, Ipv4CompatiblePrefixLength).SequenceEqual(_ipv4CompatiblePrefix);

    private static bool IsIPv4Translated(byte[] bytes) =>
        new ReadOnlySpan<byte>(bytes, 0, Ipv4TranslatedPrefixLength).SequenceEqual(_ipv4TranslatedPrefix);
}
