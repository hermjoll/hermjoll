namespace Hermjoll.Benchmarks.Harness;

/// <summary>
/// A workload evaluated at 1x and 8x input sizes to verify O(n log n) or better scaling.
/// </summary>
public interface IScalingBenchmark
{
    ScalingBenchmarkSpec Spec { get; }

    /// <summary>
    /// Prepares immutable or reusable input state for the given problem size outside the timed region.
    /// </summary>
    object? Prepare(int size);

    /// <summary>
    /// Executes one timed iteration and returns a checksum to prevent dead-code elimination.
    /// </summary>
    long Run(int size, object? state);
}
