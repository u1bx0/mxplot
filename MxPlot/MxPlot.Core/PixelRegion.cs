using MxPlot.Core.IO;

namespace MxPlot.Core
{
    /// <summary>
    /// A rectangle inside one frame, in array-index coordinates: the same convention as
    /// <c>GetArray(...)[y * XCount + x]</c> and the <c>[ix, iy]</c> accessors (row <c>Y</c> is a row of the frame
    /// array, i.e. left-bottom origin with Y increasing upward in data space).
    /// </summary>
    /// <param name="X">Index of the left column.</param>
    /// <param name="Y">Index of the first row.</param>
    /// <param name="Width">Number of columns (at least 1).</param>
    /// <param name="Height">Number of rows (at least 1).</param>
    public readonly record struct PixelRegion(int X, int Y, int Width, int Height)
    {
        /// <summary>Number of elements the region holds (<c>Width * Height</c>).</summary>
        public int Count => Width * Height;

        /// <summary>
        /// Throws unless the region lies inside a <paramref name="frameWidth"/> x <paramref name="frameHeight"/> frame
        /// and <paramref name="dstLength"/> can hold <see cref="Count"/> elements.
        /// </summary>
        internal void Validate(int frameWidth, int frameHeight, int dstLength)
        {
            if (X < 0 || Y < 0 || Width < 1 || Height < 1
                || (long)X + Width > frameWidth || (long)Y + Height > frameHeight)
                throw new ArgumentOutOfRangeException("region",
                    $"Region (X={X}, Y={Y}, Width={Width}, Height={Height}) is outside the {frameWidth} x {frameHeight} frame.");
            if (dstLength < (long)Width * Height)
                throw new ArgumentException($"Destination holds {dstLength} elements; the region needs {(long)Width * Height}.", "dst");
        }
    }

    /// <summary>
    /// Copies a <see cref="PixelRegion"/> out of a frame list without asking the list for the whole frame
    /// when the list can serve the region itself (<see cref="VirtualFrames{T}"/>, <see cref="RoutedFrames{T}"/>).
    /// Any other <see cref="IList{T}"/> of arrays is a plain in-memory list.
    /// </summary>
    internal static unsafe class FrameRegionReader
    {
        /// <summary>
        /// True when <paramref name="frames"/> is a frame list whose <see cref="Copy{T}"/> avoids
        /// materializing whole frames (an in-memory list gains nothing from the region path).
        /// </summary>
        public static bool IsRegionAware<T>(IList<T[]> frames) where T : unmanaged
            => frames is VirtualFrames<T> || (frames is RoutedFrames<T> routed && routed.IsRegionAware);

        /// <summary>
        /// True when the cache behind <paramref name="frames"/> can hold <paramref name="count"/> frames at once,
        /// so that reading them whole leaves them resident for the next access. A list without a cache is
        /// reported as holding everything, because nothing is gained by bypassing it.
        /// </summary>
        public static bool CacheHoldsAll<T>(IList<T[]> frames, int count) where T : unmanaged
        {
            while (frames is RoutedFrames<T> routed) frames = routed.InnerFrames;
            return frames is not ICacheableFrameList cacheable || cacheable.CacheCapacity >= count;
        }

        /// <summary>
        /// Copies <paramref name="region"/> of frame <paramref name="index"/> into <paramref name="dst"/>
        /// (row-major, no padding). Safe to call from several threads at once.
        /// </summary>
        public static void Copy<T>(IList<T[]> frames, int index, int frameWidth, int frameHeight,
            PixelRegion region, Span<T> dst) where T : unmanaged
        {
            switch (frames)
            {
                case VirtualFrames<T> vf:
                    vf.CopyRegion(index, frameWidth, frameHeight, region, dst);
                    break;
                case RoutedFrames<T> routed:
                    routed.CopyRegion(index, frameWidth, frameHeight, region, dst);
                    break;
                default:
                    CopyFromArray(frames[index], frameWidth, frameHeight, region, dst);
                    break;
            }
        }

        /// <summary>Copies <paramref name="region"/> out of a frame that is already an array.</summary>
        public static void CopyFromArray<T>(T[] frame, int frameWidth, int frameHeight,
            PixelRegion region, Span<T> dst) where T : unmanaged
        {
            region.Validate(frameWidth, frameHeight, dst.Length);
            if (region.Width == 1)
            {
                // A column: every element sits one row (frameWidth elements) apart.
                int height = region.Height;
                int stride = frameWidth;
                int main = height - height % 4;
                fixed (T* src0 = frame)
                fixed (T* d = dst)
                {
                    T* s = src0 + (long)region.Y * stride + region.X;
                    int i = 0;
                    for (; i < main; i += 4)
                    {
                        d[i] = *s;
                        d[i + 1] = *(s + stride);
                        d[i + 2] = *(s + 2 * stride);
                        d[i + 3] = *(s + 3 * stride);
                        s += 4L * stride;
                    }
                    for (; i < height; i++)
                    {
                        d[i] = *s;
                        s += stride;
                    }
                }
                return;
            }

            for (int r = 0; r < region.Height; r++)
                frame.AsSpan((region.Y + r) * frameWidth + region.X, region.Width)
                     .CopyTo(dst.Slice(r * region.Width, region.Width));
        }
    }
}
