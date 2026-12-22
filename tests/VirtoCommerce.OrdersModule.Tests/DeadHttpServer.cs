using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace VirtoCommerce.OrdersModule.Tests;

/// <summary>A loopback server that accepts a connection and never responds - a real analogue of an
/// unresponsive external image/iframe host, used to prove a hung PDF conversion no longer blocks others.</summary>
internal sealed class DeadHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentBag<TcpClient> _acceptedClients = new();

    private DeadHttpServer(TcpListener listener)
    {
        _listener = listener;
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    public static DeadHttpServer Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new DeadHttpServer(listener);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                _acceptedClients.Add(await _listener.AcceptTcpClientAsync(token));
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or OperationCanceledException)
            {
                return;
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

        while (_acceptedClients.TryTake(out var client))
        {
            client.Dispose();
        }
    }
}
