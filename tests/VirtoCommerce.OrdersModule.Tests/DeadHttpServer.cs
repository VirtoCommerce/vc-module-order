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

    // Proof a client actually reached this server, as opposed to merely that the caller's own scoped work
    // directory was created - that happens synchronously before the caller even starts its worker process.
    public bool HasAnyAcceptedConnection => !_acceptedClients.IsEmpty;

    // Proof an accepted connection was genuinely torn down (its OS process killed, not merely asked to stop) -
    // this server never writes anything back, so a readable socket reporting zero bytes available means the
    // peer sent a FIN/RST, not real data.
    public bool IsAnyAcceptedConnectionClosed()
    {
        foreach (var client in _acceptedClients)
        {
            try
            {
                if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0)
                {
                    return true;
                }
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        return false;
    }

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
