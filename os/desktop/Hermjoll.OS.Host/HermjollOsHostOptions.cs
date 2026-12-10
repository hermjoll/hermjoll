using System.Globalization;
using System.Net;
using Hermjoll.Network.CacheEngine.Transport;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.Host;

/// <summary>
/// Configuration for booting a live interactive HermjollOS host session.
/// </summary>
public sealed record HermjollOsHostOptions(
    string? MachineName = null,
    string DomainLabel = "atelier",
    IPAddress? ListenAddress = null,
    int ListenPort = 0,
    IReadOnlyList<IPEndPoint>? BootstrapPeers = null,
    bool AutoDiscoverLocalhostPorts = true,
    string? DataDirectory = null,
    string VaultPassphrase = "hermjoll",
    bool StartLocked = true,
    bool BootOsOnStartup = false,
    int DisplayWidth = 1280,
    int DisplayHeight = 720,
    int MeshWidth = 4,
    int MeshHeight = 4)
{
    public const int DefaultDiscoveryPortStart = 4318;
    public const int DefaultDiscoveryPortEnd = 4325;

    /// <summary>
    /// Parses CLI flags shared by <c>Hermjoll.Desktop</c> and <c>Laeradr.Workbench</c>.
    /// Supports: <c>--name</c>, <c>--port</c>, <c>--peer host:port</c> (repeatable),
    /// <c>--listen-any</c>, <c>--data-dir &lt;path&gt;</c>, <c>--persist</c> (auto per-machine folder under
    /// local app data), <c>--passphrase</c>, <c>--unlock</c>, <c>--boot-os</c>, and <c>--no-auto-discover</c>.
    /// </summary>
    public static HermjollOsHostOptions ParseCommandLine(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? machineName = null;
        var domainLabel = "atelier";
        var listenAddress = IPAddress.Loopback;
        var listenPort = 0;
        var peers = new List<IPEndPoint>();
        var autoDiscover = true;
        string? dataDir = null;
        var autoPersist = false;
        var passphrase = "hermjoll";
        var startLocked = true;
        var bootOsOnStartup = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--name" when i + 1 < args.Length:
                    machineName = args[++i];
                    break;
                case "--domain" when i + 1 < args.Length:
                    domainLabel = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) && parsedPort is >= 0 and <= 65535:
                    listenPort = parsedPort;
                    i++;
                    break;
                case "--peer" when i + 1 < args.Length:
                    if (TryParseEndPoint(args[++i], out var peerEp))
                    {
                        peers.Add(peerEp);
                    }

                    break;
                case "--listen-any":
                    listenAddress = IPAddress.Any;
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    dataDir = args[++i];
                    break;
                case "--persist":
                    autoPersist = true;
                    break;
                case "--passphrase" when i + 1 < args.Length:
                    passphrase = args[++i];
                    break;
                case "--unlock":
                    startLocked = false;
                    break;
                case "--boot-os":
                    bootOsOnStartup = true;
                    break;
                case "--no-auto-discover":
                    autoDiscover = false;
                    break;
            }
        }

        if (autoPersist && string.IsNullOrWhiteSpace(dataDir))
        {
            dataDir = GetDefaultMachineDataDirectory(machineName ?? (listenPort > 0 ? $"hermjoll-{listenPort}" : "default"));
        }

        return new HermjollOsHostOptions(
            MachineName: machineName,
            DomainLabel: domainLabel,
            ListenAddress: listenAddress,
            ListenPort: listenPort,
            BootstrapPeers: peers,
            AutoDiscoverLocalhostPorts: autoDiscover,
            DataDirectory: dataDir,
            VaultPassphrase: passphrase,
            StartLocked: startLocked,
            BootOsOnStartup: bootOsOnStartup);
    }

    public static string GetDefaultMachineDataDirectory(string machineName)
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }

        var safeName = SanitizeDirectoryName(machineName);
        return Path.Combine(baseDir, "hermjoll", "machines", safeName);
    }

    private static string SanitizeDirectoryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "default";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0 || char.IsWhiteSpace(chars[i]))
            {
                chars[i] = '-';
            }
        }

        return new string(chars);
    }

    public static bool TryParseEndPoint(string text, out IPEndPoint endPoint)
    {
        endPoint = new IPEndPoint(IPAddress.Loopback, DefaultDiscoveryPortStart);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (IPEndPoint.TryParse(trimmed, out var parsed) && parsed.Port is >= 1 and <= 65535)
        {
            endPoint = parsed;
            return true;
        }

        // Allow bare "localhost:4319" or bare port number "4319".
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var barePort) &&
            barePort is >= 1 and <= 65535)
        {
            endPoint = new IPEndPoint(IPAddress.Loopback, barePort);
            return true;
        }

        var colonIdx = trimmed.AsSpan().LastIndexOf(':');
        if (colonIdx > 0 &&
            int.TryParse(trimmed[(colonIdx + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hostPort) &&
            hostPort is >= 1 and <= 65535)
        {
            var host = trimmed[..colonIdx];
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                endPoint = new IPEndPoint(IPAddress.Loopback, hostPort);
                return true;
            }

            try
            {
                var addresses = Dns.GetHostAddresses(host);
                var ipv4 = Array.Find(addresses, static a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                var chosen = ipv4 ?? (addresses.Length > 0 ? addresses[0] : null);
                if (chosen is not null)
                {
                    endPoint = new IPEndPoint(chosen, hostPort);
                    return true;
                }
            }
            catch (System.Net.Sockets.SocketException)
            {
                return false;
            }
        }

        return false;
    }
}

/// <summary>
/// Live discovered / connected FLIP peer tracked by <see cref="HermjollOsHostSession"/>.
/// </summary>
public sealed record ConnectedPeerInfo(
    NodeId NodeId,
    ulong HwAddr,
    FlipAddr ShellActorAddr,
    string MachineName,
    IPEndPoint? RemoteEndPoint,
    bool HasFlipSession,
    SuiteId? SessionSuite,
    long? LastPingRttMs,
    DateTimeOffset LastSeenUtc)
{
    public string ShortNodeId => NodeId.ToString()[..12];

    public string EndPointLabel => RemoteEndPoint?.ToString() ?? $"L2:{HwAddr:X16}";

    public string SummaryLine
    {
        get
        {
            var status = HasFlipSession ? "PQ-FLIP" : "L2-Discovered";
            var rtt = LastPingRttMs.HasValue ? $" ({LastPingRttMs.Value} ms)" : string.Empty;
            return $"{MachineName} [{ShortNodeId}] @ {EndPointLabel} — {status}{rtt}";
        }
    }
}

/// <summary>
/// Chat message or signed content-addressed Journal note exchanged over FLIP between HermjollOS instances.
/// </summary>
public sealed record PeerFeedEntry(
    DateTimeOffset TimestampUtc,
    string SenderName,
    bool IsOutbound,
    bool IsSignedNote,
    string Title,
    string Body,
    ContentHash? ObjectHash = null)
{
    public string DisplayLine
    {
        get
        {
            var dir = IsOutbound ? "->" : "<-";
            var kind = IsSignedNote ? "[HJOB Note]" : "[FLIP Msg]";
            var hashSuffix = ObjectHash.HasValue ? $" #{ObjectHash.Value.ToString()[..10]}" : string.Empty;
            return $"{TimestampUtc:HH:mm:ss} {dir} {SenderName} {kind} {Title}: {Body}{hashSuffix}";
        }
    }
}
