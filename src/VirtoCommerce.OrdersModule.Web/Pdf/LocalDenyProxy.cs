using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>A SOCKS5 proxy that refuses every CONNECT outright, without resolving or even looking at the
/// requested target - backs the invoice PDF renderer when <c>AllowExternalResources</c> is off.</summary>
internal static class LocalDenyProxy
{
    private static readonly TimeSpan SetupStepTimeout = TimeSpan.FromSeconds(5);

    private static string _address;
    private static readonly Lock _startLock = new();

    public static string Address => LocalProxyListener.StartListener(ref _address, _startLock, DenyAsync);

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
                await Socks5Protocol.ReadConnectRequestAsync(stream, setupCts.Token);
                await Socks5Protocol.WriteReplyAsync(stream, Socks5Protocol.ReplyConnectionNotAllowed, setupCts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // Denied either way: the renderer dropped the connection before or after reading the refusal.
            }
        }
    }
}
