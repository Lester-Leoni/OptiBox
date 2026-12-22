using System.Net.NetworkInformation;

namespace Wc.Core.Network;

public sealed record ListeningPort(string Protocol, string Address, int Port, bool LoopbackOnly);

/// <summary>
/// Read-only snapshot of active TCP and UDP listening endpoints on the local host.
/// Never elevates, never modifies network state, and never makes outbound connections.
/// </summary>
public static class PortInspector
{
    public static IReadOnlyList<ListeningPort> ListActive()
    {
        var results = new List<ListeningPort>();
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            foreach (var ep in props.GetActiveTcpListeners())
                results.Add(new("TCP", ep.Address.ToString(), ep.Port, IsLoopbackEndpoint(ep.Address)));
            foreach (var ep in props.GetActiveUdpListeners())
                results.Add(new("UDP", ep.Address.ToString(), ep.Port, IsLoopbackEndpoint(ep.Address)));
        }
        catch
        {
            // Return whatever was collected safely without crashing UI diagnostics.
        }
        return results
            .OrderBy(p => p.Protocol, StringComparer.Ordinal)
            .ThenBy(p => p.Port)
            .ThenBy(p => p.Address, StringComparer.Ordinal)
            .ToArray();
    }

    internal static bool IsLoopbackEndpoint(System.Net.IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return System.Net.IPAddress.IsLoopback(normalized);
    }
}
