using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DinkToPdf.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.CartModule.Core.Services;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.NotificationsModule.Core.Services;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Web.Controllers.Api;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.ChangeLog;
using VirtoCommerce.Platform.Core.Json;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.StoreModule.Core.Services;

namespace VirtoCommerce.OrdersModule.Tests
{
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

        public static TestableOrderModuleController CreateController(IConverter converter, ISettingsManager settingsManager)
        {
            return new TestableOrderModuleController(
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
                converter,
                Mock.Of<IConfiguration>(),
                Options.Create(new HtmlToPdfOptions()),
                Options.Create(new OutputJsonSerializerSettings()),
                Mock.Of<FluentValidation.IValidator<CustomerOrder>>(),
                settingsManager,
                Mock.Of<IPaymentRequestConverter>(),
                Mock.Of<ICustomerOrderPaymentService>());
        }

        internal sealed class TestableOrderModuleController(
            ICustomerOrderService customerOrderService,
            ICustomerOrderSearchService searchService,
            ICustomerOrderDataProtectionService customerOrderDataProtectionService,
            IStoreService storeService,
            ITenantUniqueNumberGenerator numberGenerator,
            IPlatformMemoryCache platformMemoryCache,
            ICustomerOrderStatisticService customerOrderStatisticService,
            ICustomerOrderBuilder customerOrderBuilder,
            IShoppingCartService cartService,
            IChangeLogSearchService changeLogSearchService,
            INotificationTemplateRenderer notificationTemplateRenderer,
            INotificationSearchService notificationSearchService,
            ICustomerOrderTotalsCalculator totalsCalculator,
            IAuthorizationService authorizationService,
            IConverter converter,
            IConfiguration configuration,
            IOptions<HtmlToPdfOptions> htmlToPdfOptions,
            IOptions<OutputJsonSerializerSettings> outputJsonSerializerSettings,
            FluentValidation.IValidator<CustomerOrder> customerOrderValidator,
            ISettingsManager settingsManager,
            IPaymentRequestConverter paymentRequestConverter,
            ICustomerOrderPaymentService customerOrderPaymentService)
            : OrderModuleController(
                customerOrderService,
                searchService,
                customerOrderDataProtectionService,
                storeService,
                numberGenerator,
                platformMemoryCache,
                customerOrderStatisticService,
                customerOrderBuilder,
                cartService,
                changeLogSearchService,
                notificationTemplateRenderer,
                notificationSearchService,
                totalsCalculator,
                authorizationService,
                converter,
                configuration,
                htmlToPdfOptions,
                outputJsonSerializerSettings,
                customerOrderValidator,
                settingsManager,
                paymentRequestConverter,
                customerOrderPaymentService)
        {
            public Task<byte[]> Generate(string htmlContent)
            {
                return GeneratePdf(htmlContent);
            }
        }

        internal sealed class RecordingHttpServer : IAsyncDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _acceptLoop;
            private int _hitCount;

            private RecordingHttpServer(TcpListener listener)
            {
                _listener = listener;
                _acceptLoop = AcceptLoopAsync(_cts.Token);
            }

            public static RecordingHttpServer Start()
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                return new RecordingHttpServer(listener);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public bool WasHit => Volatile.Read(ref _hitCount) > 0;

            private async Task AcceptLoopAsync(CancellationToken token)
            {
                while (!token.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(token);
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException or SocketException or OperationCanceledException)
                    {
                        return;
                    }

                    Interlocked.Increment(ref _hitCount);
                    _ = RespondAsync(client);
                }
            }

            private static async Task RespondAsync(TcpClient client)
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var body = Encoding.ASCII.GetBytes("<html></html>");
                        var headers = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers);
                        await stream.WriteAsync(body);
                        await stream.FlushAsync();
                    }
                    catch (Exception ex) when (ex is IOException or SocketException)
                    {
                    }
                }
            }

            public async ValueTask DisposeAsync()
            {
                await _cts.CancelAsync();
                _listener.Stop();
                try
                {
                    await _acceptLoop;
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException or OperationCanceledException)
                {
                }
            }
        }
    }
}
