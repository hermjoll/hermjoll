namespace Hermjoll.Benchmarks.Harness;

/// <summary>
/// Measured 1x -> 8x work and allocation scaling outcome for a single benchmark.
/// </summary>
public sealed record ScalingBenchmarkResult(
    string Name,
    int BaseSize,
    int ScaledSize,
    double MedianWork1xNs,
    double MedianWork8xNs,
    double WorkRatio,
    double MedianAlloc1xBytes,
    double MedianAlloc8xBytes,
    double AllocRatio,
    double MaxWorkRatio,
    double MaxAllocationRatio,
    bool Passed,
    string? FailureReason,
    long ChecksumSink);
