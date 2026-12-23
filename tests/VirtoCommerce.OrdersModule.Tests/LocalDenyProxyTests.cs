using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

// See InvoicePdfGenerationTests for why this class joins the same collection - it reassigns LocalDenyProxy's
// static _logger, which InvoicePdfLogoRenderingTests also does through the same proxy.
[Collection("InvoicePdfPipeline")]
public class LocalDenyProxyTests
{
    [Fact]
    public async Task Connect_ToAnyTarget_IsDeniedWithConnectionNotAllowed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var logSpy = new LogSpy();
        LocalDenyProxy.Initialize(logSpy);

        // Act
        var reply = await SendSocks5ConnectRequestAsync(LocalDenyProxy.Address, "example.com:443", cancellationToken);

        // Assert
        reply.Should().Be(Socks5Protocol.ReplyConnectionNotAllowed,
            "the deny-everything proxy backing AllowExternalResources=false must refuse every request " +
            "regardless of target, without even looking at what was asked for");
        logSpy.Messages.Should().Contain(message => message.Contains("example.com:443"),
            "a denied connection must be logged with its target, or an operator enabling AllowExternalResources " +
            "later has nothing to tell them why an image never loaded");
    }
}
