using Avalonia.Threading;
using MxPlot.Core;
using MxPlot.Core.IO;
using MxPlot.Core.Processing;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Controls
{
    // The YZ section of file-backed data whose volume does not fit the frame cache. One column of every frame
    // touches practically every page of the file, so a complete section costs a read of the whole volume. It is
    // therefore read in passes (see IProgressiveSlice) and shown after each one. The neighboring columns come with the
    // same read, so a block of them is read and kept: X can move inside it without reading again, even while the passes
    // are still running. The read is abandoned when X leaves the block.
    // It runs beside UpdateSlicesAsync rather than inside it, so that the XZ section never waits for it.
    // All fields are UI-thread only.
    public sealed partial class OrthogonalViewController
    {
        // A coarse pass is held back until this long after the start, and not shown at all if a finer one is complete by
        // then: when the file is in the OS cache the whole section takes a few tens of milliseconds, and coarse pictures in
        // between would only flicker.
        private static readonly TimeSpan s_minTimeBeforePartial = TimeSpan.FromMilliseconds(30);

        private const int MaxYZBlockColumns = 64;
        private const long MaxYZBlockBytes = 512L << 20;   // for all channels together

        private IProgressiveSlice? _yzBlock;           // the columns read last, or being read
        private int[]? _yzBlockPosition;               // where the other axes were for it
        private bool _yzBlockStale;                    // the data or its scale changed since
        private CancellationTokenSource? _yzReadCts;   // non-null while a read is in flight
        private bool _yzReadShown;                     // that read has put something on screen
        private bool _yzReadPending;                   // a section outside the block that is being read is wanted
        private int _yzReadId;                         // identifies the block whose results are still wanted
        private IMatrixData? _partialYZ;               // section on screen whose rows are not all read yet

        /// <summary>
        /// True while <paramref name="view"/> shows a section that is still being read, so that part of its rows are
        /// copies of their neighbors. Values must not be derived from it; see <see cref="SectionCompleted"/>.
        /// </summary>
        internal bool ShowsPartialSection(MxView view)
            => view.MatrixData is { } shown && (ReferenceEquals(shown, _partialYZ) || ReferenceEquals(shown, _partialXZ));

        /// <summary>
        /// Raised when a section that was shown partially (see <see cref="ShowsPartialSection"/>) has become complete in
        /// place. <see cref="MxView.MatrixDataChanged"/> does not fire then, because the view keeps the same instance.
        /// </summary>
        internal event EventHandler<MxView>? SectionCompleted;

        // A Composite section needs the volume of every channel, so all of them have to fit the cache together.
        private bool ReadsYZInPasses()
            => _data != null && !_isExporting && _yzProjectionMode == null
            && _data.GetDiagnosticCacheableList() is IMmfFrameList and ICacheableFrameList cacheable
            && _data.Axes.FindAxis(_axisName) is { } axis
            && cacheable.CacheCapacity < (long)axis.Count * (_compositeActive ? _compositeChannelCount : 1);

        // Shows the section at the current X, from the block already held if X is inside it. Otherwise a new block is
        // read around X. A read in flight for another place is given up as soon as it has shown its first picture:
        // moving X continuously thus keeps updating.
        private void RequestYZInPasses()
        {
            if (_yzBlock is { } held && IsYZBlockCurrent() && held.TryMoveTo(_currentIX))
            {
                _yzReadPending = false;
                if (held.ReadStep > 0) ShowYZPass(_yzReadId, held);
                return;
            }

            if (_yzReadCts != null)
            {
                _yzReadPending = true;
                if (_yzReadShown) _yzReadCts.Cancel();
                return;
            }

            _yzBlock = null; // before the next one is allocated
            _yzReadPending = false;
            try
            {
                _yzBlock = CreateYZBlock(_data!);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OrthogonalViewController] YZ block could not be created: {ex.Message}");
                _panel.RightView.IsBusy = false;
                return;
            }
            _yzReadId++;
            StartYZRead(_yzBlock);
        }

        private IProgressiveSlice CreateYZBlock(IMatrixData data)
        {
            int channels = _compositeActive ? _compositeChannelCount : 1;
            long columnBytes = (long)data.YCount * data.Axes.FindAxis(_axisName)!.Count * data.ElementSize * channels;
            long budget = Math.Min(MaxYZBlockBytes, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 16);
            int columns = (int)Math.Clamp(budget / Math.Max(1, columnBytes), 1, MaxYZBlockColumns);

            _yzBlockPosition = data.Dimensions.GetAxisIndices();
            _yzBlockStale = false;
            _yzDepth = data.Axes.FindAxis(_axisName)!.Count;
            return _compositeActive
                ? new CompositeProgressiveSlice(data, _compositeAxisDimIndex, channels, _currentIX, _axisName, _yzBlockPosition, columns)
                : data.Apply(new ProgressiveSliceOperation(ViewFrom.X, _currentIX, _axisName, _yzBlockPosition, columns));
        }

        // The block was read at the position the other axes have now, and nothing in the data has changed since.
        private bool IsYZBlockCurrent()
            => !_yzBlockStale && _yzBlockPosition != null
            && OnlyFrozenAxisDiffers(_data!.Dimensions.GetAxisIndices(), _yzBlockPosition);

        // Reads the passes that are left of the block.
        private void StartYZRead(IProgressiveSlice slice)
        {
            int id = _yzReadId;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _yzReadCts = cts;
            _yzReadShown = slice.ReadStep > 0;
            _panel.RightView.IsBusy = true;
            _yzQuarterClock = null;
            StartProgressTimer();

            var token = cts.Token;
            Task.Run(() =>
            {
                bool failed = false;
                try
                {
                    var clock = Stopwatch.StartNew();
                    while (slice.ReadPass(token))
                    {
                        int step = slice.ReadStep;
                        var wait = s_minTimeBeforePartial - clock.Elapsed;
                        if (step == 1 || wait <= TimeSpan.Zero)
                            Dispatcher.UIThread.Post(() => ShowYZPass(id, slice));
                        else
                            _ = Task.Delay(wait).ContinueWith(_ =>
                            {
                                if (slice.ReadStep == step) Dispatcher.UIThread.Post(() => ShowYZPass(id, slice));
                            }, TaskScheduler.Default);
                    }
                }
                catch (Exception ex)
                {
                    // E.g. the data was disposed during the read. What is on screen keeps its label.
                    Debug.WriteLine($"[OrthogonalViewController] YZ read failed: {ex.Message}");
                    failed = true;
                }
                if (_lifetimeCts.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() => EndYZRead(id, failed));
            });
        }

        private void ShowYZPass(int id, IProgressiveSlice slice)
        {
            if (id != _yzReadId || _lifetimeCts.IsCancellationRequested) return;

            var view = _panel.RightView;
            bool alreadyOnScreen = ReferenceEquals(view.MatrixData, slice.Result);
            if (alreadyOnScreen && _partialYZ == null) return; // an earlier post already committed the last pass
            int step = slice.CommitPass();
            bool complete = step == 1;

            if (alreadyOnScreen)
            {
                view.Refresh();
            }
            else
            {
                // Before the view gets the data: its MatrixDataChanged handlers ask ShowsPartialSection.
                _partialYZ = complete ? null : slice.Result;
                ShowNewSection(view, slice.Result);
            }

            if (complete)
            {
                _partialYZ = null;
                view.PartialContentLabel = null;
                if (alreadyOnScreen) SectionCompleted?.Invoke(this, view);
            }
            else
            {
                if (step <= QuarterStep) _yzQuarterClock ??= Stopwatch.StartNew();
                view.PartialContentLabel = PartialLabel(step, _yzQuarterClock, slice.FramesRead, _yzDepth);
            }

            _yzReadShown = true;
            if (_yzReadPending) _yzReadCts?.Cancel();
        }

        private void ShowNewSection(MxView view, IMatrixData section)
        {
            bool first = view.MatrixData == null;
            // Assigning new data fits the view again; the depth axis is not shared with the main view, so
            // SyncSidesFromMain does not bring its position back.
            bool right = ReferenceEquals(view, _panel.RightView);
            double savedTransX = view.RawTransX;
            double savedTransY = view.RawTransY;

            _isSyncing = true;
            ApplyCompositeViewState(view, _compositeActive, _compositeChannelCount, _compositeRecipes, _compositeBlendMode);
            view.SetMatrixDataInternal(section);
            SyncSidesFromMain();
            if (!first)
                view.ApplyZoomAndTrans(view.Zoom, right ? savedTransX : view.RawTransX, right ? view.RawTransY : savedTransY);
            if (!_panel.BottomView.IsAxisIndicatorDragging && !view.IsAxisIndicatorDragging)
                view.ScrollToAxisIndicator();
            _isSyncing = false;
        }

        private void EndYZRead(int id, bool failed)
        {
            if (id != _yzReadId || _yzReadCts == null) return;
            _yzReadCts.Dispose();
            _yzReadCts = null;
            if (failed) _yzBlock = null;

            if (!ReadsYZInPasses())
            {
                DropYZRead();
                _panel.RightView.IsBusy = false;
            }
            else if (_yzReadPending)
            {
                RequestYZInPasses();
            }
            else if (_yzBlock is { ReadStep: not 1 } unfinished)
            {
                // It was given up for a place outside the block, but X has come back since.
                StartYZRead(unfinished);
            }
            else
            {
                _panel.RightView.IsBusy = false;
            }
        }

        // Releases the block and abandons the read in flight, whose results are not wanted any more in any form.
        private void DropYZRead()
        {
            // The id must stay when there is nothing to drop: UpdateSlicesAsync tells its own stale results by it.
            if (_yzReadCts == null && _yzBlock == null) return;
            _yzBlock = null;
            _yzBlockPosition = null;
            _yzReadPending = false;
            _yzReadId++;
            if (_yzReadCts == null) return;
            _yzReadCts.Cancel();
            _yzReadCts.Dispose();
            _yzReadCts = null;
            _panel.RightView.IsBusy = false;
        }

        // The YZ sections of all channels, advanced together: a pass is complete when every channel has read it, so
        // that the blend never mixes channels of different coarseness for longer than one commit.
        private sealed class CompositeProgressiveSlice : IProgressiveSlice
        {
            private readonly IProgressiveSlice[] _channels;

            private readonly IMatrixData _source;
            private readonly int _channelAxisDimIndex;

            public CompositeProgressiveSlice(IMatrixData data, int channelAxisDimIndex, int channelCount, int ix, string axisName,
                int[] position, int columns)
            {
                _source = data;
                _channelAxisDimIndex = channelAxisDimIndex;
                _channels = new IProgressiveSlice[channelCount];
                for (int c = 0; c < channelCount; c++)
                {
                    var bi = (int[])position.Clone();
                    bi[channelAxisDimIndex] = c;
                    _channels[c] = data.Apply(new ProgressiveSliceOperation(ViewFrom.X, ix, axisName, bi, columns));
                }
                Result = Merge();
            }

            public CompositeProgressiveSlice(IProgressiveSlice[] channels, IMatrixData data, int channelAxisDimIndex)
            {
                _source = data;
                _channelAxisDimIndex = channelAxisDimIndex;
                _channels = channels;
                Result = Merge();
            }

            // Shares the frame arrays of the channel results, so committing a channel fills this one too.
            private IMatrixData Merge()
                => MergeChannelComposite(_source, _channelAxisDimIndex, _channels.Select(c => c.Result).ToArray());

            public IMatrixData Result { get; private set; }

            public bool TryMoveTo(int index)
            {
                var before = _channels[0].Result;
                foreach (var channel in _channels)
                {
                    if (!channel.TryMoveTo(index)) return false; // the first one already: all hold the same columns
                }
                if (!ReferenceEquals(before, _channels[0].Result)) Result = Merge();
                return true;
            }

            public int ReadStep => Coarsest(_channels.Select(c => c.ReadStep));

            // Per channel, so that it compares to the depth like that of a single section.
            public int FramesRead => _channels.Sum(c => c.FramesRead) / _channels.Length;

            public bool FramesCached => _channels.All(c => c.FramesCached);

            public bool ReadPass(CancellationToken cancellationToken = default)
            {
                int current = ReadStep;
                if (current == 1) return false;
                foreach (var channel in _channels)
                {
                    // A channel that is ahead was read before an earlier call was cancelled.
                    if (channel.ReadStep == current && !channel.ReadPass(cancellationToken)) return false;
                }
                return true;
            }

            public int CommitPass()
            {
                if (ReadStep == 0) return 0;
                int step = Coarsest(_channels.Select(c => c.CommitPass()).ToArray());
                // The value ranges are cached per instance, not only per frame array.
                for (int c = 0; c < _channels.Length; c++) Result.Invalidate(c);
                return step;
            }

            // 0 (nothing read yet) counts as the coarsest.
            private static int Coarsest(System.Collections.Generic.IEnumerable<int> steps)
            {
                int coarsest = 1;
                foreach (int step in steps)
                {
                    if (step == 0) return 0;
                    coarsest = Math.Max(coarsest, step);
                }
                return coarsest;
            }
        }
    }
}
