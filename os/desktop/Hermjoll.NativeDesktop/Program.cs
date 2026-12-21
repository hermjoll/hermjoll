using System.Net.Sockets;
using Avalonia;
using Laeradr.Simulator.Observability;

namespace Hermjoll.NativeDesktop;

internal static class Program
{
    public static NativeDesktopOptions StartupOptions { get; private set; } = new();

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            StartupOptions = NativeDesktopOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(NativeDesktopOptions.UsageText);
            return 2;
        }

        if (StartupOptions.ShowHelp)
        {
            Console.Out.WriteLine(NativeDesktopOptions.UsageText);
            return 0;
        }

        if (StartupOptions.Headless)
        {
            return RunHeadless(StartupOptions);
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or SocketException or ArgumentException)
        {
            Console.Error.WriteLine($"Hermjoll.NativeDesktop startup failed: {ex.Message}");
            return 4;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static int RunHeadless(NativeDesktopOptions options)
    {
        try
        {
            if (!File.Exists(options.BootImagePath))
            {
                Console.Error.WriteLine($"Boot image not found: {options.BootImagePath}");
                return 3;
            }

            if (!File.Exists(options.TrustAnchorPath))
            {
                Console.Error.WriteLine($"Trust anchor not found: {options.TrustAnchorPath}");
                return 3;
            }

            var hnbiBytes = File.ReadAllBytes(options.BootImagePath);
            var trustAnchor = NativeDesktopOptions.LoadTrustAnchorFromFile(options.TrustAnchorPath);
            ReplayLog? replayInput = null;
            if (!string.IsNullOrWhiteSpace(options.ReplayPath))
            {
                replayInput = NativeReplayCodec.LoadFromFile(options.ReplayPath);
            }

            using var host = new NativeMachineHost(new NativeMachineConfig(
                Profile: options.MeshProfile,
                DiskImagePath: options.DiskImagePath,
                UdpPort: options.UdpPort,
                EnableReplayRecording: !string.IsNullOrWhiteSpace(options.RecordReplayPath),
                ReplayInput: replayInput,
                EnableAutoUdpDiscovery: false,
                BootstrapPeers: options.PeerEndPoints.Count > 0 ? options.PeerEndPoints : null,
                RelayEndPoints: options.RelayEndPoints.Count > 0 ? options.RelayEndPoints : null));

            var boot = host.BootFromSignedImage(hnbiBytes, trustAnchor);
            if (!boot.Succeeded)
            {
                Console.Error.WriteLine($"Boot verification failed: {boot.ErrorReason}");
                return 4;
            }

            for (var i = 0; i < options.HeadlessTicks; i++)
            {
                _ = host.StepFrameTick();
            }

            if (!string.IsNullOrWhiteSpace(options.RecordReplayPath))
            {
                var log = host.ExportReplayLog();
                NativeReplayCodec.SaveToFile(options.RecordReplayPath, log);
            }

            var fbHash = host.Display.ComputeFrontBufferSha256();
            Console.Out.WriteLine(
                $"Hermjoll.NativeDesktop headless boot OK: mesh={options.MeshProfile} tiles={host.Chip.TileCount} " +
                $"frames={host.Display.FrameSequence} interactions={host.TotalOsInteractions:N0} fbSha256={fbHash}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or SocketException or ArgumentException)
        {
            Console.Error.WriteLine($"Headless execution failed: {ex.Message}");
            return 4;
        }
    }
}
