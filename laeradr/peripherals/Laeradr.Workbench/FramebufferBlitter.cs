using Laeradr.Peripherals.Display;

namespace Laeradr.Workbench;

internal readonly record struct FramebufferBlitRegion(
    int StartY,
    int EndY,
    int XByteOffset,
    int CopyLengthBytes);

/// <summary>
/// Validates framebuffer and dirty-rect bounds using 64-bit arithmetic before copying into unmanaged
/// <c>WriteableBitmap</c> memory.
/// </summary>
internal static class FramebufferBlitter
{
    public static bool TryComputeBlitRegion(
        int width,
        int height,
        int srcStride,
        int dstStride,
        long sourceByteLength,
        long destinationByteLength,
        bool hasDirtyRect,
        DirtyRect dirtyRect,
        out FramebufferBlitRegion region)
    {
        region = default;
        if (width <= 0 || height <= 0 || srcStride <= 0 || dstStride <= 0)
        {
            return false;
        }

        var rowBytes = (long)width * 4L;
        if (rowBytes > int.MaxValue || srcStride < rowBytes || dstStride < rowBytes)
        {
            return false;
        }

        var requiredSrcBytes = (long)height * srcStride;
        var requiredDstBytes = (long)height * dstStride;
        if (sourceByteLength < requiredSrcBytes || destinationByteLength < requiredDstBytes)
        {
            return false;
        }

        if (hasDirtyRect)
        {
            var dirtyRight = (ulong)dirtyRect.X + dirtyRect.Width;
            var dirtyBottom = (ulong)dirtyRect.Y + dirtyRect.Height;
            if (dirtyRect.Width > 0
                && dirtyRect.Height > 0
                && dirtyRight <= (ulong)width
                && dirtyBottom <= (ulong)height)
            {
                var xByteOffset = (long)dirtyRect.X * 4L;
                var copyLen = (long)dirtyRect.Width * 4L;
                if (xByteOffset >= 0
                    && copyLen > 0
                    && xByteOffset + copyLen <= srcStride
                    && xByteOffset + copyLen <= dstStride)
                {
                    region = new FramebufferBlitRegion(
                        (int)dirtyRect.Y,
                        (int)dirtyBottom,
                        (int)xByteOffset,
                        (int)copyLen);
                    return true;
                }
            }
        }

        region = new FramebufferBlitRegion(0, height, 0, (int)rowBytes);
        return true;
    }
}
