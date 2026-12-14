using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

public partial class LocalFilteringProxyTests
{
    [GeneratedRegex("(?im)^Connection:")]
    private static partial Regex ConnectionHeaderPattern();

    [Fact]
    public void BuildForwardableHead_RewritesConnectionHeaderAndDropsProxyConnection()
    {
        // Arrange
        var requestText =
            "GET /logo.png HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Connection: keep-alive\r\n" +
            "Proxy-Connection: keep-alive\r\n" +
            "Accept: image/png\r\n" +
            "\r\n";
        var rawHead = Encoding.ASCII.GetBytes(requestText);
        var lines = requestText.Split("\r\n", System.StringSplitOptions.RemoveEmptyEntries);

        // Act
        var forwardHead = LocalFilteringProxy.BuildForwardableHead(rawHead, rawHead.Length, lines);

        // Assert
        var forwardText = Encoding.ASCII.GetString(forwardHead);
        forwardText.Should().Contain("Connection: close", "the origin must close once it has answered, instead of waiting to be reused");
        forwardText.Should().NotContain("Proxy-Connection", "a stale Proxy-Connection header must not survive into the forwarded request");
        ConnectionHeaderPattern().Count(forwardText).Should().Be(1, "the original Connection header must be replaced, not duplicated");
        forwardText.Should().StartWith("GET /logo.png HTTP/1.1\r\n", "the request line itself must be forwarded unchanged");
        forwardText.Should().Contain("Host: example.com\r\n", "unrelated headers must be forwarded unchanged");
    }

    [Fact]
    public void BuildForwardableHead_PreservesAlreadyBufferedBodyBytes()
    {
        // Arrange
        var headerText = "POST /submit HTTP/1.1\r\nHost: example.com\r\nConnection: keep-alive\r\n\r\n";
        var bodyText = "field=value";
        var rawHead = Encoding.ASCII.GetBytes(headerText + bodyText);
        var lines = headerText.Split("\r\n", System.StringSplitOptions.RemoveEmptyEntries);

        // Act
        var forwardHead = LocalFilteringProxy.BuildForwardableHead(rawHead, Encoding.ASCII.GetByteCount(headerText), lines);

        // Assert
        Encoding.ASCII.GetString(forwardHead).Should().EndWith(bodyText, "body bytes already read alongside the headers must still reach the origin");
    }

    [Fact]
    public async Task Connect_ToLoopbackTarget_IsDeniedWith403()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var addressParts = LocalFilteringProxy.Address.Split(':');
        using var client = new TcpClient();
        await client.ConnectAsync(addressParts[0], int.Parse(addressParts[1]), cancellationToken);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes("CONNECT 127.0.0.1:9999 HTTP/1.1\r\nHost: 127.0.0.1:9999\r\n\r\n");

        // Act
        await stream.WriteAsync(request, cancellationToken);
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        var response = Encoding.ASCII.GetString(buffer, 0, read);

