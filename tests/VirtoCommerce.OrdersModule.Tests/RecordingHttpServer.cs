using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VirtoCommerce.OrdersModule.Tests;

/// <summary>A minimal loopback HTTP server used as the relay tests' upstream target - records whether it was
/// ever hit and always answers with a fixed, harmless body.</summary>
internal sealed class RecordingHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _hitCount;
    private string _lastRequest;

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

    /// <summary>The raw text of the last request received, one char per byte so no invalid byte is lost.</summary>
    public string LastRequest => Volatile.Read(ref _lastRequest);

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
                Volatile.Write(ref _lastRequest, Encoding.Latin1.GetString(requestBuffer, 0, read));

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
