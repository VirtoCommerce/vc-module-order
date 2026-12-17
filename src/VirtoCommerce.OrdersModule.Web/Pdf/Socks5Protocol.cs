using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>
/// Minimal SOCKS5 (RFC 1928) server-side framing shared by <see cref="LocalDenyProxy"/> and
/// <see cref="LocalFilteringProxy"/>. SOCKS5 carries the target as an address/domain, not a URL: unlike an
/// HTTP proxy, it never makes wkhtmltopdf resolve an "https://" host's DNS itself before the proxy sees it.
/// </summary>
internal static class Socks5Protocol
{
    private const byte Version = 0x05;
    private const byte NoAuthMethod = 0x00;
    private const byte CommandConnect = 0x01;
    private const byte AddressTypeIPv4 = 0x01;
    private const byte AddressTypeDomainName = 0x03;
    private const byte AddressTypeIPv6 = 0x04;
    private const int AddressTypeHeaderIndex = 3;
    private const int IPv4AddressLength = 4;
    private const int IPv6AddressLength = 16;

    public const byte ReplySucceeded = 0x00;
    public const byte ReplyGeneralFailure = 0x01;
    public const byte ReplyConnectionNotAllowed = 0x02;
    public const byte ReplyHostUnreachable = 0x04;

    private static readonly byte[] _noAuthReply = [Version, NoAuthMethod];

    /// <summary>Reads the client greeting (version + offered auth methods) and discards the method list - this
    /// server only ever offers/accepts no-auth, so there is nothing to choose between.</summary>
    public static async Task<bool> ReadGreetingAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[2];
        if (!await ReadExactAsync(stream, header, token))
        {
            return false;
        }

        if (header[0] != Version)
        {
            return false;
        }

        var methodCount = header[1];
        if (methodCount > 0 && !await ReadExactAsync(stream, new byte[methodCount], token))
        {
            return false;
        }

        return true;
    }

    public static Task WriteNoAuthReplyAsync(NetworkStream stream, CancellationToken token) =>
        stream.WriteAsync(_noAuthReply, token).AsTask();

    /// <summary>Reads a CONNECT request. Returns null on anything malformed or unsupported (wrong version, a
    /// command other than CONNECT, an unknown address type) rather than throwing.</summary>
    public static async Task<Socks5Request> ReadConnectRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, token) || header[0] != Version || header[1] != CommandConnect)
        {
            return null;
        }

        var target = await ReadTargetAsync(stream, header[AddressTypeHeaderIndex], token);
        if (target == null)
        {
            return null;
        }

        var portBuffer = new byte[2];
        if (!await ReadExactAsync(stream, portBuffer, token))
        {
            return null;
        }

        var port = (portBuffer[0] << 8) | portBuffer[1];
        return new Socks5Request(target.Value.DomainName, target.Value.Address, port);
    }

    private static Task<(string DomainName, IPAddress Address)?> ReadTargetAsync(NetworkStream stream, byte addressType, CancellationToken token) =>
        addressType switch
        {
            AddressTypeIPv4 => ReadAddressAsync(stream, IPv4AddressLength, token),
            AddressTypeIPv6 => ReadAddressAsync(stream, IPv6AddressLength, token),
            AddressTypeDomainName => ReadDomainNameAsync(stream, token),
            _ => Task.FromResult<(string, IPAddress)?>(null),
        };

    private static async Task<(string DomainName, IPAddress Address)?> ReadAddressAsync(NetworkStream stream, int addressLength, CancellationToken token)
    {
        var addressBytes = new byte[addressLength];
        if (!await ReadExactAsync(stream, addressBytes, token))
        {
            return null;
        }

        return (null, new IPAddress(addressBytes));
    }

    private static async Task<(string DomainName, IPAddress Address)?> ReadDomainNameAsync(NetworkStream stream, CancellationToken token)
    {
        var lengthBuffer = new byte[1];
        if (!await ReadExactAsync(stream, lengthBuffer, token))
        {
            return null;
        }

        var domainLength = lengthBuffer[0];
        if (domainLength == 0)
        {
            return null;
        }

        var domainBytes = new byte[domainLength];
        if (!await ReadExactAsync(stream, domainBytes, token))
        {
            return null;
        }

        return (Encoding.ASCII.GetString(domainBytes), null);
    }

    /// <summary>Writes a fixed 10-byte reply (BND.ADDR 0.0.0.0, BND.PORT 0 - wkhtmltopdf never uses them).</summary>
    public static Task WriteReplyAsync(NetworkStream stream, byte replyCode, CancellationToken token)
    {
        byte[] reply = [Version, replyCode, 0x00, AddressTypeIPv4, 0, 0, 0, 0, 0, 0];
        return stream.WriteAsync(reply, token).AsTask();
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(offset), token);
            }
            catch (IOException)
            {
                return false;
            }

            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }
}
