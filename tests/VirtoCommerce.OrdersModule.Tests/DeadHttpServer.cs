using System;
using System.Collections.Concurrent;
using System.IO;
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
    private readonly ConcurrentBag<Task> _drainLoops = new();
    private int _closedConnectionCount;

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

    // Proof an accepted connection was genuinely torn down (its OS process killed, not merely asked to stop).
    // This server never responds, so a naive readability check (Poll + Available == 0) never reports "closed"
    // once the renderer has sent its own request bytes - those sit unread in the socket's receive buffer
    // forever, keeping the socket "readable" with Available > 0 even after the peer has actually closed its
    // side. DrainLoopAsync continuously reads and discards instead, so a 0-byte read (graceful close) or a
    // read exception (reset) - the only two ways draining can end - is what counts as closed here.
    public bool IsAnyAcceptedConnectionClosed => Volatile.Read(ref _closedConnectionCount) > 0;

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

            _acceptedClients.Add(client);
            _drainLoops.Add(DrainLoopAsync(client, token));
        }
    }

    private async Task DrainLoopAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            var stream = client.GetStream();
            var buffer = new byte[4096];
            while (await stream.ReadAsync(buffer, token) > 0)
            {
                // Discarded - this server deliberately never responds; draining only exists so a later close
                // can actually be observed instead of being masked by these unread bytes.
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // A reset (or the listener shutting down) ends draining the same as a graceful close - either way,
            // nothing more will ever be read from this connection.
        }
        finally
        {
            Interlocked.Increment(ref _closedConnectionCount);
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

        foreach (var drainLoop in _drainLoops)
        {
            try
            {
                await drainLoop;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        while (_acceptedClients.TryTake(out var client))
        {
            client.Dispose();
        }
    }
}
