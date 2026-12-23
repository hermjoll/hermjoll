using System.Globalization;
using System.Text;

namespace Hermjoll.FlipRelay;

/// <summary>
/// Immutable telemetry snapshot reported by <see cref="FlipRelayMetrics"/>.
/// </summary>
public readonly record struct FlipRelayMetricsSnapshot(
    int ActivePeers,
    long DatagramsReceived,
    long KeepalivesHandled,
    long EndpointObservesHandled,
    long PunchCoordinatesHandled,
    long RelayForwardsHandled,
    long RelayBroadcastsHandled,
    long RelayedBytesForwarded,
    long HopLimitZeroDropped,
    long RateLimitedDropped,
    long PeerCapDropped,
    long MalformedDropped,
    long UnknownTargetDropped,
    long SelfLoopDropped,
    long OversizedDropped,
    long EndpointMismatchDropped,
    long EpochMismatchDropped = 0,
    long EpochAdvisoriesSent = 0);

/// <summary>
/// Lock-free atomic metrics store and Prometheus text-format exporter for <see cref="FlipRelayServer"/>.
/// </summary>
public sealed class FlipRelayMetrics
{
    private long _datagramsReceived;
    private long _keepalivesHandled;
    private long _endpointObservesHandled;
    private long _punchCoordinatesHandled;
    private long _relayForwardsHandled;
    private long _relayBroadcastsHandled;
    private long _relayedBytesForwarded;
    private long _hopLimitZeroDropped;
    private long _rateLimitedDropped;
    private long _peerCapDropped;
    private long _malformedDropped;
    private long _unknownTargetDropped;
    private long _selfLoopDropped;
    private long _oversizedDropped;
    private long _endpointMismatchDropped;
    private long _epochMismatchDropped;
    private long _epochAdvisoriesSent;

    public void RecordDatagramReceived() => Interlocked.Increment(ref _datagramsReceived);

    public void RecordKeepalive() => Interlocked.Increment(ref _keepalivesHandled);

    public void RecordEndpointObserve() => Interlocked.Increment(ref _endpointObservesHandled);

    public void RecordPunchCoordinate() => Interlocked.Increment(ref _punchCoordinatesHandled);

    public void RecordRelayForward(int bytes)
    {
        Interlocked.Increment(ref _relayForwardsHandled);
        Interlocked.Add(ref _relayedBytesForwarded, bytes);
    }

    public void RecordRelayBroadcast(int totalBytes)
    {
        Interlocked.Increment(ref _relayBroadcastsHandled);
        Interlocked.Add(ref _relayedBytesForwarded, totalBytes);
    }

    public void RecordHopLimitZeroDrop() => Interlocked.Increment(ref _hopLimitZeroDropped);

    public void RecordRateLimitedDrop() => Interlocked.Increment(ref _rateLimitedDropped);

    public void RecordPeerCapDrop() => Interlocked.Increment(ref _peerCapDropped);

    public void RecordMalformedDrop() => Interlocked.Increment(ref _malformedDropped);

    public void RecordUnknownTargetDrop() => Interlocked.Increment(ref _unknownTargetDropped);

    public void RecordSelfLoopDrop() => Interlocked.Increment(ref _selfLoopDropped);

    public void RecordOversizedDrop() => Interlocked.Increment(ref _oversizedDropped);

    public void RecordEndpointMismatchDrop() => Interlocked.Increment(ref _endpointMismatchDropped);

    public void RecordEpochMismatchDrop() => Interlocked.Increment(ref _epochMismatchDropped);

    public void RecordEpochAdvisorySent() => Interlocked.Increment(ref _epochAdvisoriesSent);

    public FlipRelayMetricsSnapshot Snapshot(int activePeers) =>
        new(
            ActivePeers: activePeers,
            DatagramsReceived: Volatile.Read(ref _datagramsReceived),
            KeepalivesHandled: Volatile.Read(ref _keepalivesHandled),
            EndpointObservesHandled: Volatile.Read(ref _endpointObservesHandled),
            PunchCoordinatesHandled: Volatile.Read(ref _punchCoordinatesHandled),
            RelayForwardsHandled: Volatile.Read(ref _relayForwardsHandled),
            RelayBroadcastsHandled: Volatile.Read(ref _relayBroadcastsHandled),
            RelayedBytesForwarded: Volatile.Read(ref _relayedBytesForwarded),
            HopLimitZeroDropped: Volatile.Read(ref _hopLimitZeroDropped),
            RateLimitedDropped: Volatile.Read(ref _rateLimitedDropped),
            PeerCapDropped: Volatile.Read(ref _peerCapDropped),
            MalformedDropped: Volatile.Read(ref _malformedDropped),
            UnknownTargetDropped: Volatile.Read(ref _unknownTargetDropped),
            SelfLoopDropped: Volatile.Read(ref _selfLoopDropped),
            OversizedDropped: Volatile.Read(ref _oversizedDropped),
            EndpointMismatchDropped: Volatile.Read(ref _endpointMismatchDropped),
            EpochMismatchDropped: Volatile.Read(ref _epochMismatchDropped),
            EpochAdvisoriesSent: Volatile.Read(ref _epochAdvisoriesSent));

    public string FormatPrometheusText(int activePeers)
    {
        var s = Snapshot(activePeers);
        var sb = new StringBuilder(1280);
        AppendMetric(sb, "hermjoll_relay_active_peers", "gauge", s.ActivePeers);
        AppendMetric(sb, "hermjoll_relay_datagrams_received_total", "counter", s.DatagramsReceived);
        AppendMetric(sb, "hermjoll_relay_keepalives_total", "counter", s.KeepalivesHandled);
        AppendMetric(sb, "hermjoll_relay_endpoint_observes_total", "counter", s.EndpointObservesHandled);
        AppendMetric(sb, "hermjoll_relay_punch_coordinates_total", "counter", s.PunchCoordinatesHandled);
        AppendMetric(sb, "hermjoll_relay_forwards_total", "counter", s.RelayForwardsHandled);
        AppendMetric(sb, "hermjoll_relay_broadcasts_total", "counter", s.RelayBroadcastsHandled);
        AppendMetric(sb, "hermjoll_relay_forwarded_bytes_total", "counter", s.RelayedBytesForwarded);
        AppendMetric(sb, "hermjoll_relay_hop_limit_zero_dropped_total", "counter", s.HopLimitZeroDropped);
        AppendMetric(sb, "hermjoll_relay_rate_limited_dropped_total", "counter", s.RateLimitedDropped);
        AppendMetric(sb, "hermjoll_relay_peer_cap_dropped_total", "counter", s.PeerCapDropped);
        AppendMetric(sb, "hermjoll_relay_malformed_dropped_total", "counter", s.MalformedDropped);
        AppendMetric(sb, "hermjoll_relay_unknown_target_dropped_total", "counter", s.UnknownTargetDropped);
        AppendMetric(sb, "hermjoll_relay_self_loop_dropped_total", "counter", s.SelfLoopDropped);
        AppendMetric(sb, "hermjoll_relay_oversized_dropped_total", "counter", s.OversizedDropped);
        AppendMetric(sb, "hermjoll_relay_endpoint_mismatch_dropped_total", "counter", s.EndpointMismatchDropped);
        AppendMetric(sb, "hermjoll_relay_epoch_mismatch_dropped_total", "counter", s.EpochMismatchDropped);
        AppendMetric(sb, "hermjoll_relay_epoch_advisories_sent_total", "counter", s.EpochAdvisoriesSent);
        return sb.ToString();
    }

    private static void AppendMetric(StringBuilder sb, string name, string type, long value)
    {
        sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        sb.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }
}
