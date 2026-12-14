using System;
using System.IO;
using System.IO.Compression;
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

    private static readonly byte[] _pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private const int IhdrDataLength = 13;
    private const int WidthOffset = 0;
    private const int HeightOffset = 4;
    private const int BitDepthOffset = 8;
    private const int ColorTypeOffset = 9;
    private const byte GrayscaleBitDepth = 8;
    private const byte GrayscaleColorType = 0;
    private const int FilterByteCountPerScanline = 1;
    private const int FieldSizeBytes = 4;
    private const uint Crc32InitialValue = 0xFFFFFFFFu;
    private const uint Crc32Polynomial = 0xEDB88320u;
    private const int BitsPerByte = 8;

    public static byte[] CreateMinimalPng(int width, int height)
    {
        using var stream = new MemoryStream();
        stream.Write(_pngSignature);

        var ihdr = new byte[IhdrDataLength];
        WriteBigEndian(ihdr, WidthOffset, width);
        WriteBigEndian(ihdr, HeightOffset, height);
        ihdr[BitDepthOffset] = GrayscaleBitDepth;
        ihdr[ColorTypeOffset] = GrayscaleColorType;
        WriteChunk(stream, "IHDR", ihdr);

        var raw = new byte[height * (width + FilterByteCountPerScanline)];
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw);
            }

            WriteChunk(stream, "IDAT", compressed.ToArray());
        }

        WriteChunk(stream, "IEND", []);
        return stream.ToArray();
    }

    private static void WriteChunk(MemoryStream stream, string type, byte[] data)
    {
        var length = new byte[FieldSizeBytes];
        WriteBigEndian(length, 0, data.Length);
        stream.Write(length);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);

        var crcInput = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, typeBytes.Length);

        var crcBytes = new byte[FieldSizeBytes];
        WriteBigEndian(crcBytes, 0, unchecked((int)Crc32(crcInput)));
        stream.Write(crcBytes);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint Crc32(byte[] data)
    {
        var crc = Crc32InitialValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < BitsPerByte; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ Crc32Polynomial : crc >> 1;
            }
        }

        return crc ^ Crc32InitialValue;
    }

    public static TestableOrderModuleController CreateController(IConverter converter, ISettingsManager settingsManager, HtmlToPdfOptions htmlToPdfOptions = null)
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
            Options.Create(htmlToPdfOptions ?? new HtmlToPdfOptions()),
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
        private volatile string _lastRequestText;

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

        public string LastRequestText => _lastRequestText;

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

        private async Task RespondAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var requestBuffer = new byte[4096];
                    var read = await stream.ReadAsync(requestBuffer);
                    _lastRequestText = Encoding.ASCII.GetString(requestBuffer, 0, read);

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
