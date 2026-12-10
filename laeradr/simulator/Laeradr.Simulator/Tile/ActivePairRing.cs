using System.Runtime.CompilerServices;

namespace Laeradr.Simulator.Tile;

/// <summary>
/// Flat FIFO active-pair ring buffer with clean local overflow spilling when full.
/// Maximizes exposed breadth-first parallelism per SPEC-LAERADR-TILE-ARCH with zero steady-state allocations.
/// </summary>
internal sealed class ActivePairRing
{
    private readonly int[] _ringA;
    private readonly int[] _ringB;
    private readonly int _mask;
    private int _head;
    private int _tail;
    private int _ringCount;

    // Local SRAM overflow FIFO used only when the primary hardware ring is full.
    private int[] _overflowA;
    private int[] _overflowB;
    private int _overflowHead;
    private int _overflowTail;
    private int _overflowCount;

    public ActivePairRing(int capacity = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 4);
        var pow2 = 1;
        while (pow2 < capacity)
        {
            pow2 <<= 1;
        }

        _ringA = new int[pow2];
        _ringB = new int[pow2];
        _mask = pow2 - 1;

        _overflowA = [];
        _overflowB = [];
    }

    public int Count => _ringCount + _overflowCount;

    public int PrimaryCapacity => _ringA.Length;

    public int OverflowCount => _overflowCount;

    public int PeakCount { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Enqueue(int slotA, int slotB)
    {
        if (_overflowCount == 0 && _ringCount < _ringA.Length)
        {
            _ringA[_tail] = slotA;
            _ringB[_tail] = slotB;
            _tail = (_tail + 1) & _mask;
            _ringCount++;
        }
        else
        {
            EnqueueOverflow(slotA, slotB);
        }

        var total = _ringCount + _overflowCount;
        if (total > PeakCount)
        {
            PeakCount = total;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryDequeue(out int slotA, out int slotB)
    {
        if (_ringCount > 0)
        {
            slotA = _ringA[_head];
            slotB = _ringB[_head];
            _head = (_head + 1) & _mask;
            _ringCount--;

            if (_overflowCount > 0)
            {
                DrainOneFromOverflow();
            }

            return true;
        }

        if (_overflowCount > 0)
        {
            slotA = _overflowA[_overflowHead];
            slotB = _overflowB[_overflowHead];
            _overflowHead = (_overflowHead + 1) % _overflowA.Length;
            _overflowCount--;
            return true;
        }

        slotA = -1;
        slotB = -1;
        return false;
    }

    public void Clear(bool resetPeak = false)
    {
        _head = 0;
        _tail = 0;
        _ringCount = 0;
        _overflowHead = 0;
        _overflowTail = 0;
        _overflowCount = 0;
        if (resetPeak)
        {
            PeakCount = 0;
        }
    }

    private void EnqueueOverflow(int slotA, int slotB)
    {
        if (_overflowA.Length == 0)
        {
            var initial = Math.Max(64, _ringA.Length / 4);
            _overflowA = new int[initial];
            _overflowB = new int[initial];
        }
        else if (_overflowCount == _overflowA.Length)
        {
            var newCap = _overflowA.Length * 2;
            var newA = new int[newCap];
            var newB = new int[newCap];
            for (var i = 0; i < _overflowCount; i++)
            {
                var idx = (_overflowHead + i) % _overflowA.Length;
                newA[i] = _overflowA[idx];
                newB[i] = _overflowB[idx];
            }

            _overflowA = newA;
            _overflowB = newB;
            _overflowHead = 0;
            _overflowTail = _overflowCount;
        }

        _overflowA[_overflowTail] = slotA;
        _overflowB[_overflowTail] = slotB;
        _overflowTail = (_overflowTail + 1) % _overflowA.Length;
        _overflowCount++;
    }

    private void DrainOneFromOverflow()
    {
        var a = _overflowA[_overflowHead];
        var b = _overflowB[_overflowHead];
        _overflowHead = (_overflowHead + 1) % _overflowA.Length;
        _overflowCount--;

        _ringA[_tail] = a;
        _ringB[_tail] = b;
        _tail = (_tail + 1) & _mask;
        _ringCount++;
    }
}
