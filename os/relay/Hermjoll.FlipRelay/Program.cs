using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Hermjoll.FlipRelay;

internal static class Program
{
    public static int Main(string[] args)
    {
        FlipRelayOptions options;
        try
        {
            options = FlipRelayOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(FlipRelayOptions.UsageText);
            return 2;
        }

        if (options.ShowHelp)
        {
            Console.Out.WriteLine(FlipRelayOptions.UsageText);
            return 0;
        }

        using var shutdown = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            shutdown.Set();
        };
        Console.CancelKeyPress += cancelHandler;

        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            shutdown.Set();
        });

        try
        {
            using var server = new FlipRelayServer(options);
            server.Start();

            Console.Out.WriteLine(
                $"Hermjoll.FlipRelay listening: udp={server.LocalPrimaryEndPoint}, " +
                $"alt={(server.LocalAltEndPoint?.ToString() ?? "disabled")}, " +
                $"network_id={FlipRelayOptions.FormatNetworkId(options.NetworkId)}, " +
                $"network_epoch={options.NetworkEpoch.ToString(CultureInfo.InvariantCulture)}, " +
                $"hop_limit={options.HopLimit.ToString(CultureInfo.InvariantCulture)}, " +
                $"max_peers={options.MaxPeers.ToString(CultureInfo.InvariantCulture)}, " +
                $"max_peer_kbps={options.MaxPeerKbps.ToString(CultureInfo.InvariantCulture)}, " +
                $"metrics={(server.LocalMetricsEndPoint?.ToString() ?? "disabled")}");

            shutdown.Wait();
            return 0;
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Hermjoll.FlipRelay failed to start: {ex.Message}");
            return 4;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
}
