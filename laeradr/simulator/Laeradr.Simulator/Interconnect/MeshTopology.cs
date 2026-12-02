namespace Laeradr.Simulator.Interconnect;

/// <summary>
/// Configurable 1x1..NxN (4x4 default = 16 tiles) 2D mesh topology.
/// </summary>
public readonly record struct MeshTopology
{
    public const int DefaultWidth = 4;
    public const int DefaultHeight = 4;

    public MeshTopology(int width = DefaultWidth, int height = DefaultHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (width * height > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Total tile count must fit in 16-bit tile IDs.");
        }

        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public int TileCount => Width * Height;

    public (int X, int Y) GetCoordinates(ushort tileId)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(tileId, TileCount);
        return (tileId % Width, tileId / Width);
    }

    public ushort GetTileId(int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, Width);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
        return (ushort)((y * Width) + x);
    }

    public int ManhattanDistance(ushort tileA, ushort tileB)
    {
        var (ax, ay) = GetCoordinates(tileA);
        var (bx, by) = GetCoordinates(tileB);
        return Math.Abs(ax - bx) + Math.Abs(ay - by);
    }

    public bool IsEdgeTile(ushort tileId)
    {
        var (x, y) = GetCoordinates(tileId);
        return x == 0 || y == 0 || x == Width - 1 || y == Height - 1;
    }

    public int GetNeighbors(ushort tileId, Span<ushort> destination)
    {
        var (x, y) = GetCoordinates(tileId);
        var count = 0;
        if (x > 0 && count < destination.Length)
        {
            destination[count++] = GetTileId(x - 1, y);
        }

        if (x + 1 < Width && count < destination.Length)
        {
            destination[count++] = GetTileId(x + 1, y);
        }

        if (y > 0 && count < destination.Length)
        {
            destination[count++] = GetTileId(x, y - 1);
        }

        if (y + 1 < Height && count < destination.Length)
        {
            destination[count++] = GetTileId(x, y + 1);
        }

        return count;
    }
}