        // Assert
        response.Should().StartWith("HTTP/1.1 403 Forbidden",
            "a loopback target must be denied even when AllowExternalResources is on, the same as any other blocked address");
    }

    [Fact]
    public async Task Connect_ToUnspecifiedIPv6Target_IsDeniedWith403()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var addressParts = LocalFilteringProxy.Address.Split(':');
        using var client = new TcpClient();
        await client.ConnectAsync(addressParts[0], int.Parse(addressParts[1]), cancellationToken);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes("CONNECT [::]:9999 HTTP/1.1\r\nHost: [::]:9999\r\n\r\n");

        // Act
        await stream.WriteAsync(request, cancellationToken);
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        var response = Encoding.ASCII.GetString(buffer, 0, read);

        // Assert
        response.Should().StartWith("HTTP/1.1 403 Forbidden",
            "the IPv6 unspecified address must be denied the same as a loopback target, since connecting to it reaches loopback on a typical Linux deployment");
    }

    [Fact]
    public async Task Connect_ToAllowedTarget_TunnelsRequestAndRelaysResponse()
    {
        // Arrange: a throwaway listener running the real HandleAsync with a permissive predicate, so the relay
        // itself (never exercised by the other tests here, which all target blocked/malformed addresses) actually runs.
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var upstream = RecordingHttpServer.Start();
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyPort = ((IPEndPoint)proxyListener.LocalEndpoint).Port;
        var acceptTask = AcceptOnceAllowingAnyTargetAsync(proxyListener, cancellationToken);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort, cancellationToken);
        var stream = client.GetStream();
        var connectRequest = Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{upstream.Port} HTTP/1.1\r\nHost: 127.0.0.1:{upstream.Port}\r\n\r\n");

        // Act
        await stream.WriteAsync(connectRequest, cancellationToken);
        var buffer = new byte[512];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        var connectResponse = Encoding.ASCII.GetString(buffer, 0, read);

        var tunneledRequest = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: 127.0.0.1:{upstream.Port}\r\n\r\n");
        await stream.WriteAsync(tunneledRequest, cancellationToken);
        read = await stream.ReadAsync(buffer, cancellationToken);
        var tunneledResponse = Encoding.ASCII.GetString(buffer, 0, read);

        // Assert
        connectResponse.Should().StartWith("HTTP/1.1 200 Connection Established",
            "an allowed CONNECT target must be tunnelled, not denied");
        tunneledResponse.Should().StartWith("HTTP/1.1 200 OK",
            "bytes written after the CONNECT handshake must actually reach the upstream through the tunnel and relay back");
        upstream.WasHit.Should().BeTrue("the upstream must have actually received a request through the tunnel");

        await acceptTask;
    }

    [Fact]
    public async Task PlainHttpRequest_ToAllowedTarget_IsRelayedWithConnectionRewrittenToClose()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var upstream = RecordingHttpServer.Start();
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyPort = ((IPEndPoint)proxyListener.LocalEndpoint).Port;
        var acceptTask = AcceptOnceAllowingAnyTargetAsync(proxyListener, cancellationToken);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort, cancellationToken);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            $"GET http://127.0.0.1:{upstream.Port}/logo.png HTTP/1.1\r\nHost: 127.0.0.1:{upstream.Port}\r\nConnection: keep-alive\r\n\r\n");

        // Act
        await stream.WriteAsync(request, cancellationToken);
        var buffer = new byte[512];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        var response = Encoding.ASCII.GetString(buffer, 0, read);

        // Assert
        response.Should().StartWith("HTTP/1.1 200 OK", "a plain HTTP request to an allowed address must be forwarded and its response relayed back");
        upstream.WasHit.Should().BeTrue("the upstream must have actually received the forwarded request");
        upstream.LastRequestText.Should().Contain("Connection: close",
            "the forwarded request must have Connection rewritten to close, regardless of what the client asked for")
            .And.NotContain("keep-alive", "the client's own Connection header must not survive into the forwarded request");

        await acceptTask;
    }

    private static async Task AcceptOnceAllowingAnyTargetAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        await LocalFilteringProxy.HandleAsync(client, _ => false);
    }

    [Fact]
    public async Task Connect_ToTargetWithOutOfRangePort_IsDeniedWith400()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var addressParts = LocalFilteringProxy.Address.Split(':');
        using var client = new TcpClient();
        await client.ConnectAsync(addressParts[0], int.Parse(addressParts[1]), cancellationToken);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes("CONNECT example.com:99999 HTTP/1.1\r\nHost: example.com:99999\r\n\r\n");

        // Act
        await stream.WriteAsync(request, cancellationToken);
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        var response = Encoding.ASCII.GetString(buffer, 0, read);

        // Assert
        response.Should().StartWith("HTTP/1.1 400 Bad Request",
            "a port outside 0-65535 must be rejected as malformed instead of reaching TcpClient.ConnectAsync, " +
            "which throws ArgumentOutOfRangeException for it");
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
    public void IsBlockedAddress_ForPubliclyRoutableAddress_ReturnsFalse(string address)
    {
        // Arrange
        var ipAddress = IPAddress.Parse(address);

        // Act
        var result = LocalFilteringProxy.IsBlockedAddress(ipAddress);

        // Assert
        result.Should().BeFalse($"{address} is a normal publicly-routable address a legitimate invoice template may reference");
    }
}
