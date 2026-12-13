using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Velocity;

internal static class NetworkTest
{
    // IP Helper's MIB_IPFORWARDROW contains fourteen 32-bit fields.
    // Query the actual default route instead of guessing from adapter order.
    [StructLayout(LayoutKind.Sequential, Size = 56)]
    private struct Route
    {
        public uint Destination, Mask, Policy, NextHop, InterfaceIndex;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetBestRoute(uint destination, uint source, out Route route);

    private static bool TryGetRoute(out Route route) =>
        GetBestRoute(0, 0, out route) == 0 && route.Mask == 0 && route.NextHop != 0;

    public static string Connection
    {
        get
        {
            if (!TryGetRoute(out var route)) return "Unavailable";
            try
            {
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up ||
                        !adapter.Supports(NetworkInterfaceComponent.IPv4) ||
                        adapter.GetIPProperties().GetIPv4Properties()?.Index != route.InterfaceIndex)
                        continue;

                    return adapter.NetworkInterfaceType switch
                    {
                        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
                        NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => "Ethernet",
                        NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel => "Tunnel",
                        _ => "Other"
                    };
                }
            }
            catch (NetworkInformationException) { }
            return "Unknown";
        }
    }

    public static async Task<string> RunAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!TryGetRoute(out var route))
            return "No IPv4 gateway found. Check your connection or VPN and try again.";

        const int attempts = 20;
        var gateway = new IPAddress(BitConverter.GetBytes(route.NextHop));
        var options = new PingOptions(ttl: 1, dontFragment: false);
        var payload = new byte[32];
        int received = 0, pairs = 0;
        long total = 0, variation = 0;
        long? previous = null;
        using var ping = new Ping();
        try
        {
            for (int i = 0; i < attempts; i++)
            {
                if (i > 0) await Task.Delay(150, token).ConfigureAwait(false);
                var reply = await ping.SendPingAsync(gateway, TimeSpan.FromMilliseconds(350),
                    payload, options, token).ConfigureAwait(false);
                if (reply.Status != IPStatus.Success || !gateway.Equals(reply.Address))
                {
                    previous = null;
                    continue;
                }

                received++;
                total += reply.RoundtripTime;
                // Jitter is the mean absolute RTT difference between adjacent replies.
                if (previous is long prior)
                {
                    variation += Math.Abs(reply.RoundtripTime - prior);
                    pairs++;
                }
                previous = reply.RoundtripTime;
            }
        }
        catch (PingException)
        {
            token.ThrowIfCancellationRequested();
            return "Gateway test unavailable. Your network may block ping. Try the GeForce NOW network test.";
        }

        token.ThrowIfCancellationRequested();
        if (!TryGetRoute(out var current) || current.NextHop != route.NextHop ||
            current.InterfaceIndex != route.InterfaceIndex)
            return "Connection changed during the test. Run it again for a consistent reading.";
        if (received == 0)
            return "No gateway replies. Some routers block ping. Check the GeForce NOW network test.";

        string jitter = pairs == 0 ? "unavailable" : $"{(double)variation / pairs:0.0} ms";
        return $"Gateway only · {(double)total / received:0.0} ms average · {jitter} jitter · " +
               $"{100 * (attempts - received) / attempts}% ping loss ({received}/{attempts} replies)\n" +
               "Routers may limit ping replies. Check Ctrl+N in GeForce NOW for actual stream stats.";
    }
}
