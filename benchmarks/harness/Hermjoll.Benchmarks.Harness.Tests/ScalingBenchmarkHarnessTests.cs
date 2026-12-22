using Hermjoll.Benchmarks.Harness;
using Xunit;

namespace Hermjoll.Benchmarks.Harness.Tests;

public sealed class ScalingBenchmarkHarnessTests
{
    [Fact]
    public void Spec_validate_accepts_valid_defaults_and_extraneous_ceiling()
    {
        var standard = new ScalingBenchmarkSpec("linear", 1_024);
        standard.Validate();
        Assert.Equal(8_192, standard.ScaledSize);

        var extraneous = new ScalingBenchmarkSpec(
            "extraneous",
            512,
            WarmupIterations: 0,
            MeasuredIterations: 1,
            MaxWorkRatio: ScalingBenchmarkSpec.ExtraneousMaxRatio,
            MaxAllocationRatio: ScalingBenchmarkSpec.ExtraneousMaxRatio);
        extraneous.Validate();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Spec_validate_rejects_empty_name(string name)
    {
        var spec = new ScalingBenchmarkSpec(name, 100);
        Assert.Throws<ArgumentException>(spec.Validate);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public void Spec_validate_rejects_non_positive_base_size(int baseSize)
    {
        var spec = new ScalingBenchmarkSpec("bad-size", baseSize);
        Assert.Throws<ArgumentOutOfRangeException>(spec.Validate);
    }

    [Fact]
    public void Spec_validate_rejects_overflowing_scaled_size()
    {
        var spec = new ScalingBenchmarkSpec("overflow", int.MaxValue);
        Assert.Throws<OverflowException>(spec.Validate);
    }

    [Fact]
    public void Spec_validate_rejects_negative_warmup_and_non_positive_iterations()
    {
        var badWarmup = new ScalingBenchmarkSpec("bad-warmup", 10, WarmupIterations: -1);
        Assert.Throws<ArgumentOutOfRangeException>(badWarmup.Validate);

        var badMeasured = new ScalingBenchmarkSpec("bad-measured", 10, MeasuredIterations: 0);
        Assert.Throws<ArgumentOutOfRangeException>(badMeasured.Validate);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(10.6)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Spec_validate_rejects_invalid_ratio_ceilings(double badRatio)
    {
        var badWork = new ScalingBenchmarkSpec("bad-work", 10, MaxWorkRatio: badRatio);
        Assert.Throws<ArgumentOutOfRangeException>(badWork.Validate);

        var badAlloc = new ScalingBenchmarkSpec("bad-alloc", 10, MaxAllocationRatio: badRatio);
        Assert.Throws<ArgumentOutOfRangeException>(badAlloc.Validate);
    }

    [Fact]
    public void ComputeMedian_handles_odd_even_and_empty_spans()
    {
        Assert.Equal(5.0, ScalingBenchmarkRunner.ComputeMedian([9.0, 1.0, 5.0]));
        Assert.Equal(3.5, ScalingBenchmarkRunner.ComputeMedian([10.0, 1.0, 4.0, 3.0]));
        Assert.Throws<ArgumentException>(() => ScalingBenchmarkRunner.ComputeMedian([]));

        Assert.Equal(3.0, ScalingBenchmarkRunner.ComputeLowerQuartile([10.0, 1.0, 4.0, 3.0, 8.0]));
        Assert.Throws<ArgumentException>(() => ScalingBenchmarkRunner.ComputeLowerQuartile([]));
    }

    [Fact]
    public void ComputeRatio_handles_zero_positive_negative_and_non_finite_measurements()
    {
        Assert.Equal(1.0, ScalingBenchmarkRunner.ComputeRatio(0.0, 0.0));
        Assert.True(double.IsPositiveInfinity(ScalingBenchmarkRunner.ComputeRatio(0.0, 64.0)));
        Assert.Equal(8.0, ScalingBenchmarkRunner.ComputeRatio(100.0, 800.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalingBenchmarkRunner.ComputeRatio(-1.0, 10.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalingBenchmarkRunner.ComputeRatio(10.0, -1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalingBenchmarkRunner.ComputeRatio(double.NaN, 10.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalingBenchmarkRunner.ComputeRatio(10.0, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalingBenchmarkRunner.ComputeRatio(double.PositiveInfinity, 10.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalingBenchmarkRunner.ComputeRatio(10.0, double.PositiveInfinity));
    }

    [Fact]
    public void Evaluate_detects_passing_and_failing_work_and_allocation_ratios()
    {
        var spec = new ScalingBenchmarkSpec("eval", 1_000);

        var ok = ScalingBenchmarkRunner.Evaluate(spec, 100.0, 820.0, 64.0, 512.0, checksumSink: 42);
        Assert.True(ok.Passed);
        Assert.Null(ok.FailureReason);
        Assert.Equal(8.2, ok.WorkRatio, precision: 6);
        Assert.Equal(8.0, ok.AllocRatio, precision: 6);
        Assert.Equal(42, ok.ChecksumSink);

        var workFail = ScalingBenchmarkRunner.Evaluate(spec, 100.0, 6_400.0, 0.0, 0.0);
        Assert.False(workFail.Passed);
        Assert.Contains("work ratio", workFail.FailureReason, StringComparison.Ordinal);
        Assert.DoesNotContain("allocation ratio", workFail.FailureReason, StringComparison.Ordinal);

        var allocFail = ScalingBenchmarkRunner.Evaluate(spec, 100.0, 800.0, 0.0, 256.0);
        Assert.False(allocFail.Passed);
        Assert.Contains("allocation ratio", allocFail.FailureReason, StringComparison.Ordinal);

        var bothFail = ScalingBenchmarkRunner.Evaluate(spec, 100.0, 1_200.0, 100.0, 1_200.0);
        Assert.False(bothFail.Passed);
        Assert.Contains("work ratio", bothFail.FailureReason, StringComparison.Ordinal);
        Assert.Contains("allocation ratio", bothFail.FailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_and_RunAll_execute_linear_and_detect_quadratic_workloads()
    {
        var linear = new LinearComputeBenchmark(baseSize: 100_000);
        var quadratic = new QuadraticWorkBenchmark(baseSize: 256);

        var results = ScalingBenchmarkRunner.RunAll([linear, quadratic]);
        Assert.Equal(2, results.Count);

        Assert.True(results[0].Passed, results[0].FailureReason);
        Assert.Equal(1.0, results[0].AllocRatio);

        Assert.False(results[1].Passed);
        Assert.Contains("work ratio", results[1].FailureReason, StringComparison.Ordinal);

        var markdown = ScalingBenchmarkRunner.FormatMarkdownTable(results);
        Assert.Contains("linear-scan", markdown, StringComparison.Ordinal);
        Assert.Contains("PASS", markdown, StringComparison.Ordinal);
        Assert.Contains("FAIL", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_preserves_allocation_accounting_under_NoGCRegion_and_uses_median_of_3_for_transient_work_noise()
    {
        var linearAlloc = new LinearAllocBenchmark(baseSize: 32);
        var linearAllocResult = ScalingBenchmarkRunner.Run(linearAlloc);
        Assert.True(linearAllocResult.Passed, linearAllocResult.FailureReason);
        Assert.InRange(linearAllocResult.AllocRatio, 7.5, 8.5);

        var quadAlloc = new QuadraticAllocBenchmark(baseSize: 64);
        var quadAllocResult = ScalingBenchmarkRunner.Run(quadAlloc);
        Assert.False(quadAllocResult.Passed);
        Assert.Contains("allocation ratio", quadAllocResult.FailureReason, StringComparison.Ordinal);

        // Transient single-trial spike (+50% -> ~12.0x work on trial 1 only, solidly above the 10.0x ceiling
        // and comfortably below the 15.0x super-linear fast-fail cutoff; ~8x on trials 2 & 3)
        // must trigger 2-of-3 median confirmation and pass even under Coverlet instrumentation.
        var transient = new TransientSpikeBenchmark(baseSize: 80_000, spikeIterations: 5);
        var transientResult = ScalingBenchmarkRunner.Run(transient);
        Assert.True(transientResult.Passed, transientResult.FailureReason);
        Assert.InRange(transientResult.WorkRatio, 6.0, 10.0);
    }

    [Fact]
    public void ComputePureWorkNs_never_zeroes_thread_cpu_time_on_wall_clock_gc_pause()
    {
        // No GC pause -> pure thread CPU time unchanged.
        Assert.Equal(2_500_000.0, ScalingBenchmarkRunner.ComputePureWorkNs(2_500_000.0, 2_700_000.0, 0.0));

        // Same-thread Workstation GC without preemption -> removes GC pause exactly.
        Assert.Equal(2_500_000.0, ScalingBenchmarkRunner.ComputePureWorkNs(6_000_000.0, 6_000_000.0, 3_500_000.0));

        // VM-preempted / background GC pause where wall-clock gcPauseNs > thread cpuElapsedNs:
        // must NOT clamp to 0.0 (which would manufacture Infinityx); yields exact non-GC wall delta.
        Assert.Equal(2_500_000.0, ScalingBenchmarkRunner.ComputePureWorkNs(2_800_000.0, 6_000_000.0, 3_500_000.0));

        // Simultaneous GC + non-GC VM preemption -> bounded by thread CPU time.
        Assert.Equal(2_800_000.0, ScalingBenchmarkRunner.ComputePureWorkNs(2_800_000.0, 16_000_000.0, 3_500_000.0));

        // Extreme clock skew where gcPauseNs >= wallElapsedNs -> falls back to positive CPU time.
        Assert.Equal(2_500_000.0, ScalingBenchmarkRunner.ComputePureWorkNs(2_500_000.0, 2_000_000.0, 3_000_000.0));
    }

    [Fact]
    public void Null_guards_throw_ArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ScalingBenchmarkRunner.Run(null!));
        Assert.Throws<ArgumentNullException>(() => ScalingBenchmarkRunner.RunAll(null!));
        Assert.Throws<ArgumentNullException>(() => ScalingBenchmarkRunner.Evaluate(null!, 1, 1, 0, 0));
        Assert.Throws<ArgumentNullException>(() => ScalingBenchmarkRunner.FormatMarkdownTable(null!));
    }

    private sealed class LinearComputeBenchmark(int baseSize) : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new("linear-scan", baseSize, WarmupIterations: 6, MeasuredIterations: 9);

        public object? Prepare(int size) => null;

        public long Run(int size, object? state)
        {
            long acc = 0x5A5A;
            for (var i = 0; i < size; i++)
            {
                acc = (acc * 31L) ^ i;
            }

            return acc;
        }
    }

    private sealed class QuadraticWorkBenchmark(int baseSize) : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new("quadratic-work", baseSize, WarmupIterations: 1, MeasuredIterations: 3);

        public object? Prepare(int size) => null;

        public long Run(int size, object? state)
        {
            long acc = 0;
            for (var i = 0; i < size; i++)
            {
                for (var j = 0; j < size; j++)
                {
                    acc += (i ^ j);
                }
            }

            return acc;
        }
    }

    private sealed class LinearAllocBenchmark(int baseSize) : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            "linear-alloc",
            baseSize,
            WarmupIterations: 4,
            MeasuredIterations: 9,
            MaxWorkRatio: 10.5);

        public object? Prepare(int size) => null;

        public long Run(int size, object? state)
        {
            long acc = 0x1234;
            for (var c = 0; c < size; c++)
            {
                // Keep each chunk small (512 B) so 1x (16 KiB) and 8x (128 KiB) both stay on SOH
                // and inside per-core L2 cache even under 16-process parallel test execution.
                var data = new int[128];
                for (var pass = 0; pass < 4; pass++)
                {
                    for (var i = 0; i < data.Length; i++)
                    {
                        var v = ((c * 128) + i + pass) * 31;
                        data[i] = v;
                        acc = (acc * 17L) ^ v;
                    }
                }
            }

            return acc;
        }
    }

    private sealed class QuadraticAllocBenchmark(int baseSize) : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new("quadratic-alloc", baseSize, WarmupIterations: 1, MeasuredIterations: 3);

        public object? Prepare(int size) => null;

        public long Run(int size, object? state)
        {
            var data = new byte[size * size];
            data[0] = 1;
            data[^1] = 2;
            return data[0] + data[^1];
        }
    }

    private sealed class TransientSpikeBenchmark(int baseSize, int spikeIterations) : IScalingBenchmark
    {
        private int _scaledCalls;

        public ScalingBenchmarkSpec Spec { get; } = new(
            "transient-spike",
            baseSize,
            WarmupIterations: 2,
            MeasuredIterations: 5,
            MaxWorkRatio: 10.0);

        public object? Prepare(int size) => null;

        public long Run(int size, object? state)
        {
            var iterations = size;
            if (size == Spec.ScaledSize)
            {
                var call = Interlocked.Increment(ref _scaledCalls);
                // After 2 warmup calls, stall during trial 1 (calls 3..7) by +50% (~12.0x work),
                // then run normally on trials 2 & 3 (~8.0x work).
                if (call > Spec.WarmupIterations && call <= Spec.WarmupIterations + spikeIterations)
                {
                    iterations = (int)(size * 1.50);
                }
            }

            long acc = 0x5A5A;
            for (var i = 0; i < iterations; i++)
            {
                acc = (acc * 31L) ^ i;
            }

            return acc;
        }
    }
}
