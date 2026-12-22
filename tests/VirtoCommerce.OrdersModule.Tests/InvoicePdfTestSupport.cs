using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.CartModule.Core.Services;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.NotificationsModule.Core.Services;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Web.Controllers.Api;
using VirtoCommerce.OrdersModule.Web.Pdf;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.ChangeLog;
using VirtoCommerce.Platform.Core.Json;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.StoreModule.Core.Services;

namespace VirtoCommerce.OrdersModule.Tests;

internal static class InvoicePdfTestSupport
{
    public static string GetInvoiceTemplatePath([CallerFilePath] string testFilePath = "")
    {
        var testProjectDirectory = Path.GetDirectoryName(testFilePath)!;
        return Path.GetFullPath(Path.Combine(
            testProjectDirectory,
            "..", "..",
            "src", "VirtoCommerce.OrdersModule.Web", "NotificationTemplates", "InvoiceEmailNotification_body.html"));
    }

    // A real 137x59 PNG (those are the dimensions InvoicePdfLogoRenderingTests looks for in the rendered
    // PDF's embedded image metadata) as a base64 literal, instead of a hand-rolled PNG/zlib/CRC-32 writer.
    private const string SecretImagePngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAIkAAAA7CAYAAABPJqm3AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAA2SURBVHhe7cExAQAAAMKg9U9tDQ+gAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADgyfocAARXQq/IAAAAASUVORK5CYII=";

    public static readonly byte[] SecretImagePngBytes = Convert.FromBase64String(SecretImagePngBase64);

    /// <summary>Performs a full SOCKS5 handshake (greeting, no-auth, CONNECT request) against a target expressed
    /// as "host:port" (bracketed "[::1]:9999" for an IPv6 literal with a port), and returns the server's reply
    /// code. A literal IP host is encoded as a raw SOCKS5 address (IPv4/IPv6); anything else as a domain name.</summary>
    public static async Task<byte> SendSocks5ConnectRequestAsync(string proxyAddress, string target, CancellationToken cancellationToken)
    {
        var (replyCode, client) = await ConnectAndSendSocks5RequestAsync(proxyAddress, target, cancellationToken);
        client.Dispose();
        return replyCode;
    }

    /// <summary>Same handshake as <see cref="SendSocks5ConnectRequestAsync"/>, but leaves the connection open and
    /// returns it too - for a test that still needs to write/read application bytes through an allowed tunnel
    /// after the handshake succeeds.</summary>
    public static async Task<(byte ReplyCode, TcpClient Client)> ConnectAndSendSocks5RequestAsync(string proxyAddress, string target, CancellationToken cancellationToken)
    {
        ParseHostAndPort(target, out var host, out var port);

        var proxyHostPort = proxyAddress.Replace("socks5://", string.Empty, StringComparison.OrdinalIgnoreCase);
        var proxyParts = proxyHostPort.Split(':');
        var client = new TcpClient();
        await client.ConnectAsync(proxyParts[0], int.Parse(proxyParts[1]), cancellationToken);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cancellationToken); // VER, NMETHODS=1, [no-auth]
        var methodReply = new byte[2];
        await stream.ReadExactlyAsync(methodReply, cancellationToken);

        byte[] request;
        if (IPAddress.TryParse(host, out var literalAddress))
        {
            var addressBytes = literalAddress.GetAddressBytes();
            var addressType = (byte)(literalAddress.AddressFamily == AddressFamily.InterNetworkV6 ? 0x04 : 0x01);
            request = [0x05, 0x01, 0x00, addressType, .. addressBytes, (byte)(port >> 8), (byte)port];
        }
        else
        {
            var domainBytes = Encoding.ASCII.GetBytes(host);
            request = [0x05, 0x01, 0x00, 0x03, (byte)domainBytes.Length, .. domainBytes, (byte)(port >> 8), (byte)port];
        }

        await stream.WriteAsync(request, cancellationToken);
        var reply = new byte[10];
        await stream.ReadExactlyAsync(reply, cancellationToken);
        return (reply[1], client);
    }

    private static void ParseHostAndPort(string target, out string host, out int port)
    {
        if (target.StartsWith('['))
        {
            var closingBracketIndex = target.IndexOf(']');
            host = target[1..closingBracketIndex];
            port = int.Parse(target[(closingBracketIndex + 2)..]);
        }
        else
        {
            var lastColonIndex = target.LastIndexOf(':');
            host = target[..lastColonIndex];
            port = int.Parse(target[(lastColonIndex + 1)..]);
        }
    }

    public static OrderModuleController CreateController(IPdfConversionRunner pdfConversionRunner, ISettingsManager settingsManager, HtmlToPdfOptions htmlToPdfOptions = null)
    {
        return new OrderModuleController(
            Mock.Of<ICustomerOrderService>(),
            Mock.Of<ICustomerOrderSearchService>(),
            Mock.Of<ICustomerOrderDataProtectionService>(),
            Mock.Of<IStoreService>(),
            Mock.Of<ITenantUniqueNumberGenerator>(),
            Mock.Of<IPlatformMemoryCache>(),
            Mock.Of<ICustomerOrderStatisticService>(),
            Mock.Of<ICustomerOrderBuilder>(),
            Mock.Of<IShoppingCartService>(),
            Mock.Of<IChangeLogSearchService>(),
            Mock.Of<INotificationTemplateRenderer>(),
            Mock.Of<INotificationSearchService>(),
            Mock.Of<ICustomerOrderTotalsCalculator>(),
            Mock.Of<IAuthorizationService>(),
            new Lazy<IPdfConversionRunner>(() => pdfConversionRunner),
            Mock.Of<IConfiguration>(),
            Options.Create(htmlToPdfOptions ?? new HtmlToPdfOptions()),
            Options.Create(new OutputJsonSerializerSettings()),
            Mock.Of<FluentValidation.IValidator<CustomerOrder>>(),
            settingsManager,
            Mock.Of<IPaymentRequestConverter>(),
            Mock.Of<ICustomerOrderPaymentService>());
    }

    public static ISettingsManager CreateSettingsManager(bool? storedValue, object defaultValue)
    {
        var settingsManagerMock = new Mock<ISettingsManager>();
        settingsManagerMock
            .Setup(x => x.GetObjectSettingAsync(ModuleConstants.Settings.General.InvoicePdfAllowExternalResources.Name, null, null))
            .ReturnsAsync(new ObjectSettingEntry { Value = storedValue, DefaultValue = defaultValue });
        return settingsManagerMock.Object;
    }
}
