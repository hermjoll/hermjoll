using Hermjoll.Benchmarks.Harness;

namespace Hermjoll.Benchmarks.Runner;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new ArenaScanBenchmark(),
            new MergeSortBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        var allPassed = results.All(static r => r.Passed);
        if (!allPassed)
        {
            Console.Error.WriteLine("One or more 1x -> 8x scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private sealed class ArenaScanBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "harness-arena-scan-O(n)",
            BaseSize: 65_536,
            WarmupIterations: 8,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var slots = new ulong[size];
            for (var i = 0; i < size; i++)
            {
                slots[i] = ((ulong)i * 0x9E37_79B9_7F4A_7C15UL) ^ 0xA5A5_5A5A_1234_5678UL;
            }

            return slots;
        }

        public long Run(int size, object? state)
        {
            var slots = (ulong[])state!;
            ulong acc = 0;
            for (var i = 0; i < size; i++)
            {
                acc = (acc * 131UL) ^ slots[i];
            }

            return (long)acc;
        }
    }

    private sealed class MergeSortBenchmark : IScalingBenchmark
    {
        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "harness-merge-sort-O(n log n)",
            BaseSize: 16_384,
            WarmupIterations: 8,
            MeasuredIterations: 11,
            MaxWorkRatio: ScalingBenchmarkSpec.ExtraneousMaxRatio);

        public object Prepare(int size)
        {
            var source = new int[size];
            uint x = 0x1234_5678U;
            for (var i = 0; i < size; i++)
            {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                source[i] = (int)x;
            }

            return (source, new int[size], new int[size]);
        }

        public long Run(int size, object? state)
        {
            var (source, work, scratch) = ((int[], int[], int[]))state!;
            Array.Copy(source, work, size);
            Sort(work, scratch, 0, size);
            return work[0] ^ work[size / 2] ^ work[size - 1];
        }

        private static void Sort(int[] data, int[] scratch, int left, int right)
        {
            if (right - left <= 1)
            {
                return;
            }

            var mid = left + ((right - left) / 2);
            Sort(data, scratch, left, mid);
            Sort(data, scratch, mid, right);

            var i = left;
            var j = mid;
            var k = left;
            while (i < mid && j < right)
            {
                scratch[k++] = data[i] <= data[j] ? data[i++] : data[j++];
            }

            while (i < mid)
            {
                scratch[k++] = data[i++];
            }

            while (j < right)
            {
                scratch[k++] = data[j++];
            }

            Array.Copy(scratch, left, data, left, right - left);
        }
    }
}
