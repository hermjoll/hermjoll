using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Laeradr.Peripherals.Nic;

namespace Hermjoll.FlipRelay;

/// <summary>
/// Command-line configuration for the headless zero-trust <c>Hermjoll.FlipRelay</c> server
/// (SPEC-NETWORK-IP-PROTOCOL Section 7, SPEC-GOV-PROTOCOL-RESET Section 3.1/3.2.B, PLAN-HETZNER-FLIP-RELAYS Section 5.2).
/// </summary>
public sealed class FlipRelayOptions
{
    public const int DefaultListenUdpPort = 4318;
    public const int DefaultAltUdpPort = 0;
    public const int DefaultHopLimit = 1;
    public const int DefaultMaxPeers = 4096;
    public const int DefaultMaxPeerKbps = 2048;
    public const string DefaultMetricsBind = "127.0.0.1:9108";
    public const int DefaultPeerTtlSeconds = 120;
    public const uint DefaultNetworkId = UdpRelayProtocol.DefaultNetworkId;
    public const uint DefaultNetworkEpoch = UdpRelayProtocol.DefaultNetworkEpoch;

    public IPAddress BindAddress { get; set; } = IPAddress.Any;

    public int ListenUdpPort { get; set; } = DefaultListenUdpPort;

    public int AltUdpPort { get; set; } = DefaultAltUdpPort;

    public int HopLimit { get; set; } = DefaultHopLimit;

    public int MaxPeers { get; set; } = DefaultMaxPeers;

    public int MaxPeerKbps { get; set; } = DefaultMaxPeerKbps;

    public string MetricsBind { get; set; } = DefaultMetricsBind;

    public IPEndPoint? MetricsEndPoint { get; set; } = new(IPAddress.Loopback, 9108);

    public int PeerTtlSeconds { get; set; } = DefaultPeerTtlSeconds;

    public uint NetworkId { get; set; } = DefaultNetworkId;

    public uint NetworkEpoch { get; set; } = DefaultNetworkEpoch;

    public bool HasSunsetNotice { get; set; }

    public bool ShowHelp { get; set; }

    public static string UsageText =>
        "Usage: Hermjoll.FlipRelay [--listen-udp <port>] [--alt-udp <port>] [--hop-limit <1..8>] " +
        "[--max-peers <1..65536>] [--max-peer-kbps <1..1000000>] " +
        "[--network-id <HMJ1|HMJT|HMJL|0x...>] [--network-epoch <u32>=1] " +
        "[--metrics-bind <host:port|none>] [--bind-address <ip>] [--peer-ttl-seconds <5..3600>]";

