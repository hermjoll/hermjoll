namespace Hermjoll.Benchmarks.Harness;

/// <summary>
/// Configuration and scaling ceilings for a 1x -> 8x separate-tree scaling benchmark.
/// </summary>
public sealed record ScalingBenchmarkSpec(
    string Name,
    int BaseSize,
    int WarmupIterations = 3,
    int MeasuredIterations = 9,
    double MaxWorkRatio = ScalingBenchmarkSpec.StandardMaxRatio,
    double MaxAllocationRatio = ScalingBenchmarkSpec.StandardMaxRatio)
{
    public const int ScaleFactor = 8;
    public const double StandardMaxRatio = 9.0;
    public const double ExtraneousMaxRatio = 10.5;

    public int ScaledSize => checked(BaseSize * ScaleFactor);

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new ArgumentException("Benchmark name must not be empty.", nameof(Name));
        }

        if (BaseSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(BaseSize), BaseSize, "BaseSize must be positive.");
        }

        _ = ScaledSize;

        if (WarmupIterations < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(WarmupIterations), WarmupIterations, "WarmupIterations must be non-negative.");
        }

        if (MeasuredIterations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MeasuredIterations), MeasuredIterations, "MeasuredIterations must be positive.");
        }

        if (double.IsNaN(MaxWorkRatio) || double.IsInfinity(MaxWorkRatio) || MaxWorkRatio <= 0.0 || MaxWorkRatio > ExtraneousMaxRatio)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxWorkRatio),
                MaxWorkRatio,
                $"MaxWorkRatio must be in (0, {ExtraneousMaxRatio}].");
        }

        if (double.IsNaN(MaxAllocationRatio) || double.IsInfinity(MaxAllocationRatio) || MaxAllocationRatio <= 0.0 || MaxAllocationRatio > ExtraneousMaxRatio)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxAllocationRatio),
                MaxAllocationRatio,
                $"MaxAllocationRatio must be in (0, {ExtraneousMaxRatio}].");
        }
    }
}
