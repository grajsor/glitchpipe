using System.Net;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// The network is back, or the PC has woken: every SSH tab that waits for its next attempt, or gave up after the
/// give-up time, tries at once (PLAN.md 3.7). One listener for the app.
/// </summary>
internal static class NetworkBack
{
    /// <summary>Windows says so for each address that comes or goes: they are looked at once it has been quiet this long.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    private static HashSet<IPAddress> s_had = [];
    private static bool s_woke;

    /// <summary>Called once, on the UI thread; the rest runs there too, but for reading the addresses.</summary>
    public static async void Listen()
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

    /// <summary>The event comes for an address that goes, too: only one that was not there at the last look counts, or a wake.</summary>
    private static async void Look()
    {
        HashSet<IPAddress> now = await Task.Run(Addresses);
        bool came = !now.IsSubsetOf(s_had);
        s_had = now;
        if (now.Count == 0 || !(came || s_woke))
        {
            return; // after a wake the network may come later: its event does it then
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

    /// <summary>The addresses that lead somewhere: of adapters that are up, no loopback, none that Windows gave itself for want of one.</summary>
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
            return []; // the network is changing just now: its event comes again
        }
    }
}
