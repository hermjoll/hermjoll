using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Hermjoll.Benchmarks.Harness;

/// <summary>
/// Executes separate-tree 1x -> 8x scaling benchmarks and enforces O(n log n) scaling ceilings.
/// </summary>
public static partial class ScalingBenchmarkRunner
{
    private const int ClockThreadCpuTimeId = 3;
    private static readonly double NanosecondsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long TvSec;
        public long TvNsec;
    }

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int ClockGetTime(int clockId, out Timespec tp);

    private static long GetWorkTimestampNs()
    {
        if (OperatingSystem.IsLinux() && ClockGetTime(ClockThreadCpuTimeId, out var ts) == 0)
        {
            return (ts.TvSec * 1_000_000_000L) + ts.TvNsec;
        }

        return (long)(Stopwatch.GetTimestamp() * NanosecondsPerTick);
    }

    public static ScalingBenchmarkResult Run(IScalingBenchmark benchmark)
    {
        ArgumentNullException.ThrowIfNull(benchmark);
        var spec = benchmark.Spec;
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();

        var state1x = benchmark.Prepare(spec.BaseSize);
        var state8x = benchmark.Prepare(spec.ScaledSize);
        long sink = 0;

        long observedAlloc1x = 0;
        long observedAlloc8x = 0;
        for (var i = 0; i < spec.WarmupIterations; i++)
        {
            var a1Before = GC.GetAllocatedBytesForCurrentThread();
            sink ^= benchmark.Run(spec.BaseSize, state1x);
            observedAlloc1x = Math.Max(observedAlloc1x, GC.GetAllocatedBytesForCurrentThread() - a1Before);

            var a8Before = GC.GetAllocatedBytesForCurrentThread();
            sink ^= benchmark.Run(spec.ScaledSize, state8x);
            observedAlloc8x = Math.Max(observedAlloc8x, GC.GetAllocatedBytesForCurrentThread() - a8Before);
        }

        var noGcPairBudget = ComputeNoGcPairBudget(observedAlloc1x, observedAlloc8x);
        var trial1 = RunSingleTrial(benchmark, spec, state1x, state8x, noGcPairBudget, ref sink);

        // If trial 1 passes, or fails allocation ratio, or is clearly super-linear (> 1.5x ceiling),
        // return immediately. Only on borderline work-only failures (typical of transient shared-VM
        // CPU/cache noise on CI runners), execute 2 confirmation trials and return the median trial
        // by WorkRatio (2-of-3 must pass, preserving strict regression detection).
        if (trial1.Passed || !(trial1.AllocRatio <= spec.MaxAllocationRatio) || trial1.WorkRatio > spec.MaxWorkRatio * 1.5)
        {
            return trial1;
        }

        var trial2 = RunSingleTrial(benchmark, spec, state1x, state8x, noGcPairBudget, ref sink);
        var trial3 = RunSingleTrial(benchmark, spec, state1x, state8x, noGcPairBudget, ref sink);

        ScalingBenchmarkResult[] trials = [trial1, trial2, trial3];
        Array.Sort(trials, static (a, b) => a.WorkRatio.CompareTo(b.WorkRatio));
        return trials[1];
    }

    private const long MaxNoGcPairBudgetBytes = 32L * 1024L * 1024L;
    private const long MinNoGcPairBudgetBytes = 2L * 1024L * 1024L;

    private static long ComputeNoGcPairBudget(long observedAlloc1x, long observedAlloc8x)
    {
        var totalPairAlloc = Math.Max(0L, observedAlloc1x) + Math.Max(0L, observedAlloc8x);
        if (totalPairAlloc <= 0L)
        {
            return 0L;
        }

        // Request enough headroom for one (1x, 8x) pair plus runtime bookkeeping without
        // exceeding 32 MiB so TryStartNoGCRegion succeeds cleanly on CI VMs.
        var desired = totalPairAlloc + Math.Max(1_048_576L, totalPairAlloc / 2L);
        if (desired > MaxNoGcPairBudgetBytes)
        {
            return 0L;
        }

        return Math.Max(MinNoGcPairBudgetBytes, desired);
    }

    private static ScalingBenchmarkResult RunSingleTrial(
        IScalingBenchmark benchmark,
        ScalingBenchmarkSpec spec,
        object? state1x,
        object? state8x,
        long noGcPairBudget,
        ref long sink)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var work1xSamples = new double[spec.MeasuredIterations];
        var alloc1xSamples = new double[spec.MeasuredIterations];
        var work8xSamples = new double[spec.MeasuredIterations];
        var alloc8xSamples = new double[spec.MeasuredIterations];

        // Interleave 1x and 8x measurements in alternating order so transient OS/CPU/JIT
        // drift affects both problem sizes symmetrically, and suppress asymmetric mid-call
        // Gen0/Gen1 collections across each (1x, 8x) pair via TryStartNoGCRegion when eligible.
        for (var i = 0; i < spec.MeasuredIterations; i++)
        {
            var inNoGc = false;
            if (noGcPairBudget > 0L)
            {
                try
                {
                    inNoGc = GC.TryStartNoGCRegion(noGcPairBudget, disallowFullBlockingGC: false);
                }
                catch (InvalidOperationException)
                {
                    inNoGc = false;
                }
                catch (ArgumentOutOfRangeException)
                {
                    inNoGc = false;
                }
            }

            try
            {
                if ((i & 1) == 0)
                {
                    (work1xSamples[i], alloc1xSamples[i], var s1) = MeasureOnce(benchmark, spec.BaseSize, state1x);
                    (work8xSamples[i], alloc8xSamples[i], var s8) = MeasureOnce(benchmark, spec.ScaledSize, state8x);
                    sink ^= s1 ^ s8;
                }
                else
                {
                    (work8xSamples[i], alloc8xSamples[i], var s8) = MeasureOnce(benchmark, spec.ScaledSize, state8x);
                    (work1xSamples[i], alloc1xSamples[i], var s1) = MeasureOnce(benchmark, spec.BaseSize, state1x);
                    sink ^= s1 ^ s8;
                }
            }
            finally
            {
                if (inNoGc)
                {
                    try
                    {
                        GC.EndNoGCRegion();
                    }
                    catch (InvalidOperationException)
                    {
                        // Runtime exited NoGCRegion automatically if allocations exceeded budget.
                    }
                }
            }
        }

        return Evaluate(
            spec,
            ComputeLowerQuartile(work1xSamples),
            ComputeLowerQuartile(work8xSamples),
            ComputeMedian(alloc1xSamples),
            ComputeMedian(alloc8xSamples),
            sink);
    }

    public static IReadOnlyList<ScalingBenchmarkResult> RunAll(IEnumerable<IScalingBenchmark> benchmarks)
    {
        ArgumentNullException.ThrowIfNull(benchmarks);
        var results = new List<ScalingBenchmarkResult>();
        foreach (var benchmark in benchmarks)
        {
            results.Add(Run(benchmark));
        }

        return results;
    }

    public static ScalingBenchmarkResult Evaluate(
        ScalingBenchmarkSpec spec,
        double medianWork1xNs,
        double medianWork8xNs,
        double medianAlloc1xBytes,
        double medianAlloc8xBytes,
        long checksumSink = 0)
    {
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();

        var workRatio = ComputeRatio(medianWork1xNs, medianWork8xNs);
        var allocRatio = ComputeRatio(medianAlloc1xBytes, medianAlloc8xBytes);

        var failures = new List<string>(2);
        if (!(workRatio <= spec.MaxWorkRatio))
        {
            failures.Add(string.Format(
                CultureInfo.InvariantCulture,
                "work ratio {0:F2}x exceeded ceiling {1:F2}x",
                workRatio,
                spec.MaxWorkRatio));
        }

        if (!(allocRatio <= spec.MaxAllocationRatio))
        {
            failures.Add(string.Format(
                CultureInfo.InvariantCulture,
                "allocation ratio {0:F2}x exceeded ceiling {1:F2}x",
                allocRatio,
                spec.MaxAllocationRatio));
        }

        var passed = failures.Count == 0;
        var failureReason = passed ? null : string.Join("; ", failures);

        return new ScalingBenchmarkResult(
            spec.Name,
            spec.BaseSize,
            spec.ScaledSize,
            medianWork1xNs,
            medianWork8xNs,
            workRatio,
            medianAlloc1xBytes,
            medianAlloc8xBytes,
            allocRatio,
            spec.MaxWorkRatio,
            spec.MaxAllocationRatio,
            passed,
            failureReason,
            checksumSink);
    }

    public static double ComputeMedian(ReadOnlySpan<double> samples)
    {
        if (samples.IsEmpty)
        {
            throw new ArgumentException("At least one sample is required.", nameof(samples));
        }

        var copy = samples.ToArray();
        Array.Sort(copy);
        var mid = copy.Length / 2;
        return (copy.Length & 1) == 1
            ? copy[mid]
            : (copy[mid - 1] + copy[mid]) * 0.5;
    }

    public static double ComputeLowerQuartile(ReadOnlySpan<double> samples)
    {
        if (samples.IsEmpty)
        {
            throw new ArgumentException("At least one sample is required.", nameof(samples));
        }

        var copy = samples.ToArray();
        Array.Sort(copy);
        return copy[copy.Length / 4];
    }

    public static double ComputeRatio(double baseline, double scaled)
    {
        if (!double.IsFinite(baseline) || baseline < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(baseline), baseline, "Baseline measurement must be finite and non-negative.");
        }

        if (!double.IsFinite(scaled) || scaled < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(scaled), scaled, "Scaled measurement must be finite and non-negative.");
        }

        if (baseline == 0.0)
        {
            return scaled == 0.0 ? 1.0 : double.PositiveInfinity;
        }

        return scaled / baseline;
    }

    public static string FormatMarkdownTable(IReadOnlyList<ScalingBenchmarkResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        var sb = new StringBuilder();
        sb.AppendLine("| Benchmark | 1x -> 8x Size | Work 1x (us) | Work 8x (us) | Work Ratio | Alloc 1x (B) | Alloc 8x (B) | Alloc Ratio | Status |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---|");

        foreach (var r in results)
        {
            var status = r.Passed ? "PASS" : $"FAIL ({r.FailureReason})";
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "| {0} | {1} -> {2} | {3:F1} | {4:F1} | {5:F2}x (<= {6:F1}x) | {7:F0} | {8:F0} | {9:F2}x (<= {10:F1}x) | {11} |",
                r.Name,
                r.BaseSize,
                r.ScaledSize,
                r.MedianWork1xNs / 1_000.0,
                r.MedianWork8xNs / 1_000.0,
                r.WorkRatio,
                r.MaxWorkRatio,
                r.MedianAlloc1xBytes,
                r.MedianAlloc8xBytes,
                r.AllocRatio,
                r.MaxAllocationRatio,
                status);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static double ComputePureWorkNs(double cpuElapsedNs, double wallElapsedNs, double gcPauseNs)
    {
        var cpu = Math.Max(0.0, cpuElapsedNs);
        var pause = Math.Max(0.0, gcPauseNs);
        if (pause <= 0.0)
        {
            return cpu;
        }

        // GC.GetTotalPauseDuration() is wall-clock time while CLOCK_THREAD_CPUTIME_ID is per-thread
        // CPU time. Subtract pause strictly from the matching wall-clock delta so VM preemption or
        // background GC pauses can never over-subtract thread CPU time down to 0.0 (Infinityx).
        var wallNonGc = wallElapsedNs - pause;
        return wallNonGc > 0.0 ? Math.Min(cpu, wallNonGc) : cpu;
    }

    private static (double WorkNs, double AllocBytes, long Sink) MeasureOnce(
        IScalingBenchmark benchmark,
        int size,
        object? state)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var gcPauseBefore = GC.GetTotalPauseDuration();
        var wallStart = Stopwatch.GetTimestamp();
        var startNs = GetWorkTimestampNs();
        var sink = benchmark.Run(size, state);
        var elapsedNs = GetWorkTimestampNs() - startNs;
        var wallElapsedNs = (Stopwatch.GetTimestamp() - wallStart) * NanosecondsPerTick;
        var gcPauseNs = (GC.GetTotalPauseDuration() - gcPauseBefore).TotalNanoseconds;
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();

        var pureWorkNs = ComputePureWorkNs(elapsedNs, wallElapsedNs, gcPauseNs);
        return (pureWorkNs, Math.Max(0L, allocAfter - allocBefore), sink);
    }
}
