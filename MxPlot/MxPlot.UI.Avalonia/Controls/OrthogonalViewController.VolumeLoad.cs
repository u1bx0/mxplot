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
    // The first sections of memory-mapped data whose volume fits the frame cache. Every frame has to be read once,
    // which takes a while for a large file. The frames are therefore read in the pass order of IProgressiveSlice and
    // kept in the cache; after each pass both sections are built from what is there and shown, at the position the
    // crosshair has by then. A projection needs every frame and is computed when the load has ended.
    // Also here: the progress text of this and of the YZ read in passes.
    // All fields are UI-thread only.
    public sealed partial class OrthogonalViewController
    {
        // From this pass on, a percentage replaces the pass label if the rest takes longer than ProgressDelay.
        private const int QuarterStep = 4;

        internal TimeSpan ProgressDelay = TimeSpan.FromSeconds(1);

        private IProgressiveSlice[]? _loadDrivers;  // one per channel; they read the frames into the cache
        private int[]? _loadPosition;               // where the other axes were for them
        private bool _loadDone;                     // that volume has been read completely
        private CancellationTokenSource? _loadCts;  // non-null while loading
        private int _loadId;                        // identifies the load whose results are still wanted
        private int _loadStep;                      // spacing of the frames every channel has read; 0 before the first pass
        private IProgressiveSlice? _loadXZ;         // sections built from the frames read so far
        private IProgressiveSlice? _loadYZ;
        private IMatrixData? _partialXZ;            // section on screen whose rows are not all read yet
        private Stopwatch? _loadClock;
        private Stopwatch? _loadQuarterClock;
        private Stopwatch? _yzQuarterClock;
        private int _yzDepth;
        private DispatcherTimer? _progressTimer;

        private int LoadChannelCount => _compositeActive ? _compositeChannelCount : 1;

        // True when the sections are to be shown by a volume load: the data is memory-mapped, the cache can hold the
        // volume, and it does not hold all of it yet.
        private bool NeedsVolumeLoad()
        {
            if (_data is not { } data || _isExporting
                || data.GetDiagnosticCacheableList() is not (IMmfFrameList and ICacheableFrameList cacheable)
                || data.Axes.FindAxis(_axisName) is not { } axis
                || cacheable.CacheCapacity < (long)axis.Count * LoadChannelCount)
                return false;

            // Projections held already need nothing from the frames.
            if (_xzProjectionMode != null && _xzProjectionCache != null && _yzProjectionMode != null && _yzProjectionCache != null)
                return false;

            if (_loadDrivers == null || _loadDrivers.Length != LoadChannelCount
                || !OnlyFrozenAxisDiffers(data.Dimensions.GetAxisIndices(), _loadPosition!))
            {
                DropVolumeLoad();
                _loadPosition = data.Dimensions.GetAxisIndices();
                _loadDrivers = Enumerable.Range(0, LoadChannelCount).Select(c => CreateLoadSlice(data, ViewFrom.Y, 0, c)).ToArray();
                _loadDone = _loadDrivers.All(d => d.FramesCached);
            }
            return !_loadDone;
        }

        private IProgressiveSlice CreateLoadSlice(IMatrixData data, ViewFrom from, int index, int channel)
        {
            var position = (int[])_loadPosition!.Clone();
            if (_compositeActive) position[_compositeAxisDimIndex] = channel;
            return data.Apply(new ProgressiveSliceOperation(from, index, _axisName, position, KeepFrames: true));
        }

        // Starts the load, or while it runs, shows the sections at the current crosshair position.
        private void RequestVolumeLoad()
        {
            if (_loadCts != null)
            {
                ShowLoadedSections();
                return;
            }

            var drivers = _loadDrivers!;
            int id = ++_loadId;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _loadCts = cts;
            _loadStep = 0;
            _loadClock = Stopwatch.StartNew();
            _loadQuarterClock = null;
            _panel.BottomView.IsBusy = true;
            _panel.RightView.IsBusy = true;
            StartProgressTimer();

            var token = cts.Token;
            Task.Run(() =>
            {
                bool failed = false;
                try
                {
                    var clock = Stopwatch.StartNew();
                    int step = 0;
                    while (step != 1)
                    {
                        foreach (var driver in drivers)
                        {
                            if (!driver.ReadPass(token)) return;
                        }
                        step = drivers[0].ReadStep;
                        if (step == 1) break;

                        int reached = step;
                        var wait = s_minTimeBeforePartial - clock.Elapsed;
                        if (wait <= TimeSpan.Zero)
                            Dispatcher.UIThread.Post(() => ShowLoadPass(id, reached));
                        else
                            _ = Task.Delay(wait).ContinueWith(_ => Dispatcher.UIThread.Post(() => ShowLoadPass(id, reached)), TaskScheduler.Default);
                    }
                }
                catch (Exception ex)
                {
                    // E.g. the data was disposed during the read.
                    Debug.WriteLine($"[OrthogonalViewController] volume load failed: {ex.Message}");
                    failed = true;
                }
                if (_lifetimeCts.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() => EndVolumeLoad(id, failed));
            });
        }

        private void ShowLoadPass(int id, int step)
        {
            // A delayed post may arrive after a finer pass, or after the end.
            if (id != _loadId || _loadCts == null || (_loadStep != 0 && step >= _loadStep)
                || _lifetimeCts.IsCancellationRequested) return;
            _loadStep = step;
            if (step <= QuarterStep) _loadQuarterClock ??= Stopwatch.StartNew();
            ShowLoadedSections();
        }

        private void ShowLoadedSections()
        {
            if (_loadStep == 0) return;
            try
            {
                if (_xzProjectionMode == null)
                    _partialXZ = ShowLoadedSection(_panel.BottomView, ref _loadXZ, ViewFrom.Y, _currentIY, _partialXZ);
                if (_yzProjectionMode == null)
                    _partialYZ = ShowLoadedSection(_panel.RightView, ref _loadYZ, ViewFrom.X, _currentIX, _partialYZ);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OrthogonalViewController] section could not be shown: {ex.Message}");
            }
        }

        // Returns what is to be remembered as partial: the section shown, or null once it is complete.
        private IMatrixData? ShowLoadedSection(MxView view, ref IProgressiveSlice? slice, ViewFrom from, int index, IMatrixData? partial)
        {
            var data = _data!;
            if (slice == null || !slice.TryMoveTo(index))
            {
                slice = _compositeActive
                    ? new CompositeProgressiveSlice(Enumerable.Range(0, LoadChannelCount)
                        .Select(c => CreateLoadSlice(data, from, index, c)).ToArray(), data, _compositeAxisDimIndex)
                    : CreateLoadSlice(data, from, index, 0);
            }

            // Only up to the pass the load has finished, so that everything comes from the cache.
            while (slice.ReadStep == 0 || slice.ReadStep > _loadStep)
            {
                if (!slice.ReadPass()) break;
            }

            bool alreadyOnScreen = ReferenceEquals(view.MatrixData, slice.Result);
            if (alreadyOnScreen && partial == null) return null;
            bool complete = slice.CommitPass() == 1;
            var shownPartial = complete ? null : slice.Result;

            if (alreadyOnScreen)
            {
                view.Refresh();
            }
            else
            {
                // Before the view gets the data: its MatrixDataChanged handlers ask ShowsPartialSection.
                if (from == ViewFrom.Y) _partialXZ = shownPartial;
                else _partialYZ = shownPartial;
                ShowNewSection(view, slice.Result);
            }

            view.PartialContentLabel = complete ? null : LoadLabel();
            if (complete && alreadyOnScreen)
            {
                if (from == ViewFrom.Y) _partialXZ = null;
                else _partialYZ = null;
                SectionCompleted?.Invoke(this, view);
            }
            return shownPartial;
        }

        private void EndVolumeLoad(int id, bool failed)
        {
            if (id != _loadId || _loadCts == null) return;
            _loadCts.Dispose();
            _loadCts = null;

            if (!failed)
            {
                _loadDone = true;
                _loadStep = 1;
                ShowLoadedSections();
            }
            _loadXZ = _loadYZ = null;
            _panel.BottomView.IsBusy = false;
            _panel.RightView.IsBusy = false;

            if (!failed && (_xzProjectionMode != null || _yzProjectionMode != null))
            {
                _panel.BottomView.PartialContentLabel = _xzProjectionMode != null ? null : _panel.BottomView.PartialContentLabel;
                _panel.RightView.PartialContentLabel = _yzProjectionMode != null ? null : _panel.RightView.PartialContentLabel;
                UpdateSlicesAsync(xChanged: false, yChanged: false);
            }
        }

        // Abandons the load and forgets its volume. The frames read stay cached.
        private void DropVolumeLoad()
        {
            _loadDrivers = null;
            _loadPosition = null;
            _loadDone = false;
            _loadXZ = _loadYZ = null;
            if (_loadCts == null) return;
            _loadId++;
            _loadCts.Cancel();
            _loadCts.Dispose();
            _loadCts = null;
            _panel.BottomView.IsBusy = false;
            _panel.RightView.IsBusy = false;
        }

        // ── Progress text ─────────────────────────────────────────────────────

        private string PartialLabel(int step, Stopwatch? quarterClock, int framesRead, int depth)
            => step <= QuarterStep && quarterClock?.Elapsed >= ProgressDelay
                ? Percent(framesRead, depth)
                : $"1/{step}";

        private static string Percent(int read, int total) => $"{Math.Min(99, read * 100L / Math.Max(1, total))}%";

        private int LoadFramesRead => _loadDrivers!.Sum(d => d.FramesRead);
        private int LoadFramesTotal => _data!.Axes.FindAxis(_axisName)!.Count * _loadDrivers!.Length;

        private string LoadLabel() => PartialLabel(_loadStep, _loadQuarterClock, LoadFramesRead, LoadFramesTotal);

        private void StartProgressTimer()
        {
            if (_progressTimer == null)
            {
                _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _progressTimer.Tick += (_, _) => UpdateProgressText();
            }
            _progressTimer.Start();
        }

        internal void UpdateProgressText()
        {
            if ((_loadCts == null && _yzReadCts == null) || _lifetimeCts.IsCancellationRequested || _data == null)
            {
                _progressTimer?.Stop();
                return;
            }

            if (_loadCts != null)
            {
                Apply(_panel.BottomView, _xzProjectionMode != null, _partialXZ);
                Apply(_panel.RightView, _yzProjectionMode != null, _partialYZ);
            }
            else if (_yzBlock is { ReadStep: > 1 } block && ShowsPartialSection(_panel.RightView))
            {
                _panel.RightView.PartialContentLabel = PartialLabel(block.ReadStep, _yzQuarterClock, block.FramesRead, _yzDepth);
            }

            // A projection has no coarse picture: the percentage is all there is to show.
            void Apply(MxView view, bool projection, IMatrixData? partial)
            {
                if (projection)
                {
                    if (_loadClock?.Elapsed >= ProgressDelay)
                        view.PartialContentLabel = Percent(LoadFramesRead, LoadFramesTotal);
                }
                else if (partial != null && ReferenceEquals(view.MatrixData, partial))
                {
                    view.PartialContentLabel = LoadLabel();
                }
            }
        }
    }
}
