using MxPlot.Core.Utils;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace MxPlot.Core.Processing
{

    /// <summary>
    /// Provides multi-dimensional operators for processing MatrixData instances, including transposition, slicing, reordering, and mapping.
    /// </summary>
    public static class DimensionalOperator
    {

        /// <summary>
        /// Simple 2D transpose through all frames (swaps X/Y). Always a deep copy — there is no
        /// shallow/reference-sharing form of this operation.
        /// </summary>
        /// <param name="src"></param>
        /// <param name="progress">
        /// Optional progress reporter; reports a negative total once, then <c>0 .. total-1</c> as
        /// frames complete.
        /// </param>
        /// <param name="cancellationToken">Checked between frames (in-memory) or bands (Virtual).</param>
        /// <remarks>
        /// When <see cref="MatrixData{T}.IsVirtual"/>, output is streamed straight to a temporary
        /// MMF-backed vessel in RAM-sized bands (<see cref="VolumeAccessor{T}.ComputeBandSize"/> —
        /// shared with <see cref="VolumeAccessor{T}.Restack"/> rather than a second, independently
        /// tuned heuristic) instead of materializing every transposed frame in managed memory at
        /// once, keeping peak RAM roughly one band's worth regardless of total frame count.
        /// </remarks>
        public static MatrixData<T> Transpose<T>(this MatrixData<T> src,
            IProgress<int>? progress = null, CancellationToken cancellationToken = default) where T : unmanaged
        {
            int srcW = src.XCount;
            int srcH = src.YCount;
            int frameCount = src.FrameCount;
            int newW = srcH;
            int newH = srcW;

            var result = src.IsVirtual
                ? TransposeVirtual(src, srcW, srcH, newW, newH, frameCount, progress, cancellationToken)
                : TransposeInMemory(src, srcW, srcH, newW, newH, frameCount, progress, cancellationToken);

            // Dimensions (Channel/Z/Time/...) and Metadata are unaffected by an XY-only transpose;
            // copyScale: false because the scale is swapped, not a plain copy of src's.
            result.CopyPropertiesFrom(src, copyScale: false);
            // Swap physical scale and units: src.XMin -> result.YMin, src.YUnit -> result.XUnit.
            // After CopyPropertiesFrom, which copies the units as they are.
            result.SetXYScale(src.YMin, src.YMax, src.XMin, src.XMax);
            result.XUnit = src.YUnit;
            result.YUnit = src.XUnit;

            return result;
        }

        private static MatrixData<T> TransposeInMemory<T>(MatrixData<T> src, int srcW, int srcH, int newW, int newH,
            int frameCount, IProgress<int>? progress, CancellationToken cancellationToken) where T : unmanaged
        {
            var transposed = new T[frameCount][];
            var vminArray = Enumerable.Repeat<List<double>>(null!, frameCount).ToList();
            var vmaxArray = Enumerable.Repeat<List<double>>(null!, frameCount).ToList();

            progress?.Report(-frameCount);
            long workDone = 0;
            Parallel.For(0, frameCount, new ParallelOptions { CancellationToken = cancellationToken }, frameIndex =>
            {
                var srcArray = src.GetArray(frameIndex);
                transposed[frameIndex] = TransposeFrame(srcArray, srcW, srcH, newW);
                var (minArray, maxArray) = src.GetValueRangeList(frameIndex);
                vminArray[frameIndex] = minArray;
                vmaxArray[frameIndex] = maxArray;
                progress?.Report((int)(Interlocked.Increment(ref workDone) - 1));
            });

            return new MatrixData<T>(newW, newH, transposed.ToList(), vminArray, vmaxArray);
        }

        private static MatrixData<T> TransposeVirtual<T>(MatrixData<T> src, int srcW, int srcH, int newW, int newH,
            int frameCount, IProgress<int>? progress, CancellationToken cancellationToken) where T : unmanaged
        {
            var vessel = IO.Formats.MatrixDataSerializer.CreateTempVessel<T>(newW, newH, frameCount);
            try
            {
                int bandSize = VolumeAccessor<T>.ComputeBandSize(newW, newH, frameCount);
                progress?.Report(-frameCount);
                long workDone = 0;

                for (int bandStart = 0; bandStart < frameCount; bandStart += bandSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int bandCount = Math.Min(bandSize, frameCount - bandStart);
                    var band = new T[bandCount][];

                    Parallel.For(0, bandCount, new ParallelOptions { CancellationToken = cancellationToken }, i =>
                    {
                        band[i] = TransposeFrame(src.GetArray(bandStart + i), srcW, srcH, newW);
                    });

                    // Concurrent MMF writes aren't exercised elsewhere in this codebase (VolumeAccessor's
                    // Restack bands write out sequentially too) -- keep to that known-safe pattern.
                    for (int i = 0; i < bandCount; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        vessel.WriteDirectly(bandStart + i, band[i]);
                        band[i] = null!; // let the GC reclaim it as we go
                        progress?.Report((int)(Interlocked.Increment(ref workDone) - 1));
                    }
                }
                vessel.Flush();
            }
            catch
            {
                // Cancelled or failed mid-write -- don't leak the (possibly multi-GB) temp file.
                vessel.Dispose();
                throw;
            }
            return MatrixData<T>.CreateAsVirtualFrames(newW, newH, vessel);
        }

        /// <summary>Cache-blocked transpose of a single frame. src: (x,y) -&gt; y*srcW+x. dst: (y,x) -&gt; x*newW+y.</summary>
        private static T[] TransposeFrame<T>(T[] srcArray, int srcW, int srcH, int newW) where T : unmanaged
        {
            var dstArray = new T[srcW * srcH];
            const int BlockSize = 32;

            for (int xBase = 0; xBase < srcW; xBase += BlockSize)
            {
                for (int yBase = 0; yBase < srcH; yBase += BlockSize)
                {
                    int xMax = Math.Min(xBase + BlockSize, srcW);
                    int yMax = Math.Min(yBase + BlockSize, srcH);

                    for (int x = xBase; x < xMax; x++)
                    {
                        int dstBaseIndex = x * newW + yBase;   // dst advances horizontally (Y) contiguously
                        int srcBaseIndex = yBase * srcW + x;   // src advances vertically (Y) by adding Width

                        for (int y = yBase; y < yMax; y++)
                        {
                            dstArray[dstBaseIndex] = srcArray[srcBaseIndex];
                            dstBaseIndex++;
                            srcBaseIndex += srcW;
                        }
                    }
                }
            }
            return dstArray;
        }

        /// <summary>
        /// Selects a lower-dimensional subset (N-1) of the matrix by fixing the specified axis to a single index.
        /// The targeted axis is removed from the resulting dimensions.
        /// </summary>
        /// <remarks>
        /// The returned matrix will have <b>one fewer dimension than the original</b>.
        /// For example, selecting a specific Channel from XYCZT data returns XYZT data.
        /// <para>
        /// If <paramref name="deepCopy"/> is false, the returned matrix may share the underlying data buffer 
        /// with the original. Use <paramref name="deepCopy"/> to ensure the result is independent.
        /// </para>
        /// </remarks>
        /// <param name="src">The source matrix.</param>
        /// <param name="axisName">The name of the axis to use as the selection criterion.</param>
        /// <param name="indexInAxis">The zero-based index along the specified axis to select.</param>
        /// <param name="deepCopy">true to create a deep copy of the underlying data; otherwise, false to create a shallow view.</param>
        /// <returns>
        /// A new MatrixData&lt;<typeparamref name="T"/>&gt; instance containing only the data corresponding to the selected index, 
        /// with that axis removed from its dimensions.
        /// </returns>
        /// <exception cref="ArgumentException">Thrown if <paramref name="axisName"/> does not correspond to an existing axis in the matrix.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="indexInAxis"/> is negative or greater than or equal to the count of the specified axis.</exception>
        /// <exception cref="InvalidOperationException">Thrown if the resulting selection contains no frames.</exception>
        public static MatrixData<T> SelectBy<T>(this MatrixData<T> src, string axisName, int indexInAxis, bool deepCopy = false)
            where T : unmanaged
        {
            // 1. Specify the axis to slice and validate inputs
            if (!src.Dimensions.Contains(axisName))
                throw new ArgumentException($"Axis '{axisName}' does not exist in the current dimensions.");

            var targetAxis = src.Dimensions[axisName]!;
            if (indexInAxis < 0 || indexInAxis >= targetAxis.Count)
                throw new ArgumentOutOfRangeException(nameof(indexInAxis), $"Index {indexInAxis} is out of range for axis '{axisName}' (Count: {targetAxis.Count}).");

            // 2. Get the list of frame indices that correspond to the slice
            var targetFrameIndices = src.Dimensions.GetIndicesForSlice(axisName, indexInAxis);

            if (targetFrameIndices.Count == 0)
                throw new InvalidOperationException("Resulting slice contains no frames. Logic error.");

            // 3. Extract the frames using Reorder
            var snapped = src.Reorder(targetFrameIndices, deepCopy);

            // 4. Define new dimensions excluding the sliced axis
            var newAxes = src.Dimensions.CreateAxesWithout(axisName);

            // 5. Apply the new dimensions to the sliced matrix
            snapped.DefineDimensions(newAxes);

            return snapped;
        }

        /// <summary>
        /// Extracts a contiguous range of indices along the specified axis, preserving all other axes (Hyperstack-safe).
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="SelectBy{T}"/>, which collapses a single index and removes the axis,
        /// this method keeps the target axis but reduces its Count to <paramref name="count"/>.
        /// All other axes (e.g., Channel, Time) are left intact, so the result is still a full Hyperstack.
        /// <para>
        /// Internally, <see cref="DimensionStructure.GetIndicesForSlice"/> is called for each index in the range,
        /// collecting all frames that include the other-axis combinations — the same pattern used by <see cref="SelectBy{T}"/>.
        /// </para>
        /// </remarks>
        /// <typeparam name="T">The element type of the matrix. Must be an unmanaged type.</typeparam>
        /// <param name="src">The source matrix.</param>
        /// <param name="axisName">The name of the axis to substack (e.g., "Z").</param>
        /// <param name="start">The zero-based start index along the specified axis (inclusive).</param>
        /// <param name="count">The number of indices to include.</param>
        /// <param name="deepCopy">true to create an independent copy; false for a shallow view. Default is true.</param>
        /// <returns>
        /// A new MatrixData with the target axis Count reduced to <paramref name="count"/> and
        /// its physical Min/Max updated accordingly. All other axes are unchanged.
        /// </returns>
        /// <exception cref="ArgumentException">Thrown if <paramref name="axisName"/> does not exist.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown if the range exceeds the axis bounds.</exception>
        public static MatrixData<T> Substack<T>(this MatrixData<T> src, string axisName, int start, int count, bool deepCopy = true)
            where T : unmanaged
        {
            if (!src.Dimensions.Contains(axisName))
                throw new ArgumentException($"Axis '{axisName}' does not exist in the current dimensions.");

            var targetAxis = src.Dimensions[axisName]!;
            if (start < 0 || count <= 0 || start + count > targetAxis.Count)
                throw new ArgumentOutOfRangeException(
                    $"start={start}, count={count} is out of range for axis '{axisName}' (Count={targetAxis.Count}).");

            // Collect frame indices for all zi in [start, start+count),
            // preserving the full cross-product of the remaining axes.
            var order = new List<int>(count * (src.FrameCount / targetAxis.Count));
            for (int zi = start; zi < start + count; zi++)
                order.AddRange(src.Dimensions.GetIndicesForSlice(axisName, zi));
            order.Sort();

            var result = src.Reorder(order, deepCopy);

            // Rebuild axis array: shrink the target axis via Slice() (narrows tags/colours for a
            // TaggedAxis/ColorAxis instead of dropping them; degrades a FovAxis to a plain Axis -
            // see Axis.Slice's doc comment), leave all others as a plain Clone().
            var newAxes = src.Dimensions.Axes
                .Select(a => string.Equals(a.Name, axisName, StringComparison.OrdinalIgnoreCase)
                    ? a.Slice(start, count)
                    : a.Clone())
                .ToArray();
            result.DefineDimensions(newAxes);

            return result;
        }

        /// <summary>
        /// Crops a rectangular XY region and a contiguous range along the specified axis in a single operation
        /// (Substack → XY Crop). Hyperstack-safe: all axes other than the target are preserved.
        /// </summary>
        /// <remarks>
        /// The operation order is Substack first, then XY Crop, which is more efficient than the reverse
        /// because the XY crop is applied only to the already-reduced frame set.
        /// </remarks>
        /// <typeparam name="T">The element type of the matrix. Must be an unmanaged type.</typeparam>
        /// <param name="src">The source matrix.</param>
        /// <param name="axisName">The name of the axis to substack (e.g., "Z").</param>
        /// <param name="zStart">The zero-based start index along the specified axis (inclusive).</param>
        /// <param name="zCount">The number of indices to include along the axis.</param>
        /// <param name="x">The starting X pixel index of the crop region (inclusive).</param>
        /// <param name="y">The starting Y pixel index of the crop region (inclusive).</param>
        /// <param name="width">The width in pixels of the crop region.</param>
        /// <param name="height">The height in pixels of the crop region.</param>
        /// <param name="progress">Optional progress reporter.</param>
        /// <param name="cancellationToken">Optional cancellation token.</param>
        /// <returns>A new MatrixData with both the axis range and XY region reduced.</returns>
        public static MatrixData<T> VolumeCrop<T>(
            this MatrixData<T> src,
            string axisName, int zStart, int zCount,
            int x, int y, int width, int height,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
            where T : unmanaged
        {
            var substacked = src.Substack(axisName, zStart, zCount, deepCopy: true);
            return substacked.Crop(x, y, width, height, progress, cancellationToken);
        }

        /// <summary>
        /// Extract a single frame as a MatrixData<typeparamref name="T"/> specified by frameIndex.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="src"></param>
        /// <param name="frameIndex"></param>
        /// <param name="deepCopy"></param>
        /// <returns></returns>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static MatrixData<T> SliceAt<T>(this MatrixData<T> src, int frameIndex, bool deepCopy = false)
            where T : unmanaged
        {
            if (frameIndex < 0 || frameIndex >= src.FrameCount)
                throw new ArgumentOutOfRangeException(nameof(frameIndex), $"Frame index {frameIndex} is out of range (0 to {src.FrameCount - 1}).");
            return src.Reorder(new List<int> { frameIndex }, deepCopy);
        }


        /// <summary>
        /// This provides a convenient way to extract a slice (single frame) by specifying multiple axes and their corresponding indices.
        /// e.g. var slice = data.SliceAt(("Time", 5), ("Z", 2)); 
        /// </summary>
        /// <remarks>
        /// Note 1: The returned MatrixData is a <b>shallow copy</b> of the original. No option to deepCopy provided. Use Duplicate if necessary<br/>
        /// Note 2: If all axis indices are not provided, the remaining axes point to the current index.
        /// </remarks>
        /// <typeparam name="T"></typeparam>
        /// <param name="src"></param>
        /// <param name="coords">A variable number of tuples specifying the axis name and the target index (e.g., ("X", 10)).</param>
        /// <returns></returns>
        public static MatrixData<T> SliceAt<T>(this MatrixData<T> src, params (string AxisName, int AxisIndex)[] coords)
            where T : unmanaged
        {
            return SliceAt(src, src.Dimensions.GetFrameIndexAt(coords), false);
        }


        /// <summary>
        /// Extracts a one-dimensional slice along the specified axis of the matrix, using the provided base indices for
        /// all other axes.
        /// </summary>
        /// <remarks>The extracted slice will have the same scale and units as the source matrix. Use
        /// deepCopy to control whether the data is copied or referenced. This method is useful for extracting a vector
        /// or profile from a multi-dimensional matrix along a specific axis.
        /// </remarks>
        /// <typeparam name="T">The type of elements stored in the matrix. Must be an unmanaged type.</typeparam>
        /// <param name="src">The source matrix from which to extract the slice.</param>
        /// <param name="axisName">The name of the axis along which to extract the slice. Must correspond to an existing axis in the matrix
        /// dimensions.</param>
        /// <param name="baseIndices">An array of indices specifying the fixed positions for all axes except the extraction axis. The length must
        /// match the number of axes in the matrix.</param>
        /// <param name="deepCopy">true to create a deep copy of the extracted data; otherwise, false to create a shallow view. The default is
        /// false.</param>
        /// <returns>A new MatrixData<typeparamref name="T"/> containing the extracted slice along the specified axis. The result is one-dimensional,
        /// with the axis order and metadata preserved.</returns>
        /// <exception cref="ArgumentException">Thrown if axisName does not exist in the matrix dimensions, or if baseIndices does not match the number of
        /// axes.</exception>
        public static MatrixData<T> ExtractAlong<T>(this MatrixData<T> src, string axisName, int[] baseIndices, bool deepCopy = false)
            where T: unmanaged
        {
            var dims = src.Dimensions;

            // 1. Specify the axis to exctract and validate inputs
            if (!dims.Contains(axisName))
                throw new ArgumentException($"Axis '{axisName}' does not exist in the current dimensions.");

            var targetAxis = dims[axisName]!;
            
            if(baseIndices.Length != dims.AxisCount)
                throw new ArgumentException($"baseIndices length {baseIndices.Length} does not match axis count {dims.AxisCount}.");

            var axisIndex = dims.GetAxisOrder(targetAxis);
            var order = new List<int>();
            var workIndices = (int[])baseIndices.Clone();
            for (int i = 0; i < targetAxis.Count; i++)
            {
                workIndices[axisIndex] = i;
                var frameIndices = dims.GetFrameIndexAt(workIndices);
                order.Add(frameIndices);
            }

            // 3. Extract the frames using Reorder with the same XY scale and Units.
            var extracted = src.Reorder(order, deepCopy);
            extracted.DefineDimensions(targetAxis.Clone());
            
            return extracted;
        }

        
        /// <summary>
        /// Reorders frames by rearranging axes in the specified order.
        /// </summary>
        /// <remarks>
        /// This method changes the memory layout by reordering frames according to the new axis order.
        /// All axes must be specified, and the axis order determines which dimension varies fastest (first axis = innermost).
        /// <para>
        /// <b>Example:</b> Original axes [Z, Channel, Time] can be reordered to [Channel, Z, Time] to make Channel the fastest-varying dimension.
        /// </para>
        /// </remarks>
        /// <typeparam name="T">The type of elements in the matrix. Must be an unmanaged type.</typeparam>
        /// <param name="src">The source matrix to reorder.</param>
        /// <param name="newAxisOrder">
        /// New axis order as an array of axis names. Must include all existing axes exactly once.
        /// Example: new[] { "Channel", "Z", "Time" }
        /// </param>
        /// <param name="deepCopy">
        /// true to create an independent copy of the data; false to create a shallow view (default).
        /// </param>
        /// <returns>A new MatrixData instance with frames reordered according to the specified axis order.</returns>
        /// <exception cref="ArgumentNullException">Thrown if src or newAxisOrder is null.</exception>
        /// <exception cref="InvalidOperationException">Thrown if the source matrix has no defined dimensions.</exception>
        /// <exception cref="ArgumentException">
        /// Thrown if:
        /// - The number of axis names doesn't match the number of existing axes
        /// - Duplicate axis names are detected
        /// - Any specified axis name doesn't exist in the source matrix
        /// </exception>
        /// <example>
        /// <code>
        /// // Original: Z=10, Channel=3, Time=5 (Z varies fastest)
        /// var data = new MatrixData&lt;double&gt;(512, 512, 150);
        /// data.DefineDimensions(
        ///     Axis.Z(10, 0, 50, "µm"),
        ///     Axis.Channel(3),
        ///     Axis.Time(5, 0, 10, "s")
        /// );
        /// 
        /// // Reorder to make Channel vary fastest
        /// var reordered = data.Reorder(new[] { "Channel", "Z", "Time" });
        /// 
        /// // Result: Channel=3, Z=10, Time=5 (Channel now varies fastest)
        /// // Frame 0: (C=0, Z=0, T=0), Frame 1: (C=1, Z=0, T=0), Frame 2: (C=2, Z=0, T=0), ...
        /// </code>
        /// </example>
        public static MatrixData<T> Reorder<T>(
            this MatrixData<T> src, 
            string[] newAxisOrder, 
            bool deepCopy = false)
            where T : unmanaged
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (newAxisOrder == null) throw new ArgumentNullException(nameof(newAxisOrder));
            
            var dims = src.Dimensions;
            if (dims == null || dims.AxisCount == 0)
                throw new InvalidOperationException("Source matrix has no defined dimensions.");
            
            // === Validation ===
            if (newAxisOrder.Length != dims.AxisCount)
                throw new ArgumentException(
                    $"Must specify exactly {dims.AxisCount} axis names, but got {newAxisOrder.Length}. " +
                    $"Available axes: {string.Join(", ", dims.Axes.Select(a => a.Name))}");
            
            if (newAxisOrder.Distinct(StringComparer.OrdinalIgnoreCase).Count() != newAxisOrder.Length)
                throw new ArgumentException("Duplicate axis names detected.");
            
            foreach (var name in newAxisOrder)
            {
                if (!dims.Contains(name))
                    throw new ArgumentException(
                        $"Axis '{name}' does not exist. Available axes: {string.Join(", ", dims.Axes.Select(a => a.Name))}");
            }
            
            // === Calculate new strides ===
            var newAxes = newAxisOrder.Select(name => dims[name]!).ToArray();
            var newStrides = new int[newAxes.Length];
            int stride = 1;
            for (int i = 0; i < newAxes.Length; i++)
            {
                newStrides[i] = stride;
                stride *= newAxes[i].Count;
            }
            
            // === Build frame mapping ===
            // For each old frame position, calculate its new position in the reordered structure
            var frameMapping = new List<int>(src.FrameCount);
            
            for (int oldFrame = 0; oldFrame < src.FrameCount; oldFrame++)
            {
                // Get axis coordinates of the old frame
                var oldCoords = dims.GetAxisIndices(oldFrame);
                
                // Calculate new frame index with new axis order
                int newFrame = 0;
                for (int i = 0; i < newAxes.Length; i++)
                {
                    int oldAxisIndex = dims.GetAxisOrder(newAxisOrder[i]);
                    int coord = oldCoords[oldAxisIndex];
                    newFrame += coord * newStrides[i];
                }
                
                frameMapping.Add(newFrame);
            }
            
            // Sort to get the order for extracting frames
            var sortedMapping = frameMapping
                .Select((newIdx, oldIdx) => (newIdx, oldIdx))
                .OrderBy(x => x.newIdx)
                .Select(x => x.oldIdx)
                .ToList();
            
            // Call existing Reorder method
            var reordered = src.Reorder(sortedMapping, deepCopy);
            
            // Apply new axis structure
            reordered.DefineDimensions(Axis.CreateFrom(newAxes));

            return reordered;
        }

        /// <summary>
        /// Reverses the frame order along the specified axis.
        /// When <paramref name="axisName"/> is <c>null</c>, all frames are reversed regardless of axis structure.
        /// For in-memory data a shallow copy is used (fast, zero-allocation);
        /// for virtual (MMF-backed) data a deep copy is always performed to avoid dangling references
        /// if the source is disposed afterwards.
        /// The axis scale (Min/Max) is left unchanged so that the physical coordinate range is preserved.
        /// </summary>
        /// <typeparam name="T">The data type of matrix elements.</typeparam>
        /// <param name="src">The source matrix.</param>
        /// <param name="axisName">
        /// The axis to reverse along, or <see langword="null"/> to reverse the whole frame sequence.
        /// </param>
        /// <returns>A new matrix with the same axes and the frames in reversed order.</returns>
        /// <exception cref="ArgumentException">Thrown when <paramref name="axisName"/> does not name an axis of <paramref name="src"/>.</exception>
        public static MatrixData<T> ReverseStack<T>(this MatrixData<T> src, string? axisName = null)
            where T : unmanaged
        {
            // Virtual data must always use deep copy: shallow copy produces a RoutedFrames<T>
            // that wraps the original VirtualFrames. If the source MatrixData is disposed after
            // a Replace operation the underlying MMF file handles are released and the result
            // holds dangling references.
            bool deepCopy = src.IsVirtual;

            int n = src.FrameCount;
            var dims = src.Dimensions;

            List<int> order;
            if (axisName == null || dims == null || dims.AxisCount == 0)
            {
                // Reverse all frames
                order = new List<int>(n);
                for (int i = n - 1; i >= 0; i--) order.Add(i);
                var result = src.Reorder(order, deepCopy);
                if (dims != null && dims.AxisCount > 0)
                    result.DefineDimensions(Axis.CreateFrom([.. dims.Axes]));
                return result;
            }
            else
            {
                // Reverse only along the specified axis
                var axis = dims[axisName]
                    ?? throw new ArgumentException($"Axis '{axisName}' not found.");
                int axisIdx = -1;
                for (int i = 0; i < dims.Axes.Count; i++)
                    if (dims.Axes[i] == axis) { axisIdx = i; break; }

                // Build a reversed frame mapping by flipping the target axis index
                order = new List<int>(n);
                for (int f = 0; f < n; f++)
                {
                    // Decompose frame index into per-axis indices
                    int rem = f;
                    int[] coords = new int[dims.AxisCount];
                    for (int i = dims.AxisCount - 1; i >= 0; i--)
                    {
                        int s = 1;
                        for (int j = 0; j < i; j++) s *= dims.Axes[j].Count;
                        coords[i] = rem / s;
                        rem -= coords[i] * s;
                    }
                    // Flip the target axis
                    coords[axisIdx] = axis.Count - 1 - coords[axisIdx];
                    // Recompose
                    int mapped = 0;
                    int st = 1;
                    for (int i = 0; i < dims.AxisCount; i++)
                    {
                        mapped += coords[i] * st;
                        st *= dims.Axes[i].Count;
                    }
                    order.Add(mapped);
                }
                var result = src.Reorder(order, deepCopy);
                result.DefineDimensions(Axis.CreateFrom([.. dims.Axes]));
                return result;
            }
        }

        /// <summary>
        /// Represents a method that converts a matrix element from the source type to the destination type, using its
        /// value and position within a frame.
        /// </summary>
        /// <remarks>Use this delegate to define custom conversion logic for matrix elements, which may
        /// depend on their value, position, or frame context.</remarks>
        /// <typeparam name="TSrc">The type of the source matrix element to be converted.</typeparam>
        /// <typeparam name="TDst">The type of the destination matrix element after conversion.</typeparam>
        /// <param name="value">The value of the source matrix element to convert.</param>
        /// <param name="xIndex">The zero-based column index of the element within the matrix.</param>
        /// <param name="yIndex">The zero-based row index of the element within the matrix.</param>
        /// <param name="frameIndex">The zero-based index of the frame containing the matrix element.</param>
        /// <returns>The converted matrix element of type <typeparamref name="TDst"/>.</returns>
        public delegate TDst MatrixElementConverter<TSrc, TDst>(
            TSrc value,
            int xIndex,
            int yIndex,
            int frameIndex
        );

        /// <summary>
        /// Specifies the parallelization strategy for the Map operation.
        /// </summary>
        public enum MapStrategy
        {
            NoValueRangeCheck,

            /// <summary>
            /// Parallelizes along the frame axis (Parallel.For over frames).
            /// Best for: Many frames with moderate image sizes.
            /// </summary>
            ParallelAlongFrames,
        }

        /// <summary>
        /// Creates a new matrix by applying a specified conversion function to each element of the source matrix.
        /// </summary>
        /// <remarks>If the destination type implements IComparable&lt;TDst&gt;, the resulting matrix will
        /// include per-frame minimum and maximum values, converted to double if possible. The X and Y scale, units, and
        /// metadata from the source matrix are copied to the result.</remarks>
        /// <typeparam name="TSrc">The type of the elements in the source matrix. Must be an unmanaged type.</typeparam>
        /// <typeparam name="TDst">The type of the elements in the destination matrix. Must be an unmanaged type.</typeparam>
        /// <param name="src">The source matrix whose elements will be converted.</param>
        /// <param name="converter">A delegate that defines how to convert each element from the source type to the destination type. The
        /// delegate receives the source value, its X and Y coordinates, and the frame index.</param>
        /// <param name="strategy">The parallelization strategy to use. Default is Adaptive, which automatically selects the best strategy.</param>
        /// <returns>A new MatrixData&lt;TDst&gt; containing the converted elements. Metadata, axis information, and units from the
        /// source matrix are preserved in the result.</returns>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="src"/> or <paramref name="converter"/> is null.</exception>
        public static MatrixData<TDst> Map<TSrc, TDst>(
            this MatrixData<TSrc> src, 
            MatrixElementConverter<TSrc, TDst> converter,
            MapStrategy strategy = MapStrategy.ParallelAlongFrames)
            where TSrc : unmanaged
            where TDst : unmanaged
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (converter == null) throw new ArgumentNullException(nameof(converter));

            // Execute with selected strategy
            if(strategy == MapStrategy.NoValueRangeCheck)
            {
                return MapNoValueRangeCheck(src, converter);
            }
            else // MapStrategy.ParallelAlongFrames
            {
                return MapParallelAlongFrames(src, converter);
            }
        }

        /// <summary>
        /// Parallelizes along the frame axis (Parallel.For over frames).
        /// </summary>
        private static MatrixData<TDst> MapNoValueRangeCheck<TSrc, TDst>(MatrixData<TSrc> src, MatrixElementConverter<TSrc, TDst> converter)
            where TSrc : unmanaged
            where TDst : unmanaged
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (converter == null) throw new ArgumentNullException(nameof(converter));

            int width = src.XCount;
            int height = src.YCount;
            int frameCount = src.FrameCount;

            // Array for storing results
            var convertedArrays = new TDst[frameCount][];

            // Logical core count of the system
            int processorCount = Environment.ProcessorCount;

            // If FrameCount is >= core count, use "frame parallel" (minimum overhead, max cache efficiency)
            // If FrameCount is small, use "row parallel" (mobilize all resources)
            if (frameCount >= processorCount)
            {
                // === Plan A: Frame Parallel ===
                Parallel.For(0, frameCount, frame =>
                {
                    // Allocate array
                    var srcArray = src.GetArray(frame);
                    var dstArray = new TDst[srcArray.Length];

                    // Get Span & Ref (avoid bounds checking)
                    // Assumes srcArray.Length is guaranteed to be width * height
                    ref TSrc srcRef = ref MemoryMarshal.GetReference(srcArray.AsSpan());
                    ref TDst dstRef = ref MemoryMarshal.GetReference(dstArray.AsSpan());

                    int index = 0;
                    // Double loop (maintain y, x order)
                    for (int iy = 0; iy < height; iy++)
                    {
                        for (int ix = 0; ix < width; ix++)
                        {
                            // Access via pointer arithmetic (Unsafe.Add)
                            var s = Unsafe.Add(ref srcRef, index);                       
                            var d = converter(s, ix, iy, frame);
                            Unsafe.Add(ref dstRef, index) = d;
                            index++;
                        }
                    }
                    convertedArrays[frame] = dstArray;
                });
            }
            else
            {
                // === Plan B: Row Parallel (Hybrid) ===
                // Frame loop is sequential, internally parallelize by row (Y)
                for (int frame = 0; frame < frameCount; frame++)
                {
                    var srcArray = src.GetArray(frame);
                    var dstArray = new TDst[srcArray.Length];

                    // Parallelize by row
                    Parallel.For(0, height, iy =>
                    {
                        // Re-acquire Span here (due to ref struct usage restrictions inside Parallel)
                        // Cost is practically zero
                        ref TSrc srcRefBase = ref MemoryMarshal.GetReference(srcArray.AsSpan());
                        ref TDst dstRefBase = ref MemoryMarshal.GetReference(dstArray.AsSpan());

                        int rowStart = iy * width;

                        // Calculate start address of the row
                        ref TSrc rowSrcRef = ref Unsafe.Add(ref srcRefBase, rowStart);
                        ref TDst rowDstRef = ref Unsafe.Add(ref dstRefBase, rowStart);

                        for (int ix = 0; ix < width; ix++)
                        {
                            // Sequential access within the row
                            // Advance pointer by adding ix
                            var s = Unsafe.Add(ref rowSrcRef, ix);
                            var d = converter(s, ix, iy, frame);
                            Unsafe.Add(ref rowDstRef, ix) = d;
                        }
                    });
                    convertedArrays[frame] = dstArray;
                }
            }

            var result = new MatrixData<TDst>(width, height, convertedArrays.ToList());
            result.CopyPropertiesFrom(src);

            return result;
        }


        /// <summary>
        /// Parallelizes along the frame axis (Parallel.For over frames).
        /// </summary>
        private static MatrixData<TDst> MapParallelAlongFrames<TSrc, TDst>(MatrixData<TSrc> src, MatrixElementConverter<TSrc, TDst> converter)
            where TSrc : unmanaged
            where TDst : unmanaged
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (converter == null) throw new ArgumentNullException(nameof(converter));

            int width = src.XCount;
            int height = src.YCount;
            int frameCount = src.FrameCount;

            var convertedArrays = new TDst[frameCount][];

            // For Min/Max calculation (with IComparable check)
            bool isComparable = typeof(IComparable<TDst>).IsAssignableFrom(typeof(TDst));
            var minValues = isComparable ? new TDst[frameCount] : null;
            var maxValues = isComparable ? new TDst[frameCount] : null;

            Parallel.For(0, frameCount, frame =>
            {
                var srcArray = src.GetArray(frame);
                var dstArray = new TDst[srcArray.Length];

                // Span usage (expected to suppress array bounds checking)
                var srcSpan = srcArray.AsSpan();
                var dstSpan = dstArray.AsSpan();

                // Temporary variables for Min/Max
                var comparer = isComparable ? Comparer<TDst>.Default : null;
                bool first = true;
                TDst localMin = default;
                TDst localMax = default;

                // Expand as 2D loop (to optimize physical coordinate calculation)
                // By managing the index variable separately, we avoid division/modulo (i % width) for better performance
                int index = 0;
                for (int iy = 0; iy < height; iy++)
                {
                    for (int ix = 0; ix < width; ix++)
                    {
                        // Invoke user delegate
                        var val = converter(srcSpan[index], ix, iy, frame);
                        dstSpan[index] = val;

                        // Min/Max update logic
                        if (isComparable)
                        {
                            if (first)
                            {
                                localMin = val;
                                localMax = val;
                                first = false;
                            }
                            else
                            {
                                // comparer is guaranteed not to be null
                                if (comparer!.Compare(val, localMin) < 0) localMin = val;
                                if (comparer.Compare(val, localMax) > 0) localMax = val;
                            }
                        }
                        index++;
                    }
                }

                if (isComparable && !first)
                {
                    minValues![frame] = localMin;
                    maxValues![frame] = localMax;
                }

                convertedArrays[frame] = dstArray;
            });

            List<double>? minDoubleValues = null;
            List<double>? maxDoubleValues = null;
            if (isComparable && minValues is not null && maxValues is not null)
            {
                try
                {
                    minDoubleValues = minValues!.Select(v => System.Convert.ToDouble(v)).ToList();
                    maxDoubleValues = maxValues!.Select(v => System.Convert.ToDouble(v)).ToList();
                }
                catch
                {
                    minDoubleValues = null;
                    maxDoubleValues = null;
                }
            }

            MatrixData<TDst> result;
            if (minDoubleValues == null || maxDoubleValues == null)
            {
                result = new MatrixData<TDst>(
                    width, height, convertedArrays.ToList());
            }
            else
            {
                result = new MatrixData<TDst>(
                    width, height, convertedArrays.ToList(),
                    minDoubleValues, maxDoubleValues);
            }

            result.CopyPropertiesFrom(src);

            return result;
        }

       
        /// <summary>
        /// Create a new MatrixData instance containing a single transformed frame from the source.
        /// The transformation is applied using a converter function that has access to both array indices and physical coordinates.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This method extracts a specific frame (specified by <paramref name="frame"/>) and creates a new single-frame MatrixData.
        /// Unlike standard projection, the <paramref name="converter"/> function receives 5 arguments:
        /// <list type="bullet">
        /// <item><description><c>value</c>: The element value.</description></item>
        /// <item><description><c>ix</c>, <c>iy</c>: The zero-based array indices.</description></item>
        /// <item><description><c>x</c>, <c>y</c>: The physical coordinates calculated using <see cref="MatrixData{T}.XMin"/>, <see cref="MatrixData{T}.XStep"/>, etc.</description></item>
        /// </list>
        /// </para>
        /// <para>
        /// This implementation is highly optimized: it creates a lightweight view (shallow copy) of the source frame before mapping, minimizing memory allocation overhead.
        /// </para>
        /// </remarks>
        /// <example>
        /// <b>Example 1: Circular Masking based on physical distance</b>
        /// <code>
        /// // Extract the current active frame and apply a mask.
        /// // Keep values within 10mm radius from the center (0,0), set others to NaN.
        /// var maskedData = rawMatrix.MapAt&lt;double, double&gt;((val, ix, iy, x, y) =>
        /// {
        ///     double dist = Math.Sqrt(x * x + y * y);
        ///     return (dist &lt;= 10.0) ? val : double.NaN;
        /// });
        /// </code>
        /// 
        /// <b>Example 2: Converting to Byte for visualization (Heatmap generation)</b>
        /// <code>
        /// // Convert the 5th frame to grayscale (0-255) based on signal intensity.
        /// var visualData = rawMatrix.MapAt&lt;double, byte&gt;((val, ix, iy, x, y) =>
        /// {
        ///     return (byte)Math.Clamp(val * 255.0, 0, 255);
        /// }, frame: 5);
        /// </code>
        /// </example>
        /// <typeparam name="Tsrc">The type of the elements in the source matrix. Must be an unmanaged type.</typeparam>
        /// <typeparam name="TDst">The type of the elements in the resulting matrix. Must be an unmanaged type.</typeparam>
        /// <param name="src">The source matrix whose elements are to be transformed.</param>
        /// <param name="converter">
        /// A function that converts each element.
        /// Signature: <c>(Tsrc value, int xIndex, int yIndex, double xPos, double yPos) -> TDst</c>
        /// </param>
        /// <param name="frame">The index of the frame to use from the source matrix. If set to -1 (default), the <see cref="MatrixData{T}.ActiveIndex"/> is used.</param>
        /// <returns>A new MatrixData&lt;TDst&gt; containing the single transformed frame.</returns>
        public static MatrixData<TDst> MapAt<Tsrc, TDst>(this MatrixData<Tsrc> src,
            Func<Tsrc, int, int, double, double, TDst> converter, int frame = -1)
            where Tsrc : unmanaged
            where TDst : unmanaged
        {
            double xmin = src.XMin;
            double ymin = src.YMin;
            double xstep = src.XStep;
            double ystep = src.YStep; 
            if (frame == -1) frame = src.ActiveIndex;
            return src.SliceAt(frame, false).Map<Tsrc, TDst>((v, ix, iy, f) 
                => converter(v, ix, iy, ix * xstep + xmin, iy * ystep + ymin));
        }

        // [IMPORTANT] Define a specific delegate that can take Span<T> as a parameter.
        // Generic Func<> cannot be used, but a directly defined delegate can accept Span starting from .NET Standard 2.1 / .NET Core 2.1.
        /// <summary>
        /// Represents a method that performs a reduction operation using the specified coordinates and values.
        /// </summary>
        /// <remarks>This delegate enables high-performance reduction operations over spans, allowing for
        /// efficient processing of large or non-contiguous data sets. The use of Span&lt;T&gt; and ReadOnlySpan&lt;T&gt; avoids
        /// unnecessary allocations and enables stack-only or memory-safe operations.</remarks>
        /// <typeparam name="T">The type of the value to be produced by the reduction operation.</typeparam>
        /// <param name="ix">The x index in 2D matrix, where the reduction operation is performed.</param>
        /// <param name="iy">The y index in 2D matrix, where the reduction operation is performed..</param>
        /// <param name="coords">A read-only span containing the coordinates relevant to the reduction. The contents and length are
        /// determined by the calling context.</param>
        /// <param name="values">A span of values to be reduced. The method may read from and write to this span as part of the reduction
        /// process.</param>
        /// <returns>The result of the reduction operation of type T.</returns>
        public delegate T ReducerFunc<T>(int ix, int iy, ReadOnlySpan<int> coords, Span<T> values);

        /// <summary>
        /// Represents a method that performs a reduction operation over a span of values, using the specified integer
        /// index to influence the reduction.
        /// </summary>
        /// <typeparam name="T">The type of the elements in the span and the result of the reduction operation.</typeparam>
        /// <param name="ix">The x index in 2D matrix, where the reduction operation is performed.</param>
        /// <param name="iy">The y index in 2D matrix, where the reduction operation is performed.</param>
        /// <param name="values">A span of values to be reduced. The reduction is performed over the elements of this span.</param>
        /// <returns>The result of the reduction operation, of type T.</returns>
        public delegate T EntireReducerFunc<T>(int ix, int iy, Span<T> values);

        /// <summary>
        /// Reduces along the entire frame axis.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="src"></param>
        /// <param name="reducer"></param>
        /// <param name="useParallel"></param>
        /// <returns></returns>
        /// <exception cref="ArgumentNullException"></exception>
        public static MatrixData<T> Reduce<T>(this MatrixData<T> src, EntireReducerFunc<T> reducer, bool useParallel = true)
            where T: unmanaged
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (reducer == null) throw new ArgumentNullException(nameof(reducer));

            var xnum = src.XCount;
            var ynum = src.YCount;
            var fnum = src.FrameCount;
            var totalPixels = xnum * ynum;

            // Array for storing the result (it will become a single image)
            var arrayReduced = new T[totalPixels];

            // Optimization: Get references to the raw arrays of all frames in advance
            // (To avoid the overhead of calling GetArray repeatedly inside the loop)
            var allFrames = new T[fnum][];
            for (int f = 0; f < fnum; f++)
            {
                allFrames[f] = src.GetArray(f);
            }

            if (useParallel)
            {
                // Use the "thread-local variable" feature of Parallel.For
                Parallel.For(
                    0,
                    ynum, // Parallelize by partitioning into Y rows
                          // [LocalInit] Called only once per thread. Allocates a working buffer.
                    () => new T[fnum],

                    // [Body] Loop body
                    (iy, loopState, buffer) =>
                    {
                        int st = iy * xnum;
                        for (int ix = 0; ix < xnum; ix++)
                        {
                            int pos = st + ix;

                            // Gather values from all frames
                            for (int f = 0; f < fnum; f++)
                            {
                                // Retrieve from the cached frame arrays
                                buffer[f] = allFrames[f][pos];
                            }

                            // Pass to Reducer (wrapped in a Span, so it's zero-copy)
                            arrayReduced[pos] = reducer(ix, iy, new Span<T>(buffer));
                        }
                        return buffer; // Pass the buffer to the next iteration
                    },

                    // [LocalFinally]
                    (buffer) => { /* Do nothing */ }
                );
            }
            else
            {
                // Single-threaded version
                var buffer = new T[fnum];
                for (int iy = 0; iy < ynum; iy++)
                {
                    int st = iy * xnum;
                    for (int ix = 0; ix < xnum; ix++)
                    {
                        int pos = st + ix;
                        for (int f = 0; f < fnum; f++)
                        {
                            buffer[f] = allFrames[f][pos];
                        }
                        arrayReduced[pos] = reducer(ix, iy, new Span<T>(buffer));
                    }
                }
            }

            // Generate the result
            var md = new MatrixData<T>(xnum, ynum, new List<T[]> { arrayReduced });

            // Inherit physical information
            md.SetXYScale(src.XMin, src.XMax, src.YMin, src.YMax);
            md.XUnit = src.XUnit;
            md.YUnit = src.YUnit;

            return md;
        }

        /// <summary>
        /// Reduces the dimensionality of the matrix data by aggregating values along a specified target axis.
        /// </summary>
        /// <typeparam name="T">The type of the data elements (must be unmanaged).</typeparam>
        /// <param name="src">The source matrix.</param>
        /// <param name="targetAxisName">The name of the axis to reduce (e.g., "Time", "Z").</param>
        /// <param name="reducer">
        /// A function that calculates the aggregated value for a single pixel.
        /// <br/>Arguments:
        /// <list type="bullet">
        /// <item><c>ix</c>, <c>iy</c>: Pixel coordinates.</item>
        /// <item><c>coords</c>: Coordinates of the current frame context (e.g., [C=0, T=5]).</item>
        /// <item><c>values</c>: A span of values along the target axis to be reduced.</item>
        /// </list>
        /// </param>
        /// <param name="useParallel">
        /// If set to <c>true</c> (default), executes processing in parallel for high performance. 
        /// Set to <c>false</c> if the reducer function is not thread-safe.
        /// </param>
        /// <param name="progress">
        /// Optional progress reporter. Reports <c>-N</c> once to declare the number of output frames,
        /// then <c>0 … N-1</c> as each output frame completes (the protocol MatrixPlotter's status-bar
        /// reporter expects). One output frame is produced per combination of the surviving axes, so
        /// collapsing the only axis yields a single step.
        /// </param>
        /// <param name="cancellationToken">
        /// Cancels the operation. Checked once per output frame and, in parallel mode, per pixel row,
        /// so a single large frame is still interruptible.
        /// </param>
        /// <returns>A new <see cref="MatrixData{T}"/> instance with the target axis removed.</returns>
        /// <exception cref="ArgumentException">Thrown when the specified target axis does not exist.</exception>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is signalled.</exception>
         public static MatrixData<T> Reduce<T>(
            this MatrixData<T> src,
            string targetAxisName,
            ReducerFunc<T> reducer,
            bool useParallel = true,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) 
            where T : unmanaged
        {
            var dims = src.Dimensions;
            if (!dims.Contains(targetAxisName))
                throw new ArgumentException($"Axis '{targetAxisName}' not found.");

            int targetOrder = dims.GetAxisOrder(targetAxisName);

            // --- 1. Create mapping ---
            var groups = EnumerateCollapseGroups(dims, targetOrder);

            // --- 2. Execute reduce ---

            progress?.Report(-groups.Count);

            int width = src.XCount;
            int height = src.YCount;

            var resultFrames = new List<T[]>(groups.Count);
            var srcArrays = new T[src.FrameCount][];
            for (int i = 0; i < src.FrameCount; i++) srcArrays[i] = src.GetArray(i);

            var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };

            for (int g = 0; g < groups.Count; g++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (sourceIndices, coords) = groups[g];
                var resultPixels = new T[width * height];
                var contextCoords = coords;

                // ★ Branch here
                if (useParallel)
                {
                    // [Parallel Mode]
                    Parallel.For(0, height, parallelOptions, y =>
                    {
                        // Allocate stack space per thread
                        Span<T> valueSpan = stackalloc T[sourceIndices.Length];
                        int rowOffset = y * width;

                        for (int x = 0; x < width; x++)
                        {
                            int i = rowOffset + x;

                            // Gather
                            for (int k = 0; k < sourceIndices.Length; k++)
                            {
                                valueSpan[k] = srcArrays[sourceIndices[k]][i];
                            }

                            resultPixels[i] = reducer(x, y, contextCoords, valueSpan);
                        }
                    });
                }
                else
                {
                    // [Sequential Mode]
                    // Since it's single-threaded, we can just create one buffer and reuse it
                    // (A normal array is fine instead of stackalloc, but we use an array/Span to unify the Span interface)
                    var buffer = new T[sourceIndices.Length];
                    Span<T> valueSpan = buffer;

                    for (int y = 0; y < height; y++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        int rowOffset = y * width;
                        for (int x = 0; x < width; x++)
                        {
                            int i = rowOffset + x;

                            // Gather
                            for (int k = 0; k < sourceIndices.Length; k++)
                            {
                                valueSpan[k] = srcArrays[sourceIndices[k]][i];
                            }

                            resultPixels[i] = reducer(x, y, contextCoords, valueSpan);
                        }
                    }
                }

                resultFrames.Add(resultPixels);
                progress?.Report(g);
            }

            // --- 3. Build result ---
            var resultMatrix = new MatrixData<T>(width, height, resultFrames);
            var newAxes = dims.CreateAxesWithout(targetAxisName);
            resultMatrix.DefineDimensions(newAxes);
            resultMatrix.SetXYScale(src.XMin, src.XMax, src.YMin, src.YMax);
            resultMatrix.XUnit = src.XUnit;
            resultMatrix.YUnit = src.YUnit;

            return resultMatrix;
        }

        /// <summary>
        /// Enumerates every combination of the axes that survive when the axis at
        /// <paramref name="targetOrder"/> is collapsed.
        /// <para>
        /// Each returned group carries the source frame indices along the collapsed axis
        /// (<c>Frames</c>) plus the full axis-index vector of that combination (<c>Coords</c>).
        /// </para>
        /// </summary>
        /// <remarks>
        /// The group order is the contract: <c>Axes[0]</c> is the fastest-varying axis
        /// (stride 1, see <see cref="DimensionStructure"/>), so the surviving axes must be
        /// advanced with the first survivor varying fastest. That makes <c>groups[g]</c> line
        /// up with the frame layout that <see cref="DimensionStructure.CreateAxesWithout"/>
        /// produces, which is what every caller feeds into <c>DefineDimensions</c>.
        /// Getting this backwards transposes the surviving axes whenever two or more of them
        /// remain.
        /// </remarks>
        internal static List<(int[] Frames, int[] Coords)> EnumerateCollapseGroups(
            DimensionStructure dims, int targetOrder)
        {
            var targetAxis = dims[targetOrder];

            var survivors = new List<int>(dims.AxisCount - 1);
            for (int i = 0; i < dims.AxisCount; i++)
                if (i != targetOrder) survivors.Add(i);

            int groupCount = 1;
            foreach (int s in survivors) groupCount *= dims[s].Count;

            var groups = new List<(int[] Frames, int[] Coords)>(groupCount);
            var pos = new int[dims.AxisCount];

            for (int g = 0; g < groupCount; g++)
            {
                int rem = g;
                foreach (int s in survivors)   // survivors[0] varies fastest
                {
                    int count = dims[s].Count;
                    pos[s] = rem % count;
                    rem /= count;
                }

                var frames = new int[targetAxis.Count];
                for (int i = 0; i < targetAxis.Count; i++)
                {
                    pos[targetOrder] = i;
                    frames[i] = dims.GetFrameIndexAt(pos);
                }
                groups.Add((frames, (int[])pos.Clone()));
            }

            return groups;
        }

        /// <summary>
        /// Collapses a channel axis into a single grayscale channel, leaving every other axis
        /// (Z, Time, …) intact. The axis itself disappears from the result; collapsing the only
        /// axis yields a plain single-frame matrix.
        /// </summary>
        /// <remarks>
        /// A colour image decomposed into R/G/B needs luma weighting to look natural, whereas a
        /// fluorescence stack has no such convention and is simply averaged. <see cref="GrayscaleMethod.Auto"/>
        /// tells the two apart by the channel tags rather than by the channel count, so a three-colour
        /// fluorescence stack is not silently treated as RGB.
        /// </remarks>
        /// <typeparam name="T">The data type of matrix elements.</typeparam>
        /// <param name="src">The source matrix.</param>
        /// <param name="axisName">The name of the channel axis to collapse.</param>
        /// <param name="method">How the channels are combined; see <see cref="GrayscaleMethod"/>.</param>
        /// <param name="progress">
        /// Optional progress reporter, with the protocol of <see cref="Reduce{T}(MatrixData{T}, string, ReducerFunc{T}, bool, IProgress{int}?, CancellationToken)"/>.
        /// </param>
        /// <param name="cancellationToken">Cancels the operation.</param>
        /// <returns>A new matrix without <paramref name="axisName"/>, carrying the source's metadata.</returns>
        /// <exception cref="ArgumentException">
        /// Thrown when <paramref name="axisName"/> does not name an axis of <paramref name="src"/>, or when
        /// Rec.709 luma is requested for an axis that does not have exactly 3 channels.
        /// </exception>
        /// <exception cref="NotSupportedException">
        /// Thrown for a structured element type (e.g. Complex), which this operation does not support yet: read
        /// the data in a value mode first with <see cref="MatrixDataValueConverter.ToScalars{T}"/>.
        /// </exception>
        public static MatrixData<T> Grayscale<T>(this MatrixData<T> src,
            string axisName = "Channel",
            GrayscaleMethod method = GrayscaleMethod.Auto,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
            where T : unmanaged
        {
            StructuredDataSupport.ThrowIfNotSupported<T>(nameof(Grayscale));
            var axis = src[axisName]
                ?? throw new ArgumentException($"Axis '{axisName}' not found.");

            bool luma = method switch
            {
                GrayscaleMethod.LumaRec709 => true,
                GrayscaleMethod.Mean => false,
                _ => ColorAxis.IsRgbTriplet(axis),
            };

            if (luma && axis.Count != 3)
                throw new ArgumentException(
                    $"Rec.709 luma requires exactly 3 channels, but '{axisName}' has {axis.Count}.");

            var result = luma
                ? src.Reduce(axisName, Luma, useParallel: true, progress, cancellationToken)
                : src.Reduce(axisName, Mean, useParallel: true, progress, cancellationToken);

            // Reduce only carries over the XY scale and units; bring the rest of the metadata with it.
            // The dimensions are deliberately not copied — the channel axis is gone by design.
            result.CopyPropertiesFrom(src, copyScale: false, copyDimensions: false);
            return result;

            static T Luma(int ix, int iy, ReadOnlySpan<int> coords, Span<T> values)
                => NumericConverter.FromDouble<T>(
                       0.2126 * NumericConverter.ToDouble(values[0])
                     + 0.7152 * NumericConverter.ToDouble(values[1])
                     + 0.0722 * NumericConverter.ToDouble(values[2]));

            static T Mean(int ix, int iy, ReadOnlySpan<int> coords, Span<T> values)
            {
                double sum = 0;
                for (int i = 0; i < values.Length; i++)
                    sum += NumericConverter.ToDouble(values[i]);
                return NumericConverter.FromDouble<T>(sum / values.Length);
            }
        }

        /// <summary>
        /// Crops a rectangular region of interest (ROI) from the matrix data.
        /// Physical coordinates (XMin/XMax/YMin/YMax) are automatically updated
        /// to match the cropped region.
        /// </summary>
        /// <typeparam name="T">The data type of matrix elements.</typeparam>
        /// <param name="source">The source MatrixData to crop from.</param>
        /// <param name="x">The starting X index (inclusive) of the crop region.</param>
        /// <param name="y">The starting Y index (inclusive) of the crop region.</param>
        /// <param name="width">The width (in pixels) of the crop region.</param>
        /// <param name="height">The height (in pixels) of the crop region.</param>
        /// <param name="progress">
        /// Optional progress reporter. Reports <c>-N</c> once to declare the number of frames to crop,
        /// then <c>0 … N-1</c> as each frame completes (the protocol MatrixPlotter's status-bar
        /// reporter expects).
        /// </param>
        /// <param name="cancellationToken">Cancels the operation. Checked once per frame.</param>
        /// <returns>A new MatrixData instance containing only the cropped region.</returns>
        /// <exception cref="ArgumentNullException">Thrown if source is null.</exception>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is signalled.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown if the crop region exceeds the source matrix bounds.
        /// </exception>
        /// <example>
        /// <code>
        /// var matrix = new MatrixData&lt;double&gt;(100, 100);
        /// matrix.SetXYScale(-10, 10, -10, 10);
        /// 
        /// // Crop a 50x50 region starting at (25, 25)
        /// var cropped = matrix.Crop(25, 25, 50, 50);
        /// 
        /// // Physical coordinates are updated:
        /// // Original: XMin=-10, XMax=10
        /// // Cropped:  XMin=-5,  XMax=5 (approximately)
        /// </code>
        /// </example>
        public static MatrixData<T> Crop<T>(this MatrixData<T> source, int x, int y, int width, int height,
            IProgress<int>? progress = null, CancellationToken cancellationToken = default)
            where T : unmanaged
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            // Validate crop region
            if (x < 0 || y < 0)
                throw new ArgumentOutOfRangeException(
                    $"Crop coordinates must be non-negative: x={x}, y={y}");

            if (x + width > source.XCount)
                throw new ArgumentOutOfRangeException(
                    $"Crop region exceeds X bounds: x={x}, width={width}, XCount={source.XCount}");

            if (y + height > source.YCount)
                throw new ArgumentOutOfRangeException(
                    $"Crop region exceeds Y bounds: y={y}, height={height}, YCount={source.YCount}");

            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(
                    $"Crop dimensions must be positive: width={width}, height={height}");

            if (source.XCount <= 1 || source.YCount <= 1)
                throw new ArgumentException("Source matrix must have at least 2 elements in each dimension.");

            double xStep = source.XStep; 
            double yStep = source.YStep;

            // Calculate new physical bounds
            double newXMin = source.XMin + x * xStep;
            double newXMax = newXMin + (width - 1) * xStep;
            double newYMin = source.YMin + y * yStep;
            double newYMax = newYMin + (height - 1) * yStep;

            // Crop all frames
            var dstArrays = new T[source.FrameCount][];
            progress?.Report(-source.FrameCount);

            if (source.FrameCount >= 2)
            {
                int completed = 0;
                var options = new ParallelOptions { CancellationToken = cancellationToken };
                Parallel.For(0, source.FrameCount, options, frame =>
                {
                    var srcSpan = source.AsSpan(frame);
                    var dstArray = new T[width * height];
                    var dstSpan = dstArray.AsSpan();

                    for (int iy = 0; iy < height; iy++)
                        srcSpan.Slice((y + iy) * source.XCount + x, width)
                               .CopyTo(dstSpan.Slice(iy * width));

                    dstArrays[frame] = dstArray;
                    progress?.Report(Interlocked.Increment(ref completed) - 1);
                });
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();

                var srcSpan = source.AsSpan(0);
                var dstArray = new T[width * height];
                var dstSpan = dstArray.AsSpan();

                for (int iy = 0; iy < height; iy++)
                    srcSpan.Slice((y + iy) * source.XCount + x, width)
                           .CopyTo(dstSpan.Slice(iy * width));

                dstArrays[0] = dstArray;
                progress?.Report(0);
            }

            var croppedArrays = new List<T[]>(dstArrays);

            // Create new MatrixData with cropped data
            var result = new MatrixData<T>(width, height, croppedArrays);

            // Update physical coordinates (scale differs from source due to cropping)
            result.SetXYScale(newXMin, newXMax, newYMin, newYMax);
            result.CopyPropertiesFrom(source, copyScale: false);

            return result;
        }

        /// <summary>
        /// Crops a region of interest using physical coordinates instead of pixel indices.
        /// </summary>
        /// <typeparam name="T">The data type of matrix elements.</typeparam>
        /// <param name="source">The source MatrixData to crop from.</param>
        /// <param name="xMin">The minimum X coordinate (in physical units).</param>
        /// <param name="xMax">The maximum X coordinate (in physical units).</param>
        /// <param name="yMin">The minimum Y coordinate (in physical units).</param>
        /// <param name="yMax">The maximum Y coordinate (in physical units).</param>
        /// <param name="progress">Optional progress reporter; see <see cref="Crop{T}"/> for the protocol.</param>
        /// <param name="cancellationToken">Cancels the operation. Checked once per frame.</param>
        /// <returns>A new MatrixData instance containing the cropped region.</returns>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is signalled.</exception>
        /// <example>
        /// <code>
        /// var matrix = new MatrixData&lt;double&gt;(100, 100);
        /// matrix.SetXYScale(-10, 10, -10, 10);
        /// 
        /// // Crop using physical coordinates
        /// var cropped = matrix.CropByCoordinates(-5, 5, -5, 5);
        /// // Result: 50x50 pixels centered on origin
        /// </code>
        /// </example>
        public static MatrixData<T> CropByCoordinates<T>(this MatrixData<T> source,
            double xMin, double xMax, double yMin, double yMax,
            IProgress<int>? progress = null, CancellationToken cancellationToken = default)
            where T : unmanaged
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            // Validate coordinate ranges
            if (xMin >= xMax)
                throw new ArgumentException($"xMin ({xMin}) must be less than xMax ({xMax})");
            if (yMin >= yMax)
                throw new ArgumentException($"yMin ({yMin}) must be less than yMax ({yMax})");

            // Convert physical coordinates to pixel indices
            double xRange = source.XMax - source.XMin;
            double yRange = source.YMax - source.YMin;

            int x = (int)Math.Round((xMin - source.XMin) / xRange * (source.XCount - 1));
            int y = (int)Math.Round((yMin - source.YMin) / yRange * (source.YCount - 1));

            int xEnd = (int)Math.Round((xMax - source.XMin) / xRange * (source.XCount - 1));
            int yEnd = (int)Math.Round((yMax - source.YMin) / yRange * (source.YCount - 1));

            int width = xEnd - x + 1;
            int height = yEnd - y + 1;

            // Clamp to valid bounds
            x = Math.Max(0, Math.Min(x, source.XCount - 1));
            y = Math.Max(0, Math.Min(y, source.YCount - 1));
            width = Math.Max(1, Math.Min(width, source.XCount - x));
            height = Math.Max(1, Math.Min(height, source.YCount - y));

            return source.Crop(x, y, width, height, progress, cancellationToken);
        }

        /// <summary>
        /// Creates a centered crop of specified dimensions.
        /// </summary>
        /// <typeparam name="T">The data type of matrix elements.</typeparam>
        /// <param name="source">The source MatrixData to crop from.</param>
        /// <param name="width">The width of the centered crop.</param>
        /// <param name="height">The height of the centered crop.</param>
        /// <param name="progress">Optional progress reporter; see <see cref="Crop{T}"/> for the protocol.</param>
        /// <param name="cancellationToken">Cancels the operation. Checked once per frame.</param>
        /// <returns>A new MatrixData instance containing the centered crop.</returns>
        /// <exception cref="ArgumentException">
        /// Thrown if requested dimensions exceed source dimensions.
        /// </exception>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is signalled.</exception>
        public static MatrixData<T> CropCenter<T>(this MatrixData<T> source, int width, int height,
            IProgress<int>? progress = null, CancellationToken cancellationToken = default)
            where T : unmanaged
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            if (width > source.XCount || height > source.YCount)
                throw new ArgumentException(
                    $"Crop dimensions ({width}x{height}) exceed source dimensions ({source.XCount}x{source.YCount})");

            int x = (source.XCount - width) / 2;
            int y = (source.YCount - height) / 2;

            return source.Crop(x, y, width, height, progress, cancellationToken);
        }
    }

}
