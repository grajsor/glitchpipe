using System.Net;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// When the network returns or the PC wakes, every SSH tab that waits or has given up tries again at once (PLAN.md
/// 3.7). There is one listener for the app.
/// </summary>
internal static class NetworkBack
{
    /// <summary>Windows reports each address that comes or goes: look once it has been quiet this long.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    private static HashSet<IPAddress> s_had = [];
    private static bool s_woke;

    /// <summary>Called once, on the UI thread. All but reading the addresses runs there.</summary>
    public static void Listen() =>
        Faults.Quiet(ListenAsync(), "the look at the network");

    private static async Task ListenAsync()
    {
        var quiet = new DispatcherTimer { Interval = Quiet };
        quiet.Tick += (_, _) =>
        {
            quiet.Stop();
            Look();
        };

        void Changed(bool woke) => quiet.Dispatcher.BeginInvoke(() =>
        {
            s_woke |= woke;
            quiet.Stop();
            quiet.Start();
        });

        NetworkChange.NetworkAddressChanged += (_, _) => Changed(woke: false);
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume)
            {
                Changed(woke: true);
            }
        };
        s_had = await Task.Run(Addresses);
    }

    /// <summary>The event is also raised when an address goes, so only a new address or a wake counts.</summary>
    private static void Look() =>
        Faults.Quiet(LookAsync(), "the look at the network");

    private static async Task LookAsync()
    {
        HashSet<IPAddress> now = await Task.Run(Addresses);
        bool came = !now.IsSubsetOf(s_had);
        s_had = now;
        if (now.Count == 0 || !(came || s_woke))
        {
            return; // after a wake the network may come later, and its event tries then
        }

        string why = s_woke ? "the PC was asleep" : "the network is back";
        s_woke = false;
        foreach (SessionView tab in AppWindows.All
            .SelectMany(window => window.TabInfos.Select(info => info.View).OfType<SessionView>())
            .OrderByDescending(tab => tab.IsShown)
            .ToList())
        {
            tab.ReconnectByItself(why);
        }
    }

    /// <summary>The usable addresses: of adapters that are up, without loopback and self-assigned ones.</summary>
    private static HashSet<IPAddress> Addresses()
    {
        try
        {
            return
            [
                .. NetworkInterface.GetAllNetworkInterfaces()
                    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                        adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                    .Select(unicast => unicast.Address)
                    .Where(address => !address.IsIPv6LinkLocal && address.GetAddressBytes() is not [169, 254, _, _]),
            ];
        }
        catch (NetworkInformationException)
        {
            return []; // the network is changing, and its event will come again
        }
    }
}