    public static FlipRelayOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var opts = new FlipRelayOptions();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--listen-udp" when i + 1 < args.Length:
                    opts.ListenUdpPort = ParseIntInRange(args[++i], 0, 65535, "--listen-udp");
                    break;
                case "--alt-udp" when i + 1 < args.Length:
                    opts.AltUdpPort = ParseIntInRange(args[++i], 0, 65535, "--alt-udp");
                    break;
                case "--hop-limit" when i + 1 < args.Length:
                    opts.HopLimit = ParseIntInRange(args[++i], 1, 8, "--hop-limit");
                    break;
                case "--max-peers" when i + 1 < args.Length:
                    opts.MaxPeers = ParseIntInRange(args[++i], 1, 65536, "--max-peers");
                    break;
                case "--max-peer-kbps" when i + 1 < args.Length:
                    opts.MaxPeerKbps = ParseIntInRange(args[++i], 1, 1_000_000, "--max-peer-kbps");
                    break;
                case "--network-id" when i + 1 < args.Length:
                    opts.NetworkId = ParseNetworkId(args[++i]);
                    break;
                case "--network-epoch" when i + 1 < args.Length:
                    opts.NetworkEpoch = ParseNetworkEpoch(args[++i]);
                    break;
                case "--metrics-bind" when i + 1 < args.Length:
                    opts.SetMetricsBind(args[++i]);
                    break;
                case "--bind-address" when i + 1 < args.Length:
                    opts.BindAddress = ParseBindAddress(args[++i]);
                    break;
                case "--peer-ttl-seconds" when i + 1 < args.Length:
                    opts.PeerTtlSeconds = ParseIntInRange(args[++i], 5, 3600, "--peer-ttl-seconds");
                    break;
                case "--help":
                case "-h":
                    opts.ShowHelp = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown or incomplete CLI argument: '{args[i]}'.");
            }
        }

        opts.Validate();
        return opts;
    }

    public static uint ParseNetworkId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Invalid --network-id value: value cannot be empty.");
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "HMJ1", StringComparison.OrdinalIgnoreCase))
        {
            return UdpRelayProtocol.DefaultNetworkId;
        }

        if (string.Equals(trimmed, "HMJT", StringComparison.OrdinalIgnoreCase))
        {
            return UdpRelayProtocol.TestnetNetworkId;
        }

        if (string.Equals(trimmed, "HMJL", StringComparison.OrdinalIgnoreCase))
        {
            return UdpRelayProtocol.LocalNetworkId;
        }

        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = trimmed[2..].Replace("_", string.Empty, StringComparison.Ordinal);
            if (hex.Length > 0
                && uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsedHex)
                && parsedHex != 0)
            {
                return parsedHex;
            }

            throw new ArgumentException($"Invalid --network-id hex value '{raw}' (expected non-zero 32-bit unsigned hex).");
        }

        if (uint.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedDec)
            && parsedDec != 0)
        {
            return parsedDec;
        }

        throw new ArgumentException($"Invalid --network-id value '{raw}' (expected HMJ1, HMJT, HMJL, or non-zero 0x... u32).");
    }

    public static uint ParseNetworkEpoch(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !uint.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
            || epoch == 0)
        {
            throw new ArgumentException($"Invalid --network-epoch value '{raw}' (expected unsigned integer >= 1).");
        }

        return epoch;
    }

    public static string FormatNetworkId(uint networkId) => networkId switch
    {
        UdpRelayProtocol.DefaultNetworkId => "HMJ1",
        UdpRelayProtocol.TestnetNetworkId => "HMJT",
        UdpRelayProtocol.LocalNetworkId => "HMJL",
        _ => $"0x{networkId:X8}",
    };

    public void SetMetricsBind(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("CLI flag '--metrics-bind' requires a non-empty value.");
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "disabled", StringComparison.OrdinalIgnoreCase))
        {
            MetricsBind = "none";
            MetricsEndPoint = null;
            return;
        }

        if (!IPEndPoint.TryParse(trimmed, out var ep)
            || ep.Port is < 0 or > 65535
            || ep.Address.Equals(IPAddress.None)
            || ep.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException($"Invalid --metrics-bind endpoint '{raw}' (expected <loopback-ip:port> or 'none').");
        }

        if (!IsLoopbackAddress(ep.Address))
        {
            throw new ArgumentException($"Invalid --metrics-bind endpoint '{raw}': metrics listener must bind strictly to a loopback address (e.g. 127.0.0.1:9108 or [::1]:9108).");
        }

        MetricsBind = ep.ToString();
        MetricsEndPoint = ep;
    }

    public void Validate()
    {
        if (ListenUdpPort is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(ListenUdpPort), ListenUdpPort, "ListenUdpPort must be in 0..65535.");
        }

        if (AltUdpPort is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(AltUdpPort), AltUdpPort, "AltUdpPort must be in 0..65535.");
        }

        if (ListenUdpPort > 0 && AltUdpPort == ListenUdpPort)
        {
            throw new ArgumentException("--alt-udp port cannot match --listen-udp port.");
        }

        if (HopLimit is < 1 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(HopLimit), HopLimit, "HopLimit must be in 1..8.");
        }

        if (MaxPeers is < 1 or > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPeers), MaxPeers, "MaxPeers must be in 1..65536.");
        }

        if (MaxPeerKbps is < 1 or > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPeerKbps), MaxPeerKbps, "MaxPeerKbps must be in 1..1000000.");
        }

        if (PeerTtlSeconds is < 5 or > 3600)
        {
            throw new ArgumentOutOfRangeException(nameof(PeerTtlSeconds), PeerTtlSeconds, "PeerTtlSeconds must be in 5..3600.");
        }

        if (NetworkId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(NetworkId), NetworkId, "NetworkId must be non-zero.");
        }

        if (NetworkEpoch == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(NetworkEpoch), NetworkEpoch, "NetworkEpoch must be >= 1.");
        }

        if (BindAddress is null || BindAddress.Equals(IPAddress.None)
            || BindAddress.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException("BindAddress must be a valid IPv4 or IPv6 address.");
        }

        if (MetricsEndPoint is IPEndPoint metricsEp)
        {
            if (metricsEp.Port is < 0 or > 65535
                || metricsEp.Address.Equals(IPAddress.None)
                || metricsEp.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                || !IsLoopbackAddress(metricsEp.Address))
            {
                throw new ArgumentException($"MetricsEndPoint '{metricsEp}' must be a valid loopback IPv4 or IPv6 endpoint.");
            }
        }
    }

    private static bool IsLoopbackAddress(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(normalized);
    }

    private static int ParseIntInRange(string raw, int min, int max, string flagName)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            || val < min
            || val > max)
        {
            throw new ArgumentException($"Invalid {flagName} value '{raw}' (expected integer in {min}..{max}).");
        }

        return val;
    }

    private static IPAddress ParseBindAddress(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !IPAddress.TryParse(raw.Trim(), out var ip)
            || ip.Equals(IPAddress.None)
            || ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException($"Invalid --bind-address IP '{raw}'.");
        }

        return ip;
    }
}
