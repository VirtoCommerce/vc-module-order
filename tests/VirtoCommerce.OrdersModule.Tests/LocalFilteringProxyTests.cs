using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

// See InvoicePdfGenerationTests for why this class joins the same collection - it reassigns LocalFilteringProxy's
// static _logger, which InvoicePdfLogoRenderingTests also does through the same proxy.
[Collection("InvoicePdfPipeline")]
public class LocalFilteringProxyTests
{
    [Fact]
    public async Task Connect_ToLoopbackTarget_IsDeniedWithConnectionNotAllowed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var logSpy = new LogSpy();
        LocalFilteringProxy.Initialize(logSpy);

        // Act: port 443, so the denial can only come from the address check below, not the port allowlist
        var reply = await SendSocks5ConnectRequestAsync(LocalFilteringProxy.Address, "127.0.0.1:443", cancellationToken);

        // Assert
        reply.Should().Be(Socks5Protocol.ReplyConnectionNotAllowed,
            "a loopback target must be denied even when AllowExternalResources is on, the same as any other blocked address");
        logSpy.Messages.Should().Contain(message => message.Contains("127.0.0.1:443"),
            "a denied connection must be logged with its target, or an operator enabling AllowExternalResources " +
            "later has nothing to tell them why an image never loaded");
    }

    [Fact]
    public async Task Connect_ToDomainNameResolvingOnlyToBlockedAddresses_IsDeniedWithConnectionNotAllowed()
    {
        // Arrange: "localhost" resolves to loopback addresses only, so this proves the denylist is applied to
        // the *resolved* address for a domain-name target too, not just when the target is already a literal IP.
        var cancellationToken = TestContext.Current.CancellationToken;

        // Act: port 443, so the denial can only come from the address check below, not the port allowlist
        var reply = await SendSocks5ConnectRequestAsync(LocalFilteringProxy.Address, "localhost:443", cancellationToken);

        // Assert
        reply.Should().Be(Socks5Protocol.ReplyConnectionNotAllowed,
            "a domain name that resolves only to blocked addresses must be denied the same as a literal blocked IP");
    }

    [Fact]
    public async Task Connect_ToUnspecifiedIPv6Target_IsDeniedWithConnectionNotAllowed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        // Act: port 443, so the denial can only come from the address check below, not the port allowlist
        var reply = await SendSocks5ConnectRequestAsync(LocalFilteringProxy.Address, "[::]:443", cancellationToken);

        // Assert
        reply.Should().Be(Socks5Protocol.ReplyConnectionNotAllowed,
            "the IPv6 unspecified address must be denied the same as a loopback target, since connecting to it reaches loopback on a typical Linux deployment");
    }

    [Fact]
    public async Task Connect_ToAllowedTarget_TunnelsBytesAndRelaysResponse()
    {
        // Arrange: a throwaway listener running the real HandleAsync with a permissive predicate, so the relay
        // itself (never exercised by the other tests here, which all target blocked addresses) actually runs.
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var upstream = RecordingHttpServer.Start();
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyAddress = $"socks5://127.0.0.1:{((IPEndPoint)proxyListener.LocalEndpoint).Port}";
        var acceptTask = AcceptOnceAllowingAnyTargetAsync(proxyListener, cancellationToken);

        // Act: the SOCKS5 CONNECT handshake itself proves the tunnel opens; writing/reading application
        // bytes afterward proves the raw relay actually carries them both ways.
        var (connectReply, client) = await ConnectAndSendSocks5RequestAsync(proxyAddress, $"127.0.0.1:{upstream.Port}", cancellationToken);
        using (client)
        {
            var stream = client.GetStream();
            var tunneledRequest = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{upstream.Port}\r\n\r\n");
            await stream.WriteAsync(tunneledRequest, cancellationToken);
            var buffer = new byte[512];
            var read = await stream.ReadAsync(buffer, cancellationToken);
            var tunneledResponse = Encoding.ASCII.GetString(buffer, 0, read);

            // Assert
            connectReply.Should().Be(Socks5Protocol.ReplySucceeded, "an allowed CONNECT target must be tunnelled, not denied");
            tunneledResponse.Should().StartWith("HTTP/1.1 200 OK",
                "bytes written after the SOCKS5 handshake must actually reach the upstream through the tunnel and relay back");
            upstream.WasHit.Should().BeTrue("the upstream must have actually received a request through the tunnel");
        }

        await acceptTask;
    }

    [Fact]
    public async Task Connect_ToAllowedTarget_TunnelsARealImagesBytesIntact()
    {
        // Arrange: mirrors Connect_ToAllowedTarget_TunnelsBytesAndRelaysResponse above, but specifically proves
        // a real image's bytes survive the tunnel byte-for-byte - the concrete "an invoice template's external
        // image loads through the proxy when the target is allowed" scenario, exercised at the proxy layer:
        // driving this through the real wkhtmltopdf renderer would need a genuinely public upstream address,
        // since loopback (the only address reachable from this sandbox) is always denied regardless of settings.
        var cancellationToken = TestContext.Current.CancellationToken;
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        var upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;
        var upstreamTask = ServeImageOnceAsync(upstreamListener, cancellationToken);
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyAddress = $"socks5://127.0.0.1:{((IPEndPoint)proxyListener.LocalEndpoint).Port}";
        var acceptTask = AcceptOnceAllowingAnyTargetAsync(proxyListener, cancellationToken);

        // Act
        var (connectReply, client) = await ConnectAndSendSocks5RequestAsync(proxyAddress, $"127.0.0.1:{upstreamPort}", cancellationToken);
        using (client)
        {
            var stream = client.GetStream();
            var received = new byte[SecretImagePngBytes.Length];
            await stream.ReadExactlyAsync(received, cancellationToken);

            // Assert
            connectReply.Should().Be(Socks5Protocol.ReplySucceeded, "an allowed CONNECT target must be tunnelled, not denied");
            received.Should().Equal(SecretImagePngBytes,
                "a real image's bytes must reach the client unmodified through the tunnel - proving the proxy " +
                "carries real binary resources, not just text, once a target is allowed");
        }

        await acceptTask;
        await upstreamTask;
    }

    private static async Task ServeImageOnceAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(SecretImagePngBytes, cancellationToken);
    }

    [Fact]
    public async Task Connect_WhenRendererHalfClosesAfterSendingItsRequest_StillRelaysTheFullResponse()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        var upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;
        var firstChunk = Encoding.ASCII.GetBytes("first-chunk-");
        var secondChunk = Encoding.ASCII.GetBytes("second-chunk");
        var upstreamTask = ServeTwoChunksWithDelayAsync(upstreamListener, firstChunk, secondChunk, cancellationToken);
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyAddress = $"socks5://127.0.0.1:{((IPEndPoint)proxyListener.LocalEndpoint).Port}";
        var acceptTask = AcceptOnceAllowingAnyTargetAsync(proxyListener, cancellationToken);

        // Act
        var (connectReply, client) = await ConnectAndSendSocks5RequestAsync(proxyAddress, $"127.0.0.1:{upstreamPort}", cancellationToken);
        using (client)
        {
            var stream = client.GetStream();
            await stream.WriteAsync("request"u8.ToArray(), cancellationToken);
            client.Client.Shutdown(SocketShutdown.Send);

            var received = new byte[firstChunk.Length + secondChunk.Length];
            await stream.ReadExactlyAsync(received, cancellationToken);

            // Assert
            connectReply.Should().Be(Socks5Protocol.ReplySucceeded, "an allowed CONNECT target must be tunnelled, not denied");
            Encoding.ASCII.GetString(received).Should().Be("first-chunk-second-chunk",
                "a half-close on the renderer's write side must not cut the still-in-progress response short");
        }

        await acceptTask;
        await upstreamTask;
    }

    private static async Task ServeTwoChunksWithDelayAsync(TcpListener listener, byte[] firstChunk, byte[] secondChunk, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(firstChunk, cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        await stream.WriteAsync(secondChunk, cancellationToken);
    }

    [Fact]
    public async Task Connect_ToUnreachableTarget_IsDeniedWithHostUnreachableAndLogged()
    {
        // Arrange: a permissive predicate so the target passes the denylist, then fails at the TCP connect
        // itself - nothing listens on loopback port 1, so the connection is refused immediately.
        var cancellationToken = TestContext.Current.CancellationToken;
        var logSpy = new LogSpy();
        LocalFilteringProxy.Initialize(logSpy);
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyAddress = $"socks5://127.0.0.1:{((IPEndPoint)proxyListener.LocalEndpoint).Port}";
        var acceptTask = AcceptOnceAllowingAnyTargetAsync(proxyListener, cancellationToken);

        // Act
        var reply = await SendSocks5ConnectRequestAsync(proxyAddress, "127.0.0.1:1", cancellationToken);
        await acceptTask;

        // Assert
        reply.Should().Be(Socks5Protocol.ReplyHostUnreachable,
            "a target that passes the denylist but refuses the TCP connection must fail with host-unreachable, not hang or deny");
        logSpy.Messages.Should().Contain(message => message.Contains("127.0.0.1:1"),
            "a host-unreachable target must be logged too, or an operator sees a missing image with no trace of why");
    }

    private static async Task AcceptOnceAllowingAnyTargetAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        await LocalFilteringProxy.HandleAsync(client, _ => false, _ => true);
    }

    [Fact]
    public async Task Connect_ToDisallowedPortOnAnAllowedAddress_IsDeniedWithConnectionNotAllowed()
    {
        // Arrange: a permissive address predicate, but the real port allowlist (http/https only) - an invoice
        // template only ever needs ordinary web resources, so any other port must stay denied regardless of
        // how harmless the address itself looks.
        var cancellationToken = TestContext.Current.CancellationToken;
        var logSpy = new LogSpy();
        LocalFilteringProxy.Initialize(logSpy);
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyAddress = $"socks5://127.0.0.1:{((IPEndPoint)proxyListener.LocalEndpoint).Port}";
        var acceptTask = AcceptOnceAllowingAnyAddressAsync(proxyListener, cancellationToken);

        // Act
        var reply = await SendSocks5ConnectRequestAsync(proxyAddress, "93.184.215.14:8080", cancellationToken);
        await acceptTask;

        // Assert
        reply.Should().Be(Socks5Protocol.ReplyConnectionNotAllowed,
            "a publicly-routable address on a non-http(s) port must still be denied - the port allowlist narrows " +
            "the proxy to ordinary web resources regardless of what the address check alone would allow");
        logSpy.Messages.Should().Contain(message => message.Contains("93.184.215.14:8080"),
            "a port-denied connection must be logged with its target too, or an operator enabling " +
            "AllowExternalResources later has nothing to tell them why a non-standard-port resource never loaded");
    }

    private static async Task AcceptOnceAllowingAnyAddressAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        await LocalFilteringProxy.HandleAsync(client, _ => false);
    }

    [Theory]
    [InlineData("127.0.0.1")] // loopback
    [InlineData("169.254.169.254")] // link-local / cloud instance-metadata endpoint
    [InlineData("169.254.0.1")] // link-local
    [InlineData("10.0.0.5")] // private (RFC 1918)
    [InlineData("172.16.0.1")] // private (RFC 1918)
    [InlineData("172.31.255.255")] // private (RFC 1918)
    [InlineData("192.168.1.1")] // private (RFC 1918)
    [InlineData("100.64.0.1")] // carrier-grade NAT
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")] // multicast
    [InlineData("192.0.0.1")] // IETF protocol assignments (RFC 6890)
    [InlineData("192.0.2.1")] // TEST-NET-1
    [InlineData("198.18.0.1")] // benchmarking
    [InlineData("::1")] // IPv6 loopback
    [InlineData("::")] // IPv6 unspecified - on Linux, connecting to this reaches loopback the same as ::1
    [InlineData("fe80::1")] // IPv6 link-local
    [InlineData("fc00::1")] // IPv6 unique local
    [InlineData("2002:c0a8:1::1")] // 6to4 - wraps an IPv4 address (here 192.168.1.1), which may itself be internal
    [InlineData("64:ff9b::a9fe:a9fe")] // NAT64 - wraps an IPv4 address (here 169.254.169.254, cloud metadata)
    [InlineData("64:ff9b:1::a9fe:a9fe")] // NAT64 local-use (RFC 8215) - also wraps an IPv4 address
    [InlineData("2001:0:a9fe:a9fe::1")] // Teredo - tunnels an obfuscated IPv4 address through NAT traversal
    [InlineData("192.88.99.1")] // 6to4 relay anycast (RFC 3068)
    [InlineData("::169.254.169.254")] // IPv4-compatible (deprecated) - wraps an IPv4 address, here cloud metadata
    [InlineData("::ffff:0:169.254.169.254")] // IPv4-translated - wraps an IPv4 address, here cloud metadata
    [InlineData("::ffff:169.254.169.254")] // IPv4-mapped - what an AAAA record pointing at an IPv4 target looks like
    [InlineData("::ffff:127.0.0.1")] // IPv4-mapped loopback
    [InlineData("168.63.129.16")] // Azure host platform endpoint (WireServer/HostGAPlugin)
    [InlineData("100.127.255.255")] // CGNAT upper edge (100.64.0.0/10)
    [InlineData("198.19.255.255")] // benchmarking upper edge (198.18.0.0/15)
    [InlineData("fd00::1")] // IPv6 unique local, just inside fc00::/7's upper half
    [InlineData("fd00:ec2::254")] // shaped like a cloud provider's IPv6 metadata endpoint, inside fd00::/8
    public void IsBlockedAddress_ForInternalOrMetadataAddress_ReturnsTrue(string address)
    {
        // Arrange
        var ipAddress = IPAddress.Parse(address);

        // Act
        var result = LocalFilteringProxy.IsBlockedAddress(ipAddress);

        // Assert
        result.Should().BeTrue($"{address} must never be reachable from the invoice renderer, even when external resources are allowed");
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.215.14")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("100.128.0.0")] // just past the CGNAT range's upper edge
    [InlineData("172.32.0.0")] // just past the class-B-private range's upper edge
    [InlineData("198.20.0.0")] // just past the benchmarking range's upper edge
    public void IsBlockedAddress_ForPubliclyRoutableAddress_ReturnsFalse(string address)
    {
        // Arrange
        var ipAddress = IPAddress.Parse(address);

        // Act
        var result = LocalFilteringProxy.IsBlockedAddress(ipAddress);

        // Assert
        result.Should().BeFalse($"{address} is a normal publicly-routable address a legitimate invoice template may reference");
    }

    [Theory]
    [InlineData(80, true)]
    [InlineData(443, true)]
    [InlineData(8080, false)]
    [InlineData(22, false)]
    [InlineData(0, false)]
    [InlineData(65535, false)]
    public void IsAllowedPort_ForGivenPort_ReturnsExpected(int port, bool expected)
    {
        // Act
        var result = LocalFilteringProxy.IsAllowedPort(port);

        // Assert
        result.Should().Be(expected, $"only http (80) and https (443) are ordinary external-resource ports - port {port} must be {(expected ? "allowed" : "denied")}");
    }
}
