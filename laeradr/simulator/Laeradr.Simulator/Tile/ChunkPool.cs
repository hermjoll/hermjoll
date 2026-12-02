namespace Laeradr.Simulator.Tile;

/// <summary>
/// Contiguous 64-byte leaf chunk pool for Laeradr CHUNK nodes with an O(1) flat free-handle stack.
/// </summary>
internal sealed class ChunkPool
{
    public const int ChunkSizeBytes = 64;

    private byte[] _storage;
    private int[] _freeStack;
    private int _freeTop;
    private int _nextHandle;
    private int _capacity;

    public ChunkPool(int initialCapacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(initialCapacity, 1);
        _capacity = initialCapacity;
        _storage = new byte[_capacity * ChunkSizeBytes];
        _freeStack = new int[_capacity];
        _freeTop = 0;
        _nextHandle = 0;
    }

    public int LiveCount => _nextHandle - _freeTop;

    public int Allocate(ReadOnlySpan<byte> initialData)
    {
        var handle = AllocateEmpty();
        var dest = GetSpan(handle);
        if (!initialData.IsEmpty)
        {
            var copyLen = Math.Min(initialData.Length, ChunkSizeBytes);
            initialData[..copyLen].CopyTo(dest);
            if (copyLen < ChunkSizeBytes)
            {
                dest[copyLen..].Clear();
            }
        }
        else
        {
            dest.Clear();
        }

        return handle;
    }

    public int AllocateEmpty()
    {
        if (_freeTop > 0)
        {
            return _freeStack[--_freeTop];
        }

        if (_nextHandle >= _capacity)
        {
            Grow();
        }

        return _nextHandle++;
    }

    public int Clone(int sourceHandle)
    {
        var copyHandle = AllocateEmpty();
        GetReadOnlySpan(sourceHandle).CopyTo(GetSpan(copyHandle));
        return copyHandle;
    }

    public void Free(int handle)
    {
        if (handle < 0 || handle >= _nextHandle)
        {
            return;
        }

        if (_freeTop == _freeStack.Length)
        {
            Array.Resize(ref _freeStack, _freeStack.Length * 2);
        }

        _freeStack[_freeTop++] = handle;
    }

    public Span<byte> GetSpan(int handle) =>
        _storage.AsSpan(handle * ChunkSizeBytes, ChunkSizeBytes);

    public ReadOnlySpan<byte> GetReadOnlySpan(int handle) =>
        _storage.AsSpan(handle * ChunkSizeBytes, ChunkSizeBytes);

    public void Reset()
    {
        _freeTop = 0;
        _nextHandle = 0;
    }

    private void Grow()
    {
        var newCapacity = _capacity * 2;
        Array.Resize(ref _storage, newCapacity * ChunkSizeBytes);
        Array.Resize(ref _freeStack, newCapacity);
        _capacity = newCapacity;
    }
}
