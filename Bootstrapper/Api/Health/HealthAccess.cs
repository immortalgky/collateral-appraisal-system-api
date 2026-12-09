using System.Net;

namespace Api.Health;

public static class HealthAccess
{
    /// <summary>True for 127.0.0.0/8, ::1 and the IPv4-mapped form ::ffff:127.0.0.1 (what dual-stack sockets report).</summary>
    public static bool IsLoopback(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }
}
