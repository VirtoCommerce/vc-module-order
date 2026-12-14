using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

public class LocalFilteringProxyTests
{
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
