using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>A SOCKS5 proxy that refuses every CONNECT outright, without resolving or even looking at the
/// requested target - backs the invoice PDF renderer when <c>AllowExternalResources</c> is off.</summary>
internal static partial class LocalDenyProxy
{
    private static readonly TimeSpan SetupStepTimeout = TimeSpan.FromSeconds(5);

    private static string _address;
    private static readonly Lock _startLock = new();
    private static ILogger _logger = NullLogger.Instance;

    public static string Address => LocalProxyListener.StartListener(ref _address, _startLock, DenyAsync, _logger);

    internal static void Initialize(ILogger logger) => _logger = logger ?? NullLogger.Instance;

    [LoggerMessage(Level = LogLevel.Information, Message = "Denied invoice PDF renderer connection to {Target}: external network access is off")]
    private static partial void LogDenied(ILogger logger, Socks5Request target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Rejected a malformed SOCKS5 request from the invoice PDF renderer")]
    private static partial void LogMalformedRequest(ILogger logger);

    private static async Task DenyAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();

                using var setupCts = new CancellationTokenSource(SetupStepTimeout);
                if (!await Socks5Protocol.ReadGreetingAsync(stream, setupCts.Token))
                {
                    return;
                }

                await Socks5Protocol.WriteNoAuthReplyAsync(stream, setupCts.Token);
                var request = await Socks5Protocol.ReadConnectRequestAsync(stream, setupCts.Token);

                if (request == null)
                {
                    LogMalformedRequest(_logger);
                }
                else
                {
                    LogDenied(_logger, request);
                }

                await Socks5Protocol.WriteReplyAsync(stream, Socks5Protocol.ReplyConnectionNotAllowed, setupCts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // Denied either way: the renderer dropped the connection before or after reading the refusal.
            }
        }
    }
}
