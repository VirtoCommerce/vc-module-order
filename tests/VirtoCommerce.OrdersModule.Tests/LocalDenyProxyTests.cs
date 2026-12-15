using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

public class LocalDenyProxyTests
{
    [Fact]
    public async Task Connect_ToAnyTarget_IsDeniedWithConnectionNotAllowed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        // Act
        var reply = await SendSocks5ConnectRequestAsync(LocalDenyProxy.Address, "example.com:443", cancellationToken);

        // Assert
        reply.Should().Be(Socks5Protocol.ReplyConnectionNotAllowed,
            "the deny-everything proxy backing AllowExternalResources=false must refuse every request " +
            "regardless of target, without even looking at what was asked for");
    }
}
