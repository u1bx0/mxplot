using MxPlot.Core.IO;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MxPlot.Core.Processing
{
    /// <summary>
    /// An XZ or YZ section that is read from its volume in passes, coarse to fine along the depth axis.
    /// </summary>
    /// <remarks>
    /// Each pass reads only the frames no earlier pass has read, so all passes together read every frame once.
    /// <see cref="Result"/> has its final size from the start. After a pass is committed, the rows of the frames read
    /// so far hold their exact values, and every other row holds a copy of the nearest of those rows; nothing is interpolated.
    /// <para>
    /// A block of adjacent sections can be read together and kept (see <see cref="ProgressiveSliceOperation"/>);
    /// <see cref="TryMoveTo"/> then switches to another one of them without reading anything again.
    /// </para>
    /// <para>
    /// <see cref="ReadPass"/> is called from one thread at a time, and <see cref="CommitPass"/> and <see cref="TryMoveTo"/>
    /// from the thread that owns <see cref="Result"/> (normally the UI thread). The two may overlap: reading never touches
    /// <see cref="Result"/>.
    /// </para>
    /// </remarks>
    public interface IProgressiveSlice
    {
        /// <summary>
        /// The section. Its content changes only inside <see cref="CommitPass"/>, and the instance only inside <see cref="TryMoveTo"/>.
        /// </summary>
        IMatrixData Result { get; }

        /// <summary>
        /// Makes <see cref="Result"/> the section at <paramref name="index"/>, or returns <see langword="false"/> and
        /// changes nothing when that one is outside the block. For another index than the current one, <see cref="Result"/>
        /// becomes a new instance, which the next <see cref="CommitPass"/> fills with what has been read so far.
        /// </summary>
        bool TryMoveTo(int index);

        /// <summary>
        /// Spacing of the frames read so far: every <c>ReadStep</c>-th frame has been read. 1 when all of them have,
        /// 0 before the first pass is complete.
        /// </summary>
        int ReadStep { get; }

        /// <summary>
        /// Number of frames read so far, including those of a pass that is still running. For showing progress;
        /// safe to call from any thread.
        /// </summary>
        int FramesRead { get; }

        /// <summary>
        /// True when the frame list holds every frame of the section's volume in memory, so that reading it does not
        /// touch the source. Always true for data that has no frame cache.
        /// </summary>
        bool FramesCached { get; }

        /// <summary>
        /// Reads the next pass. Returns <see langword="false"/> when <paramref name="cancellationToken"/> stopped it, in
        /// which case <see cref="ReadStep"/> is unchanged and the pass can be read again, or when no pass is left.
        /// </summary>
        bool ReadPass(CancellationToken cancellationToken = default);

        /// <summary>
        /// Writes what has been read so far into <see cref="Result"/>, in place, and invalidates its value range.
        /// Returns the <see cref="ReadStep"/> it wrote.
        /// </summary>
        int CommitPass();
    }

    /// <summary>
    /// Creates an <see cref="IProgressiveSlice"/> for the XZ (<see cref="ViewFrom.Y"/>) or YZ (<see cref="ViewFrom.X"/>)
    /// section at <paramref name="Index"/>. Nothing is read until <see cref="IProgressiveSlice.ReadPass"/>.
    /// Meant for file-backed data, where a complete section has to read many frames. Unless <paramref name="KeepFrames"/>
    /// is set, the frames are read through <see cref="MatrixData{T}.CopyRegion(int, PixelRegion, Span{T})"/>'s path, not kept.
    /// Once complete, the result equals that of <see cref="SliceOperation"/>.
    /// </summary>
    /// <param name="Axis">The axis along which to slice: X or Y.</param>
    /// <param name="Index">The zero-based index of the slice.</param>
    /// <param name="AxisName">Optional: name of the depth axis.</param>
    /// <param name="BaseIndices">Optional position on the other axes; the active position when omitted.</param>
    /// <param name="BlockSize">
    /// Number of adjacent sections to read together, around <paramref name="Index"/>. A few dozen columns of a memory-mapped
    /// frame cost the disk no more than one, because the file is read in pages that span whole rows anyway. The block is kept
    /// in memory for the lifetime of the result: <c>BlockSize</c> times the size of one section.
    /// </param>
    /// <param name="KeepFrames">
    /// Reads whole frames through the frame list, which leaves them in its cache. For a volume that fits the cache: the
    /// section still appears coarse to fine, and later sections are served from memory.
    /// </param>
    public record ProgressiveSliceOperation(ViewFrom Axis, int Index, string AxisName = "", int[]? BaseIndices = null, int BlockSize = 1,
        bool KeepFrames = false)
        : IVolumeOperation<IProgressiveSlice>
    {
        /// <inheritdoc/>
        public IProgressiveSlice Execute<T>(VolumeAccessor<T> accessor) where T : unmanaged
            => new ProgressiveSlice<T>(accessor, Axis, Index, BlockSize, KeepFrames);
    }

    internal sealed class ProgressiveSlice<T> : IProgressiveSlice where T : unmanaged
    {
        // Spacing of each pass, coarse to fine. Each must be a multiple of the next one, so that the frames of
        // a pass stay part of all later ones.
        private static readonly int[] s_steps = [16, 4, 1];

        // A coarse pass with fewer rows than this says too little about the section to be worth showing.
        private const int MinRowsInPass = 4;

        // The workers spend their time waiting for the disk. They must not occupy the whole thread pool: a Parallel.For
        // on the UI thread (bitmap rendering) waits for the workers it queued, and would stand still until a pass ends.
        private static readonly int s_maxReaders = Math.Max(1, Environment.ProcessorCount / 2);

        private readonly IList<T[]> _frames;
        private readonly int _frameWidth;
        private readonly int _frameHeight;
        private readonly int _depth;
        private readonly int _rowLength;
        private readonly bool _alongX;
        private readonly PixelRegion _region;
        private readonly int _blockStart;
        private readonly int _blockSize;
        private readonly Scale2D _scale;
        private readonly Axis _depthAxis;

        // What was read of each frame: its row of every section in the block, one after the other. Null until read, and never
        // written again after that. Separate from the result because a pass may be read while the result is drawn.
        private readonly T[]?[] _rows;
        private readonly bool _keepFrames;
        private MatrixData<T>? _result; // allocated when first asked for
        private int _index;
        private volatile int _readStep;
        private int _framesRead;

        internal ProgressiveSlice(VolumeAccessor<T> volume, ViewFrom axis, int index, int blockSize, bool keepFrames)
        {
            if (axis is not (ViewFrom.X or ViewFrom.Y))
                throw new ArgumentException("Only sections along X or Y are read in passes.", nameof(axis));
            int limit = axis == ViewFrom.X ? volume._width : volume._height;
            if ((uint)index >= (uint)limit)
                throw new ArgumentOutOfRangeException(nameof(index), index, $"Index must be between 0 and {limit - 1}");
            ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 1);

            _frames = volume._frames;
            _frameWidth = volume._width;
            _frameHeight = volume._height;
            _depth = volume._depth;

            _scale = volume._scale;
            _depthAxis = volume._axis;
            _alongX = axis == ViewFrom.X;
            _rowLength = _alongX ? _frameHeight : _frameWidth;
            _blockSize = Math.Min(blockSize, limit);
            _blockStart = Math.Clamp(index - _blockSize / 2, 0, limit - _blockSize);
            _region = _alongX
                ? new PixelRegion(_blockStart, 0, _blockSize, _frameHeight)
                : new PixelRegion(0, _blockStart, _frameWidth, _blockSize);

            _rows = new T[_depth][];
            _index = index;
            _keepFrames = keepFrames;
        }

        private MatrixData<T> CreateResult()
        {
            var result = new MatrixData<T>(_rowLength, _depth, new T[_rowLength * _depth]);
            if (_alongX)
                result.SetXYScale(_scale.YMin, _scale.YMax, _depthAxis.Min, _depthAxis.Max);
            else
                result.SetXYScale(_scale.XMin, _scale.XMax, _depthAxis.Min, _depthAxis.Max);
            result.XUnit = _alongX ? _scale.YUnit : _scale.XUnit;
            result.YUnit = _depthAxis.Unit;
            return result;
        }

        public IMatrixData Result => _result ??= CreateResult();

        public bool TryMoveTo(int index)
        {
            if (index < _blockStart || index >= _blockStart + _blockSize) return false;
            if (index != _index)
            {
                _index = index;
                _result = null;
            }
            return true;
        }

        public int ReadStep => _readStep;

        public int FramesRead => Volatile.Read(ref _framesRead);

        public bool FramesCached
        {
            get
            {
                for (int z = 0; z < _depth; z++)
                {
                    var list = _frames;
                    int index = z;
                    while (list is RoutedFrames<T> routed)
                    {
                        index = routed.GetMappedIndex(index);
                        list = routed.InnerFrames;
                    }
                    if (list is VirtualFrames<T> virtualFrames && !virtualFrames.IsCached(index)) return false;
                }
                return true;
            }
        }

        public bool ReadPass(CancellationToken cancellationToken = default)
        {
            int previous = _readStep;
            int step = NextStep(previous);
            if (step == 0 || cancellationToken.IsCancellationRequested) return false;

            var targets = new List<int>((_depth + step - 1) / step);
            for (int z = 0; z < _depth; z += step)
            {
                // A pass that was cancelled has read some of its frames already.
                if (_rows[z] == null) targets.Add(z);
            }

            try
            {
                var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = s_maxReaders };
                Parallel.For(0, targets.Count, options, i =>
                {
                    int z = targets[i];
                    _rows[z] = ReadRows(z);
                    Interlocked.Increment(ref _framesRead);
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            _readStep = step;
            return true;
        }

        private T[] ReadRows(int z)
        {
            var rows = new T[_region.Count];
            if (_keepFrames)
            {
                var frame = _frames[z];
                if (!_alongX)
                    Array.Copy(frame, _blockStart * _frameWidth, rows, 0, rows.Length);
                else
                    for (int y = 0; y < _rowLength; y++)
                        for (int k = 0; k < _blockSize; k++) rows[k * _rowLength + y] = frame[y * _frameWidth + _blockStart + k];
                return rows;
            }
            if (!_alongX || _blockSize == 1)
            {
                FrameRegionReader.Copy(_frames, z, _frameWidth, _frameHeight, _region, rows);
                return rows;
            }

            // Columns arrive interleaved. Stored one after the other, a commit copies each in one piece.
            var interleaved = ArrayPool<T>.Shared.Rent(_region.Count);
            try
            {
                FrameRegionReader.Copy(_frames, z, _frameWidth, _frameHeight, _region, interleaved.AsSpan(0, _region.Count));
                for (int y = 0; y < _rowLength; y++)
                {
                    var source = interleaved.AsSpan(y * _blockSize, _blockSize);
                    for (int k = 0; k < source.Length; k++) rows[k * _rowLength + y] = source[k];
                }
            }
            finally
            {
                ArrayPool<T>.Shared.Return(interleaved);
            }
            return rows;
        }

        public int CommitPass()
        {
            // Read once: a finer pass may complete meanwhile. Only rows that belong to this step are used as a
            // source, and those are never written again.
            int step = _readStep;
            if (step == 0) return 0;

            var result = _result ??= CreateResult();
            var dst = result.GetArray(0);
            int offset = (_index - _blockStart) * _rowLength;
            for (int z = 0; z < _depth; z++)
            {
                int source = z / step * step;
                if (z - source > step / 2 && source + step < _depth) source += step;
                Array.Copy(_rows[source]!, offset, dst, z * _rowLength, _rowLength);
            }
            result.Invalidate(0);
            return step;
        }

        // The spacing of the pass after one with spacing `current` (0 = none yet), or 0 when nothing is left to read.
        private int NextStep(int current)
        {
            if (current == 1) return 0;
            foreach (int step in s_steps)
            {
                if (current != 0 && step >= current) continue;
                if (step == 1 || (_depth + step - 1) / step >= MinRowsInPass) return step;
            }
            return 1;
        }
    }
}
