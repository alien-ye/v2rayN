using System.Net.NetworkInformation;

namespace ServiceLib.Services;

// Local, in-memory comparison only. Ignore temporary IPv6 addresses and
// virtual point-to-point interfaces. Require a stable change across two polls.
internal sealed class WebNetworkChange
{
    private string? _previous;
    private string? _candidate;
    private long _next;

    public bool Poll()
    {
        var tick = Environment.TickCount64;
        if (tick < _next)
        {
            return false;
        }
        _next = tick + 15000;
        try
        {
            var paths = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .Select(n => (n.Id, Properties: n.GetIPProperties()))
                .Where(n => n.Properties.GatewayAddresses.Count > 0)
                .Select(n => n.Id + "/" + string.Join(",", n.Properties.GatewayAddresses.Select(g => g.Address.ToString()).Order())
                    + "/" + string.Join(",", n.Properties.UnicastAddresses.Where(a =>
                        a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(a => a.Address.ToString()).Order()));
            var current = string.Join("|", paths.Order());
            if (current.Length == 0 || current == (_previous ??= current))
            {
                _candidate = null;
                return false;
            }
            if (_candidate != current)
            {
                _candidate = current;
                return false;
            }
            _previous = current;
            _candidate = null;
            return true;
        }
        catch (Exception ex) when (ex is NetworkInformationException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }
}
