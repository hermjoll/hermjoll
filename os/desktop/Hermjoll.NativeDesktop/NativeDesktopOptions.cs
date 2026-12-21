using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Hermjoll.Native.Tcb;
using Laeradr.Simulator.Scaled;

namespace Hermjoll.NativeDesktop;

/// <summary>
/// Command-line startup options for the hardware-only <c>Hermjoll.NativeDesktop</c> launcher
/// (SPEC-OS-NATIVE-BOOT Section 3.2).
/// </summary>
public sealed class NativeDesktopOptions
{
    public const int ExactTrustAnchorBytes = 8 + NativeBootSigningKeyPair.Ed25519PublicKeyLength + NativeBootSigningKeyPair.MlDsa65PublicKeyLength;
    public const int PaddedTrustAnchorBytes = 2048;

    private readonly List<string> _peerEndPoints = [];
    private readonly List<string> _relayEndPoints = [];

    public string BootImagePath { get; set; } = "hermjoll-os.hnbi";

    public string TrustAnchorPath { get; set; } = "hermjoll-os.trust";

    public string? DiskImagePath { get; set; }

    public ChipProfileKind MeshProfile { get; set; } = ChipProfileKind.HighScale;

    public int UdpPort { get; set; }

    public IReadOnlyList<string> PeerEndPoints => _peerEndPoints;

    public IReadOnlyList<string> RelayEndPoints => _relayEndPoints;

    public bool Headless { get; set; }

    public int HeadlessTicks { get; set; } = 1;

    public string? RecordReplayPath { get; set; }

    public string? ReplayPath { get; set; }

    public bool ShowHelp { get; set; }

