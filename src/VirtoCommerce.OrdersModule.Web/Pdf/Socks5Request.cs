using System.Net;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>A parsed SOCKS5 CONNECT request: either a literal <see cref="Address"/> or a <see cref="DomainName"/>
/// to resolve, never both.</summary>
internal sealed class Socks5Request(string domainName, IPAddress address, int port)
{
    public string DomainName { get; } = domainName;
    public IPAddress Address { get; } = address;
    public int Port { get; } = port;

    public override string ToString() => $"{DomainName ?? Address.ToString()}:{Port}";
}
