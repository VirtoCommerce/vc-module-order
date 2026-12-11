using System;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

public class LocalDenyProxyTests
{
    [Fact]
    public async Task Connect_ToAnyTarget_IsDeniedWith403()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var addressParts = LocalDenyProxy.Address.Split(':');
        using var client = new TcpClient();
        await client.ConnectAsync(addressParts[0], int.Parse(addressParts[1]), cancellationToken);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes("CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n");

        // Act
        await stream.WriteAsync(request, cancellationToken);
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer, cancellationToken);
        var response = Encoding.ASCII.GetString(buffer, 0, read);

        // Assert
        response.Should().StartWith("HTTP/1.1 403 Forbidden",
            "the deny-everything proxy backing AllowExternalResources=false must refuse every request " +
            "regardless of target, without even looking at what was asked for");
    }
}