    public static NativeDesktopOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var opts = new NativeDesktopOptions();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--boot-image" when i + 1 < args.Length:
                    opts.BootImagePath = RequireNonEmpty(args[++i], "--boot-image");
                    break;
                case "--trust-anchor" when i + 1 < args.Length:
                    opts.TrustAnchorPath = RequireNonEmpty(args[++i], "--trust-anchor");
                    break;
                case "--disk-image" when i + 1 < args.Length:
                    opts.DiskImagePath = RequireNonEmpty(args[++i], "--disk-image");
                    break;
                case "--mesh" when i + 1 < args.Length:
                    opts.MeshProfile = ParseMeshProfile(args[++i]);
                    break;
                case "--udp-port" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                        || port < 0
                        || port > 65535)
                    {
                        throw new ArgumentException("Invalid --udp-port value (expected 0..65535).");
                    }

                    opts.UdpPort = port;
                    break;
                case "--peer" when i + 1 < args.Length:
                    var peerRaw = RequireNonEmpty(args[++i], "--peer");
                    opts.AddPeerEndPoint(peerRaw);
                    break;
                case "--relay" when i + 1 < args.Length:
                    var relayRaw = RequireNonEmpty(args[++i], "--relay");
                    opts.AddRelayEndPoint(relayRaw);
                    break;
                case "--headless":
                    opts.Headless = true;
                    break;
                case "--headless-ticks" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) || ticks < 0)
                    {
                        throw new ArgumentException("Invalid --headless-ticks value.");
                    }

                    opts.HeadlessTicks = ticks;
                    break;
                case "--record-replay" when i + 1 < args.Length:
                    opts.RecordReplayPath = RequireNonEmpty(args[++i], "--record-replay");
                    break;
                case "--replay" when i + 1 < args.Length:
                    opts.ReplayPath = RequireNonEmpty(args[++i], "--replay");
                    break;
                case "--help":
                case "-h":
                    opts.ShowHelp = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown or incomplete CLI argument: '{args[i]}'.");
            }
        }

        return opts;
    }

    public static ChipProfileKind ParseMeshProfile(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return raw.ToUpperInvariant() switch
        {
            "4X4" or "COMPACT" or "COMPACTTEST" => ChipProfileKind.CompactTest,
            "8X8" or "DESKTOP" or "DESKTOPNATIVE" => ChipProfileKind.DesktopNative,
            "16X16" or "HIGH" or "HIGHSCALE" => ChipProfileKind.HighScale,
            _ => throw new ArgumentException($"Unsupported --mesh profile '{raw}'; expected 4x4, 8x8, or 16x16."),
        };
    }

    /// <summary>
    /// Decodes and strictly validates a binary <c>.trust</c> anchor file encoded by
    /// <see cref="NativeBootTrustAnchor.EncodeForBootBuffer"/> (exact 1992 bytes or 2048-byte zero-padded).
    /// </summary>
    public static NativeBootTrustAnchor LoadTrustAnchorFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != ExactTrustAnchorBytes && bytes.Length != PaddedTrustAnchorBytes)
        {
            throw new InvalidDataException(
                $"Trust anchor file '{path}' has invalid length {bytes.Length} bytes (expected {ExactTrustAnchorBytes} or {PaddedTrustAnchorBytes}).");
        }

        for (var i = ExactTrustAnchorBytes; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
            {
                throw new InvalidDataException($"Trust anchor file '{path}' contains non-zero trailing padding at byte {i}.");
            }
        }

        var epoch = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(0, 8));
        var edPub = bytes.AsSpan(8, NativeBootSigningKeyPair.Ed25519PublicKeyLength).ToArray();
        var mlPub = bytes.AsSpan(8 + NativeBootSigningKeyPair.Ed25519PublicKeyLength, NativeBootSigningKeyPair.MlDsa65PublicKeyLength).ToArray();
        return new NativeBootTrustAnchor(edPub, mlPub, epoch);
    }

    public void AddPeerEndPoint(string peerEndPoint)
    {
        var normalized = ValidatePeerEndPoint(peerEndPoint);
        _peerEndPoints.Add(normalized);
    }

    public void AddRelayEndPoint(string relayEndPoint)
    {
        if (!TryParsePeerEndPoint(relayEndPoint, out _, out _, out _, out var normalized))
        {
            throw new ArgumentException($"Invalid --relay endpoint '{relayEndPoint}' (expected <host:port> with port 1..65535).");
        }

        _relayEndPoints.Add(normalized);
    }

    /// <summary>
    /// Strictly validates a <c>host:port</c> (IPv4, bracketed IPv6, <c>localhost</c>, or DNS hostname)
    /// endpoint specification without performing blocking network I/O.
    /// </summary>
    public static string ValidatePeerEndPoint(string raw)
    {
        if (!TryParsePeerEndPoint(raw, out _, out _, out _, out var normalized))
        {
            throw new ArgumentException($"Invalid --peer endpoint '{raw}' (expected <host:port> with port 1..65535).");
        }

        return normalized;
    }

    /// <summary>
    /// Parses and resolves a validated <c>host:port</c> peer endpoint string into one or more UDP <see cref="IPEndPoint"/>s.
    /// When <paramref name="preferredFamily"/> is <c>null</c>, returns all resolved IPv4/IPv6 endpoints (with <c>localhost</c>
    /// resolving to IPv4 loopback).
    /// </summary>
    public static IReadOnlyList<IPEndPoint> ResolvePeerEndPoints(string raw, AddressFamily? preferredFamily = null)
    {
        if (!TryParsePeerEndPoint(raw, out var ipEndPoint, out var host, out var port, out _))
        {
            throw new ArgumentException($"Invalid peer endpoint '{raw}' (expected <host:port> with port 1..65535).");
        }

        if (ipEndPoint is not null)
        {
            return [ipEndPoint];
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            var loopback = preferredFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
            return [new IPEndPoint(loopback, port)];
        }

        IPAddress[] addresses;
        try
        {
            addresses = Dns.GetHostAddresses(host);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new InvalidOperationException($"Failed to resolve peer host '{host}': {ex.Message}", ex);
        }

        var valid = new List<IPEndPoint>(addresses.Length);
        foreach (var addr in addresses)
        {
            if ((addr.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                && !IsDisallowedPeerAddress(addr))
            {
                valid.Add(new IPEndPoint(addr, port));
            }
        }

        if (valid.Count == 0)
        {
            throw new InvalidOperationException($"Peer host '{host}' resolved to zero valid IP addresses.");
        }

        if (preferredFamily is AddressFamily targetFamily)
        {
            var preferred = new List<IPEndPoint>(valid.Count);
            foreach (var ep in valid)
            {
                if (ep.AddressFamily == targetFamily)
                {
                    preferred.Add(ep);
                }
            }

            if (preferred.Count > 0)
            {
                return preferred;
            }
        }

        return valid;
    }

    private static bool TryParsePeerEndPoint(
        string? raw,
        out IPEndPoint? parsedIpEndPoint,
        out string host,
        out int port,
        out string normalized)
    {
        parsedIpEndPoint = null;
        host = string.Empty;
        port = 0;
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (IPEndPoint.TryParse(trimmed, out var ipEp))
        {
            if (ipEp.Port is < 1 or > 65535 || IsDisallowedPeerAddress(ipEp.Address))
            {
                return false;
            }

            parsedIpEndPoint = ipEp;
            port = ipEp.Port;
            normalized = ipEp.ToString();
            return true;
        }

        var colonIndex = trimmed.AsSpan().LastIndexOf(':');
        if (colonIndex <= 0 || colonIndex >= trimmed.Length - 1)
        {
            return false;
        }

        var rawHost = trimmed[..colonIndex];
        var rawPort = trimmed[(colonIndex + 1)..];
        if (rawHost.Length > 253
            || rawHost.Contains(':', StringComparison.Ordinal)
            || rawHost.Contains('[', StringComparison.Ordinal)
            || rawHost.Contains(']', StringComparison.Ordinal)
            || !int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort)
            || parsedPort is < 1 or > 65535)
        {
            return false;
        }

        if (Uri.CheckHostName(rawHost) != UriHostNameType.Dns
            || !HasValidDnsLabelLengths(rawHost)
            || LooksLikeMalformedNumericIpv4(rawHost))
        {
            return false;
        }

        host = rawHost;
        port = parsedPort;
        normalized = $"{rawHost}:{parsedPort.ToString(CultureInfo.InvariantCulture)}";
        return true;
    }

    private static bool IsDisallowedPeerAddress(IPAddress address)
    {
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None))
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            var v4 = address.MapToIPv4();
            if (v4.Equals(IPAddress.Any) || v4.Equals(IPAddress.None))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasValidDnsLabelLengths(string rawHost)
    {
        var span = rawHost.AsSpan();
        if (span.EndsWith('.'))
        {
            span = span[..^1];
            if (span.IsEmpty)
            {
                return false;
            }
        }

        var labelLen = 0;
        foreach (var ch in span)
        {
            if (ch == '.')
            {
                if (labelLen is 0 or > 63)
                {
                    return false;
                }

                labelLen = 0;
            }
            else
            {
                labelLen++;
                if (labelLen > 63)
                {
                    return false;
                }
            }
        }

        return labelLen is >= 1 and <= 63;
    }

    private static bool LooksLikeMalformedNumericIpv4(string rawHost)
    {
        var hasDot = false;
        foreach (var ch in rawHost)
        {
            if (ch == '.')
            {
                hasDot = true;
                continue;
            }

            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return hasDot;
    }

    private static string RequireNonEmpty(string value, string flagName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"CLI flag '{flagName}' requires a non-empty value.");
        }

        return value;
    }

    public static string UsageText =>
        "Usage: Hermjoll.NativeDesktop --boot-image <path.hnbi> --trust-anchor <path.trust> " +
        "[--disk-image <path.hdsk>] [--mesh 4x4|8x8|16x16] [--udp-port <port>] [--peer <host:port>] " +
        "[--relay <host:port>] [--headless] [--headless-ticks <n>] [--record-replay <path>] [--replay <path>]";
}
