using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MxPlot.Core;
using MxPlot.Core.IO;
using MxPlot.Core.Utils;
using MxPlot.UI.Avalonia.Tools;
using MxPlot.UI.Avalonia.Controls;
using MxPlot.UI.Avalonia.Helpers;
using MxPlot.UI.Avalonia.Plugins;
using MxPlot.UI.Avalonia.Utils;
using MxPlot.UI.Avalonia.ViewModels;
using MxPlot.UI.Avalonia.Rendering;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>
    /// Standalone window that displays <see cref="IMatrixData"/> via <see cref="MxView"/>.
    /// Usage: <c>new MatrixPlotter { DataContext = MatrixPlotterViewModel.Create(data, lut) }.Show();</c>
    /// </summary>
    public partial class MatrixPlotter : Window
    {
        private MxView _view;
        private LutSelector _lutSelector;
        private StackPanel _trackerPanel;
        private OrthogonalPanel _orthoPanel;
        private OrthogonalViewController _orthoController;

        // For managing the ActiveIndexChanged subscription across MatrixData swaps
        private IMatrixData? _currentData;
        private EventHandler? _activeIndexHandler;
        private EventHandler? _dataScaleChangedHandler;

        // Per-axis Sync-broadcast subscriptions (Axis.IndexChanged/ScaleChanged), keyed by the
        // Axis instance itself rather than re-derived from _currentData.Axes at teardown time,
        // since DefineDimensions can swap Axis instances out from under a live MatrixData.
        private readonly Dictionary<Axis, (EventHandler IndexHandler, EventHandler ScaleHandler)> _axisSyncHandlers = new();

        // ── Overlay axis context ─────────────────────────────────────────────

        /// <summary>
        /// The plotter whose axis positions overlay text tokens (<c>{N:p}</c> / <c>{N:i}</c>) should
        /// read, when this window's own data has no axes of its own.
        /// Set by the XY-projection window's owner; <c>null</c> for ordinary windows.
        /// </summary>
        /// <remarks>
        /// This is deliberately narrow: it feeds exactly one binding in
        /// <c>MatrixPlotter.Overlays.cs</c> and never influences menus, export, or frame counts.
        /// </remarks>
        internal MatrixPlotter? OverlayAxisSource { get; set; }

        /// <summary>
        /// Updates the projection data displayed by this window without triggering a full
        /// <see cref="SetMatrixData"/> re-initialization.  Intended for XY-projection child
        /// windows whose <see cref="IMatrixData"/> instance changes on every parent frame
        /// navigation but whose overlay state (line profiles, ROI, statistics) must survive.
        /// Updates <see cref="_view"/> and <see cref="_currentData"/>, then refreshes all
        /// derived state (overlay analysis, histograms, the Scale tab).
        /// </summary>
        internal void UpdateProjectionData(IMatrixData data)
        {
            var previous = _view.MatrixData;
            if (!HasSameAxisLayout(previous, data))
            {
                // The chrome is bound to axes that are about to stop existing (an AxisTracker holds
                // its Axis and subscribes to it), so the lightweight path below is not available:
                // leaving a tracker behind for a vanished axis is what made the XY-projection window
                // throw when the parent left Composite and its payload collapsed to a single frame.
                // Without the Initializing scope this reaches the full SetMatrixData, which rebuilds
                // the trackers from the new layout.
                _view.SetMatrixDataInternal(data);
                RaiseRefreshed();
                return;
            }

            // Same layout, new payload object. Hand the window's own Axis instances to it rather
            // than adopting the freshly built clones: the trackers, the orthogonal controller and
            // EnterCompositeMode's ReferenceEquals lookup all hold those instances, and every one of
            // them would be pointing at a dead axis from here on. That is what made the projection
            // window's "back to Composite" silently do nothing once the parent's Time axis had been
            // stepped even once - EnterCompositeMode could no longer find the tracker's axis in the
            // live data. Carrying the instances also carries their Index, i.e. where in the stack
            // the window is looking - in LUT mode over a Composite payload, the selected channel.
            if (previous != null)
            {
                var axes = previous.Dimensions.Axes.ToArray();
                if (axes.Length > 0)
                {
                    int position = _view.FrameIndex;
                    data.DefineDimensions(axes);
                    // The outgoing structure is still subscribed to those same axes, and through
                    // them would keep the whole previous payload (frame buffers included) alive.
                    previous.Dimensions.Dispose();
                    // DefineDimensions wires the axes up but does not push their positions back into
                    // ActiveIndex, which the new payload still has at 0.
                    data.ActiveIndex = position;
                }
                else if (previous.FrameCount == data.FrameCount)
                {
                    data.ActiveIndex = _view.FrameIndex;
                }
            }

            // _activeIndexHandler was subscribed (in SetMatrixData) to the outgoing payload's own
            // ActiveIndexChanged, not to _currentData -- ActiveIndex/ActiveIndexChanged live per
            // MatrixData<T> instance, and previous.Dimensions was just disposed above, so previous
            // will never raise it again. Move the subscription to the incoming instance so a
            // subsequent AxisTracker drag (which changes an Axis shared into it via DefineDimensions
            // above) still reaches the handler -- otherwise the tracker's slider moves but
            // _view.FrameIndex silently stops following it. Harmless no-op for a single-frame
            // projection (no axes, so SetMatrixData never created a handler to move).
            if (_activeIndexHandler != null)
            {
                if (previous != null) previous.ActiveIndexChanged -= _activeIndexHandler;
                data.ActiveIndexChanged += _activeIndexHandler;
            }

            // The Initializing scope is what makes this lightweight, and it is not optional:
            // assigning MxView.MatrixData raises MxView.MatrixDataChanged, whose handler in
            // WireViewEvents calls the full SetMatrixData unless that scope is held. Without it
            // this method rebuilds the whole window - trackers, menu, range bar - on every call,
            // which both defeats its purpose and makes the chrome flicker under a live feed.
            using (_reentrancy.Begin(GuardContext.Initializing))
                _view.SetMatrixDataInternal(data);

            // _currentData - not _view.MatrixData - is what almost everything outside rendering
            // itself reads (histogram/Composite bookkeeping below, the public MatrixData property
            // that follower recomputes read from). A plain field write has none
            // of the cost the Initializing scope above is avoiding (no event, no rebuild), so there
            // is no reason to leave it stale: doing so left the LUT-mode XY-projection window's
            // histogram pinned to whatever frame was on screen when the window was first opened,
            // since that window's only other _currentData sync (SyncCurrentDataFromView, in
            // ApplyCompositeStateToProjectionWindow) is gated to the Composite-mode branch.
            if (!ReferenceEquals(_currentData, data)) CancelValueRangeScan();
            _currentData = data;
            SubscribeLazySource(data);

            // Derived state that the suppressed re-init used to refresh as a side effect. Same set
            // and same visibility gating as DoRefresh, since this is the other way a window's
            // content changes without its own Refresh running.
            RefreshAllOverlayAnalysis();
            RefreshHistograms();

            // The Scale tab (X/Y pixel counts, min/max, step) is rebuilt from _currentData, which was
            // just updated above - without this, a window whose pixel count changes on every update
            // (a Resample/FFT follower of a resized ROI View, for instance) keeps showing
            // whatever size the tab last had when the hamburger menu was opened, even though the data
            // and the rendered image are already correct. Cheap (a handful of controls) even when the
            // panel is not currently shown, so unlike RefreshHistograms this needs no visibility gate.
            RefreshScaleTab();

            // This window's content just changed, which is all Refreshed claims to mean - and
            // windows live-derived from this one have nothing else to listen to. Without it a
            // filter/log sync opened on an orthogonal Extract window never updates.
            RaiseRefreshed();
        }

        /// <summary>
        /// Re-syncs <see cref="_currentData"/> with <see cref="_view"/>'s <c>MatrixData</c>.
        /// <see cref="UpdateProjectionData"/> now keeps <c>_currentData</c> current on its own, so
        /// callers that already go through it only need this for cases where <c>_view.MatrixData</c>
        /// was assigned some other way (e.g. directly, bypassing <see cref="UpdateProjectionData"/>).
        /// Existing calls right after <see cref="UpdateProjectionData"/> are harmless no-ops kept for
        /// now rather than churned across every call site.
        /// </summary>
        /// <summary>
        /// Whether two payloads describe the same stack shape: the same axes, in the same order,
        /// with the same names and lengths. Anything the window's chrome was built from - the
        /// AxisTrackers, the orthogonal controller, the Composite axis index - stays meaningful
        /// across a swap only while this holds.
        /// </summary>
        internal static bool HasSameAxisLayout(IMatrixData? a, IMatrixData? b)
        {
            if (a == null || b == null) return false;
            if (a.FrameCount != b.FrameCount) return false;

            var left = a.Dimensions.Axes;
            var right = b.Dimensions.Axes;
            if (left.Count != right.Count) return false;

            for (int i = 0; i < left.Count; i++)
            {
                if (left[i].Count != right[i].Count) return false;
                if (!string.Equals(left[i].Name, right[i].Name, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        internal void SyncCurrentDataFromView()
        {
            _currentData = _view.MatrixData;
        }

        private Dictionary<string, AxisTracker> _axisTrackers = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Closes the hamburger menu panel if it is currently open.
        /// Used by sync groups to hide stale Scale tab displays when another window
        /// changes scale settings.
        /// </summary>
        internal void CloseMenuPanelIfOpen()
        {
            if (_menuPanel?.IsVisible == true)
                HideMenuPanel();
        }

        /// <summary>
        /// <c>true</c> while the pointer is over an <see cref="AxisTracker"/> slider, or a drag on one is
        /// in progress (the two can outlive each other: a drag continues past the slider's bounds if the
        /// pointer strays outside them, and a hover continues past a released drag if the pointer never
        /// left). Used to update the drag overlay on index changes while either is true.
        /// </summary>
        private bool _isDraggingAxisTracker;
            

        // Status bar segments
        private TextBlock _dirtyBadge;   // "●" shown when view settings are modified
        private TextBlock _infoText;     // "[float]  11.9 GB"
        private TextBlock _virtualBadge; // "(Mapped)" / "(Cached NN%)" → visible only when virtual
        private TextBlock _zoomText;     // "|  200% [Fit]"
        private TextBlock _noticeText;   // transient info (overlay dimensions, etc.)
        private TextBlock _progressSep;  // "|" separator before progress area
        private TextBlock _progressText; // "Saving… 3/100"
        private ProgressBar _progressBar;
        private Button _progressCancelBtn;       // "✕", visible only while the running operation is cancellable
        private CancellationTokenSource? _progressCts;  // owned by the caller of BeginProgress, not by us

        // ── Deferred progress reveal ──────────────────────────────────────
        // A progress session can open and close faster than anyone can read it, and showing the
        // bar for those is worse than showing nothing: the status bar flickers between the bar and
        // whatever it normally displays. Live capture is the extreme case - every frame dirties
        // the per-frame range cache, so All mode restarts a background value-range scan tens of
        // times a second (see DeferFullValueRangeScan), and each scan finishes in a few tens of
        // milliseconds.
        // So BeginProgress now only *opens a session*; the bar appears once that session has
        // lasted long enough to be worth reading. Anything that must take effect immediately -
        // input blocking, Cancel wiring - still happens in BeginProgress.
        private static readonly TimeSpan ProgressRevealDelay = TimeSpan.FromMilliseconds(300);
        private DispatcherTimer? _progressRevealTimer;
        private bool _progressActive;    // a session is open, revealed or not - "the status bar is taken"
        private bool _progressRevealed;  // the indicator is actually on screen
        private string _progressLabel = string.Empty;
        private int _progressPendingTotal;  // last reported total; 0 = still indeterminate
        private int _progressPendingValue;  // last reported step, replayed if the session is revealed
        private Border _statusBarBorder;         // the input blocker stops above this so Cancel stays clickable
        private Border? _inputBlocker;           // transparent hit-test blocker during blocking operations
        private Action? _inputBlockerCleanup;    // removes the OverlayLayer.PropertyChanged handler
        private CancellationTokenSource? _toastCts;
        private Border _toastPanel;   // overlay toast container
        private TextBlock _toastText; // overlay toast message
        private Border _contentBorder;  // wraps window content for sync border highlight

        // One CacheMonitorWindow per MatrixPlotter
        private CacheMonitorWindow? _cacheMonitorWindow;

        // Drives the "(Cached NN%)" badge while a non-MMF on-demand backend (e.g. TIFF Lazy
        // decode) is still filling its cache in the background -- MMF's "(Mapped)" badge never
        // needs this, since its cache occupancy is not a meaningful progress signal (see
        // ILazyDataSource.IsVirtual's remarks). Started/stopped from UpdateStatusBar as the badge
        // state requires; not running at all is the common case.
        private DispatcherTimer? _cachedBadgeTimer;

        // Backend of _currentData whose IsVirtualChanged this window is subscribed to (null for
        // InMemory data). See SubscribeLazySource.
        private ILazyDataSource? _lazySource;

        // Value range bar + inline settings panel
        private ValueRangeBar _rangeBar;
        internal ValueRangeBar RangeBar => _rangeBar;
        private Button _settingsBtn;
        private Border _lutModeDetails;

        // Mode-swappable header/details containers (RenderingMode.Lut vs .Composite).
        // _headerContainer.Content / _detailsContainer.Content point at either the LUT
        // toolbar/settings-panel (_lutHeaderRow / _settingsPanel, built once and never
        // mutated) or the Composite header/panel (see MatrixPlotter.Composite.cs).
        private ContentControl? _headerContainer;
        private ContentControl? _detailsContainer;
        private Control? _lutHeaderRow;
        private ToggleButton? _invertLutChk;
        private NumericUpDown? _levelNud;
        private HistogramPlotControl? _histogramPlot;
        // Separate from MatrixPlotter.Composite.cs's own composite-histogram pair: LUT and
        // Composite histograms run independently and must not gate each other (e.g. a stale
        // _lutModeDetails.IsVisible flag from a prior LUT-mode session could otherwise have one
        // mode's request affect the other's in-flight run; see EnterCompositeMode's IsVisible reset).
        // See UpdateHistogram's own doc comment for the dirty/running coalescing loop these drive.
        private bool _lutHistogramDirty;
        private bool _lutHistogramRunning;

        // Hamburger menu panel (OverlayLayer — renders inside the window's Skia surface
        // so alpha transparency correctly shows the underlying view content)
        private Border? _menuPanel;
        private Border? _zoomFlyout;
        private Border? _groupsFlyout;
        private Func<IEnumerable<Action<bool>>>? _groupsFlyoutExpanders;
        private Button? _hamburgerBtn;
        private StackPanel? _scaleTabBody;  // info tab content, rebuilt on SetMatrixData()
        private ListBox? _metaKeyList;
        private TextBox? _metaValueBox;
        private TextBox? _metaNewKeyBox;
        private Button? _metaCopyBtn;
        private Button? _metaSaveBtn;
        private CancellationTokenSource? _metaLoadCts;
        private string? _metaRawValue;
        private string? _metaDisplayedValue; // text currently shown; used to detect edits
        private string? _metaPreviousKey;    // last successfully loaded key; used for dirty-check on switch
        //private bool _metaSwitchGuard;    // prevents re-entrant SelectionChanged during programmatic revert -> Changed to _reentrancy

        // Linked plotter support
        private readonly List<MatrixPlotter> _linkedChildren = [];

        /// <summary>
        /// Re-entrancy guard for <see cref="Refresh"/> and <see cref="RaiseRefreshed"/>.
        /// Set to <c>true</c> for the duration of a refresh cycle to prevent overlapping
        /// invocations from the UI thread (e.g. bidirectional link callbacks).
        /// <para>
        /// Declared <c>volatile</c> for cross-thread visibility. Background callers always
        /// marshal via <see cref="Avalonia.Threading.Dispatcher.Post"/>, so no lock is needed.
        /// In the unlikely event of a race, the worst outcome is a redundant redraw.
        /// </para>
        /// </summary>
        private volatile bool _isRefreshing;

        /// <summary>
        /// Throttle interval (ms) for the histogram recompute inside <see cref="Refresh"/> - see
        /// <see cref="_histogramThrottle"/>.
        /// </summary>
        private const long HistogramThrottleMs = 200;

        /// <summary>
        /// Gates how often <see cref="Refresh"/> kicks off <see cref="UpdateHistogram"/> /
        /// <see cref="UpdateCompositeHistograms"/>. Started eagerly so the very first Refresh call
        /// is never throttled (elapsed time already exceeds <see cref="HistogramThrottleMs"/> by
        /// the time any real Refresh happens).
        /// </summary>
        private readonly Stopwatch _histogramThrottle = Stopwatch.StartNew();

        // File session state
        [Flags]
        private enum DirtyFlags
        {
            None = 0,
            Lut = 1 << 0,
            Vr = 1 << 1,
            Scale = 1 << 2,
            Overlay = 1 << 3,
            Data = 1 << 4,
            /// <summary>
            /// Composite rendering state: the rendering mode itself plus the blend recipes,
            /// range scope and per-channel range modes. Never set while Composite mode has not
            /// been used, so LUT-only sessions behave exactly as before.
            /// </summary>
            Composite = 1 << 5,
        }
        private DirtyFlags _dirty;
        private bool _neverSaved;        // true when data has no SourcePath and has never been saved
        private bool _isSecondaryWindow; // true for linked derivative views (MIP, projection, linked filter) — no independent save needed
        //private bool _initializingData;  // true during SetMatrixData; suppresses LUT/VR dirty signals

        // SourcePath is owned by MatrixPlotterViewModel (MatrixData and SourcePath are a pair).
        // This property provides transparent read/write access without scattering null-checks.
        // When no ViewModel is present (VM-less usage), get returns null and set is a no-op —
        // which is correct: no VM means no file association.
        private string? SourcePath
        {
            get => (DataContext as MatrixPlotterViewModel)?.SourcePath;
            set
            {
                if (DataContext is MatrixPlotterViewModel vm)
                    vm.SourcePath = value;
                else
                    Debug.WriteLine("[MatrixPlotter.SourcePath] Warning: no ViewModel; ignoring set to " + value);
            }
        }

        // ── LUT/VR revert state ─────────────────────────────────────────────
        private Button? _lutVrRevertBtn;

        /// <summary>
        /// Composite-mode half of <see cref="RenderSnapshot"/>. Captured only while Composite mode
        /// is active, so it is <c>null</c> whenever the snapshot was taken in LUT mode.
        /// </summary>
        private sealed record CompositeSnapshot(
            CompositeRangeScope Scope,
            ValueRangeMode GlobalMode,
            Rendering.BlendMode Blend,
            Rendering.BlendRecipe[] Recipes,
            ValueRangeMode[] ChannelModes,
            string AxisName);

        /// <summary>
        /// Immutable snapshot of the whole display state — rendering mode, LUT, value range and
        /// (when active) the Composite settings — captured when data is loaded or last saved.
        /// <para>
        /// <see cref="Mode"/> is what makes "which mode does this file open in?" and "revert to the
        /// initial settings" the same question: reverting restores the mode the file was saved in,
        /// which is exactly what <c>mxplot.render.mode</c> persists.
        /// </para>
        /// </summary>
        private sealed record RenderSnapshot(
            string LutName, int LutLevel, bool Inverted,
            ValueRangeMode VrMode, double VrMin, double VrMax,
            Rendering.RenderingMode Mode,
            CompositeSnapshot? Composite);
        private RenderSnapshot? _renderSnapshot;

        // ── Scale/Axis revert state ─────────────────────────────────────────
        private Button? _scaleRevertBtn;
        private CheckBox? _squarePixelsCheck;
        private Button? _syncScalesBtn;

        /// <summary>
        /// Snapshot of X/Y scale and per-axis scale/unit captured when data is loaded or last saved.
        /// <paramref name="Tags"/> is the <see cref="TaggedAxis"/> element names (channel names) when
        /// the axis carries them, else <c>null</c> — a plain axis has none. Renaming a channel from
        /// the Composite panel edits those tags, so they have to be part of the revert state.
        /// </summary>
        private sealed record AxisSnapshot(double Min, double Max, string Unit, string Name, string[]? Tags, bool IsIndexBased);
        private sealed record ScaleSnapshot(
            double XMin, double XMax, string XUnit,
            double YMin, double YMax, string YUnit,
            AxisSnapshot[] Axes);
        private ScaleSnapshot? _scaleSnapshot;

        // ── Scale precision (for Info tab display and edit comparison) ──────
        private int _scaleValuePrecision = 5;
        private int _scaleStepPrecision = 4;

        /// <summary>
        /// Precision (significant digits) for displaying and comparing Min/Max/Range values
        /// in the Scale/Info tab. Default is 5 (equivalent to "G5").
        /// Valid range is 1–15; out-of-range values are clamped automatically.
        /// </summary>
        public int ScaleValuePrecision
        {
            get => _scaleValuePrecision;
            set => _scaleValuePrecision = Math.Clamp(value, 1, 15);
        }

        /// <summary>
        /// Precision (significant digits) for displaying and comparing Step values
        /// in the Scale/Info tab. Default is 4 (equivalent to "G4").
        /// Valid range is 1–15; out-of-range values are clamped automatically.
        /// </summary>
        public int ScaleStepPrecision
        {
            get => _scaleStepPrecision;
            set => _scaleStepPrecision = Math.Clamp(value, 1, 15);
        }

        // Crop undo state (Replace mode only; single-level)
        private IMatrixData? _cropUndoData;
        private DirtyFlags _cropUndoDirty;
        private string? _cropUndoTitle;
        private RenderSnapshot? _cropUndoRenderSnapshot;
        private ScaleSnapshot? _cropUndoScaleSnapshot;

        // Active interactive action (Crop, etc.)
        private IPlotterTool? _activeTool;

        // ── Resume settings state ────────────────────────────────────────────
        /// <summary>
        /// When <c>true</c>, swapping <see cref="Window.DataContext"/> (or otherwise replacing
        /// the displayed <see cref="IMatrixData"/>) will carry over the current view state to
        /// the new data: axis tracker indices are clamped to the new data's range and restored,
        /// the frozen (Volume) axis is re-applied when an axis with the same name exists, and
        /// the value-range mode/values are preserved instead of being reset to defaults.
        /// <para>Default is <c>false</c>.</para>
        /// </summary>
        public bool ResumeSettingsEnabled { get; set; }

        private sealed record ResumeSnapshot(
            System.Collections.Generic.Dictionary<string, int> AxisIndices,
            string? FrozenAxisName,
            ValueRangeMode VrMode,
            double VrMin,
            double VrMax);

        // ── Factory / typed ViewModel accessor

        /// <summary>
        /// <b>Recommended entry point.</b> Creates a <see cref="MatrixPlotter"/> fully configured
        /// for use as a standalone window: builds a <see cref="MatrixPlotterViewModel"/>, sets it
        /// as <see cref="Window.DataContext"/>, and registers the window with
        /// <see cref="PlotWindowNotifier"/> so it appears in the MxPlot.App window dashboard.
        /// <para>
        /// The caller is responsible for calling <see cref="Window.Show"/> or
        /// <see cref="Window.ShowDialog"/> to display the window.
        /// </para>
        /// <para>
        /// Use the default constructor instead when you need fine-grained control over the
        /// ViewModel lifecycle, want to set <see cref="Window.DataContext"/> yourself, or are
        /// embedding <see cref="MatrixPlotter"/> in a custom application shell that manages
        /// window registration independently.
        /// </para>
        /// </summary>
        /// <param name="data">The matrix data to display.</param>
        /// <param name="lut">Initial lookup table. Defaults to <see cref="ColorThemes.Grayscale"/>.</param>
        /// <param name="title">Window title. Defaults to a string derived from data dimensions.</param>
        /// <param name="sourcePath">
        /// Optional path or sentinel value that controls save/close behavior:
        /// <list type="bullet">
        ///   <item><c>null</c> (default) — no file association, so Save always opens a file picker.
        ///         Data that has never been written anywhere still counts as unsaved, so closing
        ///         does ask to save first; set <see cref="SuppressCloseConfirmation"/> to skip that
        ///         (an unattended script closing its own windows will want to).</item>
        ///   <item>A real file path — enables direct overwrite on Save and triggers a
        ///         "Save changes?" dialog on close when the data has been modified.</item>
        ///   <item>A colon-prefixed sentinel such as <c>":measurement"</c> — marks the window
        ///         as having unsaveable-in-place data (e.g. live acquisition); close confirmation
        ///         is shown when modified (<see cref="ShouldConfirmClose"/> is <c>true</c>),
        ///         but Save always opens a file picker because <see cref="HasFile"/> is
        ///         <c>false</c> for any path starting with <c>':'</c>.</item>
        /// </list>
        /// </param>
        /// <example>
        /// <code>
        /// MatrixPlotter.Create(data, ColorThemes.Jet, "My result").Show();
        /// // Live measurement — close confirmation enabled, no overwrite path:
        /// MatrixPlotter.Create(measured, null, "Scan 001", sourcePath: ":measurement").Show();
        /// </code>
        /// </example>
        public static MatrixPlotter Create(
            IMatrixData data,
            LookupTable? lut = null,
            string? title = null,
            string? sourcePath = null)
        {

            var vm = MatrixPlotterViewModel.Create(data, lut, title, sourcePath);
            var plotter = new MatrixPlotter { DataContext = vm };
            PlotWindowNotifier.NotifyCreated(plotter, data);

            return plotter;
        }

        /// <summary>
        /// Typed accessor for the window's <see cref="DataContext"/>.
        /// Returns <c>null</c> when no <see cref="MatrixPlotterViewModel"/> has been set.
        /// </summary>
        public MatrixPlotterViewModel? ViewModel => DataContext as MatrixPlotterViewModel;

        /// <summary>
        /// The <see cref="IMatrixData"/> currently displayed.
        /// Returns <c>null</c> when no data has been set.
        /// </summary>
        public IMatrixData? MatrixData => _currentData;

        /// <summary>
        /// The primary (main) view component embedded in this window.
        /// Use this to subscribe to pointer/keyboard events, access
        /// <see cref="MxView.OverlayManager"/>, control zoom, and read display state.
        /// <para>
        /// To replace the displayed data, either assign <see cref="MxView.MatrixData"/> directly
        /// (recommended for code-behind scenarios) or set <c>ViewModel.MatrixData</c>
        /// (recommended for MVVM). Both paths keep axis trackers, orthogonal views,
        /// and value-range state in sync automatically.
        /// </para>
        /// </summary>
        public MxView MainView => _view;

        /// <summary>
        /// How much of the machine the pixel loops that build this window's bitmaps may use.
        /// <see cref="RenderSurface.ParallelismAuto"/> (the default) decides from the frame size,
        /// <c>0</c> keeps them on one thread, <c>-1</c> is unrestricted, and a positive value caps
        /// the degree of parallelism - the same encoding as <c>MatrixDataPlotter.Parallelism</c>
        /// in the MatrixDataPlot library, plus Auto.
        /// </summary>
        /// <remarks>
        /// Applies to the main view and both orthogonal side views together, since a host limiting
        /// what rendering may take from the machine means the window, not one surface of it.
        /// Reads back the main view's value.
        /// </remarks>
        public int Parallelism
        {
            get => _view.Parallelism;
            set
            {
                _view.Parallelism = value;
                _orthoPanel.BottomView.Parallelism = value;
                _orthoPanel.RightView.Parallelism = value;
            }
        }

        /// <summary>
        /// The bottom orthogonal projection view (XZ plane).
        /// The view component itself is never <c>null</c>, but <see cref="MxView.MatrixData"/>
        /// is <c>null</c> when orthogonal mode is inactive or the current data is single-frame.
        /// <see cref="MxView.IsVisible"/> reflects whether the pane is currently shown.
        /// <para>
        /// <b>Do not set <see cref="MxView.MatrixData"/> directly</b> — this view's data
        /// is managed by the internal <c>OrthogonalViewController</c>.
        /// </para>
        /// </summary>
        public MxView BottomView => _orthoPanel.BottomView;

        /// <summary>
        /// The right orthogonal projection view (YZ plane).
        /// The view component itself is never <c>null</c>, but <see cref="MxView.MatrixData"/>
        /// is <c>null</c> when orthogonal mode is inactive or the current data is single-frame.
        /// <see cref="MxView.IsVisible"/> reflects whether the pane is currently shown.
        /// <para>
        /// <b>Do not set <see cref="MxView.MatrixData"/> directly</b> — this view's data
        /// is managed by the internal <c>OrthogonalViewController</c>.
        /// </para>
        /// </summary>
        public MxView RightView => _orthoPanel.RightView;

        /// <summary>
        /// Raised on the UI thread whenever the plotter’s displayed content changes —
        /// when <see cref="Refresh"/> is called explicitly, when <see cref="SetMatrixData"/>
        /// replaces the underlying data, and when <see cref="UpdateProjectionData"/> swaps in a
        /// newly derived frame.
        /// Used by <see cref="LinkRefresh"/> to propagate refresh across linked plotters
        /// that share underlying <c>T[]</c> frame data, and by live windows
        /// to trigger downstream re-computation.
        /// </summary>
        public event EventHandler? Refreshed;

        /// <summary>
        /// Raised on the UI thread after the value mode the data is shown in (the view's
        /// <see cref="ComplexValueMode"/>) changes. Live windows that reduced a multi-mode source to single
        /// values recompute on it.
        /// </summary>
        internal event EventHandler? ComplexValueModeChanged;

        /// <summary>
        /// The value mode the data is shown in, as an index into <see cref="ElementType.ValueModes"/>: the
        /// selected <see cref="ComplexValueMode"/> for Complex data, and 0 for anything else.
        /// </summary>
        internal int DisplayedValueMode => _currentData is { } data ? _view.ShownValueMode(data) : 0;

        /// <summary>
        /// Fired on the UI thread whenever the display bitmap is updated —
        /// covers LUT changes, frame navigation, value-range changes, and explicit <see cref="Refresh"/> calls.
        /// Subscribe to this (rather than <see cref="Refreshed"/>) for thumbnail or preview updates.
        /// </summary>
        public event EventHandler? ViewUpdated
        {
            add => _view.BitmapRefreshed += value;
            remove => _view.BitmapRefreshed -= value;
        }

        /// <summary>
        /// Raised on the UI thread when the displayed <see cref="IMatrixData"/> is replaced
        /// (data swap, format conversion, action result, Virtual→InMemory, etc.).
        /// The event argument is the new data instance (may be <c>null</c>).
        /// </summary>
        public event EventHandler<IMatrixData?>? MatrixDataChanged;

        /// <summary>
        /// Descriptor for an export format shown under "Export as…" in the File menu.
        /// Built-in formats (PNG) are always present; additional formats are injected by the host app.
        /// </summary>
        /// <param name="Label">Menu item label, e.g. <c>"AVI\u2026"</c>.</param>
        /// <param name="Hint">Tooltip text.</param>
        /// <param name="FileTypeName">Save-dialog file type name, e.g. <c>"AVI Video"</c>.</param>
        /// <param name="FilePattern">Save-dialog glob pattern, e.g. <c>"*.avi"</c>.</param>
        /// <param name="Exporter">
        /// Async delegate that writes the file.
        /// Parameters: <c>(outputPath, parentWindow, renderHost, progress, cancellationToken)</c>.<br/>
        /// The delegate is responsible for showing any settings dialog and iterating frames via
        /// <see cref="Plugins.IRenderHost.RenderFrameAsync"/>.
        /// </param>
        /// <param name="RequiresStack">
        /// When <c>true</c> the menu item is shown only for stack data (<see cref="IMatrixData.FrameCount"/> &gt; 1).
        /// </param>
        public sealed record ExportFormatDescriptor(
            string Label,
            string Hint,
            string FileTypeName,
            string FilePattern,
            Func<string, Window, Plugins.IRenderHost, IProgress<int>, CancellationToken, Task> Exporter,
            bool RequiresStack = true);

        /// <summary>
        /// Additional export formats injected by the host application and shown under
        /// "Export as…" in the File menu alongside the built-in PNG entry.
        /// Populate this list before the window is shown (or any time before the menu panel
        /// is first opened — the panel is rebuilt lazily on first open).
        /// </summary>
        public List<ExportFormatDescriptor> ExportFormats { get; } = [];

        /// <summary>
        /// Synchronizes render settings (LUT, depth, invert, value range, ComplexValueMode)
        /// from the main view to orthogonal side views.
        /// Called internally when a mode is changed via context menu on a side view.
        /// </summary>
        internal void SyncOrthoRenderSettings() => _orthoController.SyncRenderSettings();

        /// <summary>
        /// Whether the current state differs from what was last opened or saved,
        /// or the data has no associated file path yet (never saved).
        /// </summary>
        public bool IsModified => _dirty != DirtyFlags.None || (_neverSaved && !_isSecondaryWindow);


        /// <summary>
        /// Raised on the UI thread when <see cref="IsModified"/> changes.
        /// </summary>
        public event EventHandler? IsModifiedChanged;

        /// <summary>
        /// Whether closing this window should prompt a “Save changes?” dialog.
        /// <c>true</c> whenever <see cref="IsModified"/> is <c>true</c> (includes unsaved new data).
        /// </summary>
        public bool IsSecondaryWindow
        {
            get => _isSecondaryWindow;
            set
            {
                if (_isSecondaryWindow == value) return;
                _isSecondaryWindow = value;
                IsModifiedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Whether closing this window should prompt a "Save changes?" dialog.
        /// Always <c>false</c> for secondary windows (MIP projections, orthogonal views, linked filters).
        /// </summary>
        public bool ShouldConfirmClose => !_isSecondaryWindow && IsModified;

        /// <summary>
        /// When <c>true</c>, the close-confirmation dialog is skipped even if
        /// <see cref="ShouldConfirmClose"/> is <c>true</c>.
        /// Set this before triggering a programmatic close (e.g. app-level exit guard)
        /// to prevent double-prompting when the caller already handled confirmation.
        /// </summary>
        public bool SuppressCloseConfirmation { get; set; }

        private int _savesInProgress;
        private TaskCompletionSource? _savesFinished; // completes when _savesInProgress returns to 0
        private bool _isClosed;

        /// <summary>
        /// <c>true</c> while this window, or a linked child window sharing its data, is writing a file
        /// through <see cref="SaveAsAsync"/>. Closing the window during that time asks the user first,
        /// even when <see cref="SuppressCloseConfirmation"/> is set. An application shutdown can
        /// override that, so a host should check this property before it exits.
        /// </summary>
        public bool IsSaving => _savesInProgress > 0 || _linkedChildren.Any(child => child.IsSaving);

        /// <summary>
        /// <c>true</c> while this window, or a linked child window, is saving or runs an operation that
        /// shows progress, such as Duplicate, Crop, an export or a processing command. A host checks it
        /// before it overwrites the data in place. Recomputing a Live window does not count.
        /// </summary>
        public bool IsBusy => _progressActive || _savesInProgress > 0 || _linkedChildren.Any(child => child.IsBusy);

        /// <summary>
        /// When <c>true</c>, the window closes without asking even while <see cref="IsSaving"/> is
        /// <c>true</c>. The write goes on in the background, and the file stays incomplete if the
        /// process ends first. Set this only after the user has agreed to that.
        /// </summary>
        public bool AllowCloseWhileSaving { get; set; }

        private void BeginSave()
        {
            // Asynchronous continuations: the data is disposed in one, which must not run in the
            // middle of the code that ends the save.
            if (_savesInProgress++ == 0)
                _savesFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private void EndSave()
        {
            if (--_savesInProgress == 0) _savesFinished?.TrySetResult();
        }

        private IEnumerable<Task> PendingSaves()
        {
            var children = _linkedChildren.SelectMany(child => child.PendingSaves());
            return _savesInProgress > 0 && _savesFinished != null ? children.Prepend(_savesFinished.Task) : children;
        }

        private static async Task DisposeAfterAsync(Task[] saves, IDisposable? context)
        {
            await Task.WhenAll(saves);
            context?.Dispose();
        }

        /// <summary>
        /// Whether this window is backed by an actual file
        /// (as opposed to an in-memory or <see cref="Views.MatrixDataSource"/> sentinel source).
        /// </summary>
        public bool HasFile => SourcePath != null && !SourcePath.StartsWith(':');

        /// <summary>
        /// Clears all dirty flags without showing any dialog, as if the current state were
        /// freshly loaded or saved. Use this when the caller has already handled confirmation
        /// (e.g. app-level "Discard All" in a multi-window exit guard).
        /// <para>
        /// Also hides the LUT/VR and Scale revert buttons so the UI reflects the clean state.
        /// </para>
        /// </summary>
        public void DiscardChanges()
        {
            ClearAllDirty();
            UpdateRenderRevertButtons();
            UpdateScaleRevertButton();
        }

        private void SetDirty(DirtyFlags flags, bool dirty)
        {
            if (_reentrancy.IsActive(GuardContext.Initializing)) return;
            var before = _dirty;
            _dirty = dirty ? (_dirty | flags) : (_dirty & ~flags);
            if (_dirty != before)
            {
                Debug.WriteLine($"[MatrixPlotter.SetDirty] {flags} → {dirty}  _dirty={_dirty}  Title={Title}");
                IsModifiedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void ClearAllDirty()
        {
            var before = _dirty;
            var neverSavedBefore = _neverSaved;
            _dirty = DirtyFlags.None;
            _neverSaved = false;
            if (_dirty != before || _neverSaved != neverSavedBefore)
                IsModifiedChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateDirtyBadge()
        {
            bool show = RevertUiEnabled && IsModified;
            _dirtyBadge.IsVisible = show;
            if (!show) return;
            if (SourcePath == null)
            {
                ToolTip.SetTip(_dirtyBadge, "Unsaved: not yet saved to a file.");
                return;
            }
            var parts = new System.Text.StringBuilder("Unsaved changes:");
            if (_dirty.HasFlag(DirtyFlags.Lut)) parts.Append("\n  \u2022 LUT / Color");
            if (_dirty.HasFlag(DirtyFlags.Vr)) parts.Append("\n  \u2022 Value Range");
            if (_dirty.HasFlag(DirtyFlags.Scale)) parts.Append("\n  \u2022 Scale / Axes");
            if (_dirty.HasFlag(DirtyFlags.Overlay)) parts.Append("\n  \u2022 Overlays");
            if (_dirty.HasFlag(DirtyFlags.Data)) parts.Append("\n  \u2022 Data / Metadata");
            if (_dirty.HasFlag(DirtyFlags.Composite)) parts.Append("\n  \u2022 Composite / Channels");
            ToolTip.SetTip(_dirtyBadge, parts.ToString());
        }

        private void CaptureRenderSnapshot()
        {
            if (_currentData == null)
            {
                _renderSnapshot = null;
                return;
            }
            _renderSnapshot = new RenderSnapshot(
                LutName: _view.Lut?.Name ?? "",
                LutLevel: _view.LutDepth,
                Inverted: _view.IsInvertedColor,
                VrMode: _rangeBar.Mode,
                VrMin: _rangeBar.Mode == ValueRangeMode.Fixed ? _view.FixedMin : double.NaN,
                VrMax: _rangeBar.Mode == ValueRangeMode.Fixed ? _view.FixedMax : double.NaN,
                Mode: _isCompositeMode ? Rendering.RenderingMode.Composite : Rendering.RenderingMode.Lut,
                Composite: CaptureCompositeSnapshot());
        }

        private void CaptureScaleSnapshot(IMatrixData? data)
        {
            if (data == null)
            {
                _scaleSnapshot = null;
                return;
            }
            var axes = data.Axes;
            var axSnaps = new AxisSnapshot[axes.Count];
            for (int i = 0; i < axes.Count; i++)
                axSnaps[i] = new AxisSnapshot(
                    axes[i].Min, axes[i].Max, axes[i].Unit ?? "", axes[i].Name ?? "",
                    axes[i] is TaggedAxis tagged ? tagged.Tags.ToArray() : null,
                    axes[i].IsIndexBased);
            _scaleSnapshot = new ScaleSnapshot(
                data.XMin, data.XMax, data.XUnit ?? "",
                data.YMin, data.YMax, data.YUnit ?? "",
                axSnaps);
        }

        /// <summary>Marks LUT properties (name, level, invert) dirty/clean and updates the revert button.
        /// Checks full LUT consistency against the snapshot so partial restores are handled correctly.</summary>
        private void SetLutDirty(bool dirty)
        {
            SetDirty(DirtyFlags.Lut, dirty);
            UpdateRenderRevertButtons();
        }

        /// <summary>Marks VR properties (mode, fixed min/max) dirty/clean and updates the revert button.
        /// Checks full VR consistency against the snapshot so partial restores are handled correctly.</summary>
        private void SetVrDirty(bool dirty)
        {
            SetDirty(DirtyFlags.Vr, dirty);
            UpdateRenderRevertButtons();
        }

        /// <summary>
        /// Shows or hides the revert button in whichever header is currently mounted. LUT mode and
        /// Composite mode each own an instance, in the same toolbar slot, driven by one condition —
        /// there is a single "revert the display state" concept, not one per mode.
        /// <para>
        /// <see cref="DirtyFlags.Composite"/> can only be set once Composite mode has been used, so
        /// a session that never leaves LUT mode sees exactly the previous behaviour.
        /// </para>
        /// </summary>
        private void UpdateRenderRevertButtons()
        {
            if (_reentrancy.IsActive(GuardContext.Initializing)) return;
            bool show = RevertUiEnabled && _renderSnapshot != null
                     && (_dirty & (DirtyFlags.Lut | DirtyFlags.Vr | DirtyFlags.Composite)) != 0;
            if (_lutVrRevertBtn != null) _lutVrRevertBtn.IsVisible = show;
            if (_compositeRevertBtn != null) _compositeRevertBtn.IsVisible = show;
        }

        /// <summary>Shows or hides the Scale revert button in the Scale tab. Refreshes the tab to add/remove it.</summary>
        internal void SetScaleDirty(bool dirty)
        {
            SetDirty(DirtyFlags.Scale, dirty);
            if (!_reentrancy.IsActive(GuardContext.Initializing))
            {
                UpdateScaleRevertButton();
                UpdateSquarePixelsCheck();
            }
        }

        private void UpdateScaleRevertButton()
        {
            if (_scaleTabBody == null) return;

            // Remove any existing revert button first
            if (_scaleRevertBtn != null && _scaleTabBody.Children.Contains(_scaleRevertBtn))
                _scaleTabBody.Children.Remove(_scaleRevertBtn);

            if (!RevertUiEnabled || !_dirty.HasFlag(DirtyFlags.Scale) || _scaleSnapshot == null) return;

            _scaleRevertBtn = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new PathIcon
                        {
                            Data = MenuIcons.Undo,
                            Width = 12,
                            Height = 12,
                            Foreground = MenuIcons.DefaultBrush(MenuIcons.Undo),
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = "Revert Scale Settings",
                            FontSize = 11,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    },
                },
                Height = 22,
                Padding = new Thickness(6, 1),
                Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(4, 6, 4, 4),
            };
            ToolTip.SetTip(_scaleRevertBtn, "Revert Scale/Axis settings to the state when data was loaded or last saved");
            _scaleRevertBtn.Click += (_, _) => RevertScale();
            _scaleTabBody.Children.Add(_scaleRevertBtn);
        }

        /// <summary>
        /// Restores the whole display state — rendering mode, LUT, value range, Composite settings
        /// and channel names — to the snapshot taken when the data was loaded or last saved.
        /// <para>
        /// Because <see cref="RenderSnapshot.Mode"/> is part of the snapshot, reverting can also
        /// switch modes: a file saved in LUT mode comes back to LUT even if the user is currently in
        /// Composite, and vice versa. That is the same fact <c>mxplot.render.mode</c> records, so
        /// "revert" and "which mode does this file open in" stay consistent by construction.
        /// </para>
        /// <para>
        /// The whole body runs under <see cref="GuardContext.Initializing"/>, which suppresses the
        /// <see cref="SetDirty"/> and <c>SaveViewSettings</c> calls that the re-entered
        /// <see cref="EnterCompositeMode"/>/<see cref="ExitCompositeMode"/> would otherwise make.
        /// </para>
        /// </summary>
        private void RevertRenderState()
        {
            var snap = _renderSnapshot;
            if (snap == null || _currentData == null) return;

            using (_reentrancy.Begin(GuardContext.Initializing))
            {
                RestoreLutAndVr(snap);
                RestoreChannelTags();
                RestoreRenderMode(snap);
                _orthoController.SyncRenderSettings();
            }

            SaveViewSettings();
            SetDirty(DirtyFlags.Lut | DirtyFlags.Vr | DirtyFlags.Composite, false);
            // Entering Composite can promote the Channel axis and rename channels, both of which
            // mark Scale dirty. Reverting undoes them, but other Scale edits may still be pending,
            // so ask the data rather than clearing the flag outright.
            if (ScaleMatchesSnapshot()) SetDirty(DirtyFlags.Scale, false);
            UpdateRenderRevertButtons();
            UpdateScaleRevertButton();
        }

        /// <summary>
        /// Whether the live X/Y scale and every axis (scale, unit, name and element tags) still
        /// equal <see cref="_scaleSnapshot"/>. Values are compared with exact equality because the
        /// revert paths assign the snapshot's values verbatim.
        /// </summary>
        private bool ScaleMatchesSnapshot()
        {
            var snap = _scaleSnapshot;
            if (snap == null || _currentData == null) return false;

            if (_currentData.XMin != snap.XMin || _currentData.XMax != snap.XMax
                || (_currentData.XUnit ?? "") != snap.XUnit
                || _currentData.YMin != snap.YMin || _currentData.YMax != snap.YMax
                || (_currentData.YUnit ?? "") != snap.YUnit) return false;

            var axes = _currentData.Axes;
            if (axes.Count != snap.Axes.Length) return false;
            for (int i = 0; i < axes.Count; i++)
            {
                var a = axes[i];
                var s = snap.Axes[i];
                if (a.Min != s.Min || a.Max != s.Max
                    || (a.Unit ?? "") != s.Unit || (a.Name ?? "") != s.Name
                    || a.IsIndexBased != s.IsIndexBased) return false;

                var liveTags = a is TaggedAxis tagged ? tagged.Tags : null;
                if ((liveTags == null) != (s.Tags == null)) return false;
                if (liveTags != null && s.Tags != null && !liveTags.SequenceEqual(s.Tags)) return false;
            }
            return true;
        }

        /// <summary>
        /// Puts the rendering mode back to the snapshot's, restoring the Composite recipes/scope/modes
        /// on the way in. Entering is delegated to <see cref="EnterCompositeMode"/> rather than
        /// duplicated: it is idempotent and already rebuilds the header, the channel rows and the
        /// orthogonal views from the fields set here.
        /// </summary>
        private void RestoreRenderMode(RenderSnapshot snap)
        {
            if (snap.Mode == Rendering.RenderingMode.Composite && snap.Composite is { } comp)
            {
                var channelAxis = _currentData?.Axes.FindAxis(comp.AxisName);
                if (channelAxis == null) return;

                // The panel is rebuilt wholesale below; keep it open if it was open.
                bool panelWasOpen = _compositeSettingsPanel?.IsVisible == true;

                _compositeRecipes = comp.Recipes.ToList();
                _compositeBlendMode = comp.Blend;
                _compositeScope = comp.Scope;
                _compositeGlobalMode = comp.GlobalMode;
                _compositeRestoredModes = comp.ChannelModes;
                EnterCompositeMode(channelAxis);

                if (panelWasOpen && _compositeSettingsPanel != null && _compositeSettingsBtn != null)
                {
                    _compositeSettingsPanel.IsVisible = true;
                    _compositeSettingsBtn.Content = "▴";
                    _compositeSettingsBtn.Background = Brushes.LightGray;
                    UpdateCompositeHistograms();
                }
            }
            else
            {
                ExitCompositeMode();
                DemoteColorAxisIfPromoted();
            }
        }

        /// <summary>
        /// Rewrites the <see cref="TaggedAxis"/> element names (channel names) from
        /// <see cref="_scaleSnapshot"/>. Shared by <see cref="RevertRenderState"/> and
        /// <see cref="RevertScale"/>: a channel rename is reachable from the Composite panel but is
        /// axis metadata, so both reverts have to undo it.
        /// </summary>
        private void RestoreChannelTags()
        {
            var snap = _scaleSnapshot;
            if (snap == null || _currentData == null) return;

            var axes = _currentData.Axes;
            for (int i = 0; i < snap.Axes.Length && i < axes.Count; i++)
            {
                var tags = snap.Axes[i].Tags;
                if (tags == null || axes[i] is not TaggedAxis tagged) continue;
                if (tagged.Tags.Count != tags.Length) continue;
                for (int j = 0; j < tags.Length; j++)
                    if (tagged.Tags[j] != tags[j]) tagged.SetTag(j, tags[j]);
            }
        }

        private void RestoreLutAndVr(RenderSnapshot snap)
        {
            // LUT
            if (!string.IsNullOrEmpty(snap.LutName))
            {
                try
                {
                    var lut = ColorThemes.Get(snap.LutName);
                    _view.Lut = lut;
                    _lutSelector.SelectLut(lut);
                    UpdateWindowIcon();
                    if (DataContext is ViewModels.MatrixPlotterViewModel vm) vm.Lut = lut;
                }
                catch { }
            }
            if (_view.LutDepth != snap.LutLevel)
            {
                _view.LutDepth = snap.LutLevel;
                if (_levelNud != null) _levelNud.Value = snap.LutLevel;
            }
            if (_view.IsInvertedColor != snap.Inverted)
            {
                _view.IsInvertedColor = snap.Inverted;
                if (_invertLutChk != null) _invertLutChk.IsChecked = snap.Inverted;
            }

            // VR
            if (snap.VrMode == ValueRangeMode.Fixed && !double.IsNaN(snap.VrMin))
            {
                _view.IsFixedRange = true;
                _rangeBar.SetMode(true);
                _rangeBar.SetRange(snap.VrMin, snap.VrMax);
                // Re-assign after SetMode/SetRange to override any ModeChanged side-effects.
                _view.FixedMin = snap.VrMin;
                _view.FixedMax = snap.VrMax;
            }
            else
            {
                _rangeBar.SetMode(snap.VrMode);
            }
        }

        private void RevertScale()
        {
            var snap = _scaleSnapshot;
            if (snap == null || _currentData == null) return;

            using var _ = _reentrancy.Begin(GuardContext.Initializing);
            _currentData.XMin = snap.XMin;
            _currentData.XMax = snap.XMax;
            _currentData.XUnit = snap.XUnit;
            _currentData.YMin = snap.YMin;
            _currentData.YMax = snap.YMax;
            _currentData.YUnit = snap.YUnit;

            var axes = _currentData.Axes;
            for (int i = 0; i < snap.Axes.Length && i < axes.Count; i++)
            {
                var s = snap.Axes[i];
                // Min/Max setters are ignored while an axis is index-based, so the flag has to be
                // released before they are written and only re-asserted afterwards (turning it on
                // resets Min/Max to 0..Count-1 by itself).
                if (!s.IsIndexBased && axes[i].IsIndexBased) axes[i].IsIndexBased = false;
                axes[i].Min = s.Min;
                axes[i].Max = s.Max;
                axes[i].Unit = s.Unit;
                axes[i].Name = s.Name;
                if (s.IsIndexBased && !axes[i].IsIndexBased) axes[i].IsIndexBased = true;
            }
            RestoreChannelTags();

            if (_view.IsFitToView) _view.FitToView(); else _view.InvalidateSurface();
            _orthoController.RefreshCrosshairAndSlices();
            SaveViewSettings();
            RefreshInfoTab(); // rebuilds grid with restored values

            SetDirty(DirtyFlags.Scale, false);
            UpdateScaleRevertButton();
        }

        /// <summary>
        /// Creates a thumbnail-sized snapshot of the currently rendered view.
        /// Applies <see cref="Controls.ViewTransform"/> and aspect correction.
        /// Returns <c>null</c> when no data is loaded yet.
        /// Must be called on the UI thread.
        /// </summary>
        public Bitmap? CaptureThumbnail(int maxSize = 64)
        {
            var (natW, natH) = _view.GetNaturalDims();
            if (natW <= 0 || natH <= 0) return null;

            double scale = Math.Min((double)maxSize / natW, (double)maxSize / natH);
            scale = Math.Min(scale, 1.0); // don't upscale
            int dstW = Math.Max(1, (int)(natW * scale));
            int dstH = Math.Max(1, (int)(natH * scale));

            return _view.RenderToBitmap(dstW, dstH);
        }

        /// <summary>
        /// Exports the current view to <paramref name="filePath"/> as a full-resolution PNG.
        /// No-op when no data is loaded. Must be called on the UI thread.
        /// </summary>
        public void ExportAsPng(string filePath)
        {
            var (natW, natH) = _view.GetNaturalDims();
            if (natW <= 0 || natH <= 0) return;
            int w = Math.Max(1, (int)Math.Round(natW));
            int h = Math.Max(1, (int)Math.Round(natH));
            _view.SaveAsPng(filePath, w, h);
        }

        /// <summary>
        /// Rebuilds the display bitmap from the current <see cref="MatrixData"/> pixel values
        /// and redraws all views. Safe to call from any thread.
        /// Fires <see cref="Refreshed"/> after completion (with re-entrancy guard to prevent
        /// infinite loops in bidirectional link scenarios).
        /// <para>
        /// When <paramref name="rebuildOrthogonalData"/> is <c>true</c>, forces orthogonal
        /// views to rebuild their slice/projection data from the current MainView data
        /// before refreshing bitmaps. Use this after directly modifying frame pixel values
        /// (e.g., via <c>GetArray()</c>) to ensure side views reflect the updated data.
        /// </para>
        /// <para>
        /// <b>Note:</b> <see cref="RefreshSlices"/> already updates side view bitmaps
        /// internally via <see cref="MxView.SetMatrixDataInternal"/>, so we only need
        /// to call <see cref="MxView.InvalidateSurface"/> (redraw) instead of
        /// <see cref="MxView.Refresh"/> (rebuild + redraw) to avoid redundant work.
        /// </para>
        /// </summary>
        /// <param name="rebuildOrthogonalData">
        /// Whether to rebuild orthogonal slice/projection data before refreshing bitmaps.
        /// Default is <c>false</c> (only redraws existing bitmaps using current LUT/VR).
        /// </param>
        public void Refresh(bool rebuildOrthogonalData = false)
        {
            if (_isRefreshing) return;

            void DoRefresh()
            {
                if (_isRefreshing) return;
                _isRefreshing = true;
                try
                {
                    // A range derived from pixel content has to follow a content change, the same
                    // way the overlay analysis and histogram below do. Settled before anything
                    // renders so a single pass shows the new range, and so the side views rebuilt
                    // further down are cut against it rather than against the previous one.
                    RefreshAllModeRange();

                    // Composite's Global/ChannelWise Current/All channels are resolved the same way
                    // LUT's All/Roi are: computed here and pushed as a fixed value, not recomputed
                    // live inside the renderer the way LUT's own Current mode is (see
                    // ApplyCompositeRanges' internal mode checks - safe to call unconditionally,
                    // same shape as RefreshAllModeRange above). Without this, a window whose
                    // MatrixData is mutated in place and refreshed from outside the normal
                    // Processing/navigation call sites (e.g. a live external data source) never
                    // re-evaluates Composite's Auto/All ranges past whatever they were when Composite
                    // was entered.
                    if (_isCompositeMode) ApplyCompositeRanges();

                    _view.Refresh();

                    if (rebuildOrthogonalData && (_orthoPanel.ShowBottom || _orthoPanel.ShowRight))
                    {
                        // RefreshSlices internally calls SetMatrixDataInternal which triggers
                        // bitmap rebuild. Subsequent InvalidateSurface() only redraws.
                        _orthoController.RefreshSlices();
                    }

                    if (_orthoPanel.ShowBottom)
                    {
                        if (rebuildOrthogonalData)
                            _orthoPanel.BottomView.InvalidateSurface();
                        else
                            _orthoPanel.BottomView.Refresh();
                    }
                    if (_orthoPanel.ShowRight)
                    {
                        if (rebuildOrthogonalData)
                            _orthoPanel.RightView.InvalidateSurface();
                        else
                            _orthoPanel.RightView.Refresh();
                    }

                    RefreshAllOverlayAnalysis();

                    // The histogram is derived from current-frame pixel data, same category as
                    // overlay analysis above -- keep it in sync with whatever triggered this
                    // Refresh (explicit data-content change, or the MxView.RefreshRequested bypass
                    // when MainView.Refresh() is called directly). Each call still gates on its own
                    // panel's visibility so a collapsed panel costs nothing.
                    //
                    // Throttled to ~5 Hz: UpdateHistogram/UpdateCompositeHistograms each coalesce
                    // their own requests into a dirty-flag + single-in-flight loop (see their own
                    // doc comments), so correctness no longer depends on this gate - a live feed
                    // refreshing faster than a full-frame histogram scan can complete no longer
                    // livelocks, it just always trails by one computation's worth of latency. This
                    // throttle now only avoids pointlessly marking the loop dirty on every single
                    // frame when the interactive case (a settings panel open, a few Hz at most) does
                    // not need that. No separate timer: this is a passive elapsed-time check riding
                    // on however often Refresh() already gets called, zero cost while idle.
                    if (_histogramThrottle.ElapsedMilliseconds >= HistogramThrottleMs)
                    {
                        _histogramThrottle.Restart();
                        if (_lutModeDetails?.IsVisible == true && _histogramPlot != null)
                            UpdateHistogram();
                        UpdateCompositeHistograms();
                    }

                    Refreshed?.Invoke(this, EventArgs.Empty);
                }
                finally { _isRefreshing = false; }
            }

            if (Dispatcher.UIThread.CheckAccess())
                DoRefresh();
            else
                Dispatcher.UIThread.Post(DoRefresh);
        }

        /// <summary>
        /// Establishes a bidirectional refresh link: when either plotter calls <see cref="Refresh"/>,
        /// the other is automatically refreshed. The <paramref name="child"/> is also closed when
        /// this (parent) plotter is closed, mirroring the XY-projection ownership model.
        /// </summary>
        /// <remarks>
        /// Typical usage: a Tool action creates a shallow <c>Reorder</c> (substack) and opens it
        /// in a linked window. Because both plotters share <c>T[]</c> frame data, a refresh on
        /// one must propagate to the other so that <c>ValueRange</c> invalidation is reflected.
        /// </remarks>
        public void LinkRefresh(MatrixPlotter child)
        {
            if (child == this || _linkedChildren.Contains(child)) return;

            _linkedChildren.Add(child);
            child._linkedParents.Add(this);

            // Bidirectional refresh
            child.Refreshed += OnLinkedChildRefreshed;
            Refreshed += child.OnLinkedParentRefreshed;

            // Auto-unlink when child closes (user closes child independently)
            child.Closed += OnLinkedChildClosed;
        }

        /// <summary>
        /// Removes a previously established refresh link. Safe to call if not linked.
        /// </summary>
        public void UnlinkRefresh(MatrixPlotter child)
        {
            if (!_linkedChildren.Remove(child)) return;
            child._linkedParents.Remove(this);

            child.Refreshed -= OnLinkedChildRefreshed;
            Refreshed -= child.OnLinkedParentRefreshed;
            child.Closed -= OnLinkedChildClosed;
        }

        /// <summary>
        /// Creates a secondary <see cref="MatrixPlotter"/> for <paramref name="data"/>, registers it
        /// as a dashboard child of this plotter, and marks it as secondary (no save confirmation on close).
        /// When <paramref name="linkRefresh"/> is <c>true</c> (default), establishes a bidirectional
        /// <see cref="Refresh"/> link so that refreshing either window propagates to the other —
        /// use this when both windows share the same underlying <c>T[]</c> frame data.
        /// Set <paramref name="linkRefresh"/> to <c>false</c> when the child manages its own update
        /// logic (e.g. live windows that recompute on demand).
        /// The caller is responsible for calling <see cref="Window.Show"/>.
        /// </summary>
        public MatrixPlotter CreateLinked(
            IMatrixData data,
            LookupTable? lut = null,
            string? title = null,
            bool linkRefresh = true)
        {
            var child = Create(data, lut ?? _view.Lut, title);
            child.IsSecondaryWindow = true;
            PlotWindowNotifier.SetParentLink(child, this);
            PositionBesideParent(child, this);
            if (linkRefresh) LinkRefresh(child);
            return child;
        }

        /// <summary>
        /// Places <paramref name="child"/> beside <paramref name="parent"/> so a newly opened
        /// linked/derived window doesn't land directly on top of the window that spawned it.
        /// Prefers the right side, clamped to the desktop's own right edge - so it never spills
        /// off-screen, overlapping the parent more instead when there isn't enough room. Only
        /// switches to the left side (clamped the same way) when the right side would place the
        /// window off-screen entirely.
        /// </summary>
        internal static void PositionBesideParent(MatrixPlotter child, MatrixPlotter parent)
        {
            var screen = parent.Screens?.ScreenFromWindow(parent);
            if (screen == null) return;

            double scaling = screen.Scaling;
            var area = screen.WorkingArea;
            int gap = (int)Math.Round(8 * scaling);
            int parentWidthPx = (int)Math.Round(parent.Width * scaling);
            int childWidthPx = (int)Math.Round(child.Width * scaling);

            int rightX = parent.Position.X + parentWidthPx + gap;
            int x = rightX < area.Right
                ? Math.Min(rightX, area.Right - childWidthPx)
                : Math.Max(parent.Position.X - childWidthPx - gap, area.X);

            child.WindowStartupLocation = WindowStartupLocation.Manual;
            child.Position = new PixelPoint(x, parent.Position.Y);
        }

        // The two windows share one set of frame buffers, so a content change seen by one is a
        // content change for the other's orthogonal slices and projection as well.
        private void OnLinkedChildRefreshed(object? sender, EventArgs e) => Refresh(rebuildOrthogonalData: true);
        private void OnLinkedParentRefreshed(object? sender, EventArgs e) => Refresh(rebuildOrthogonalData: true);

        private void OnLinkedChildClosed(object? sender, EventArgs e)
        {
            if (sender is MatrixPlotter child)
                UnlinkRefresh(child);
        }


        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == WindowStateProperty)
                _orthoPanel.MaximizedMode = WindowState == WindowState.Maximized;
        }

        /// <summary>
        /// Applies a colored border around the window content to indicate sync group membership.
        /// Pass <c>null</c> to remove the highlight.
        /// </summary>
        public void SetSyncBorder(IBrush? brush)
        {
            _contentBorder.BorderBrush = brush;
            _contentBorder.BorderThickness = brush != null ? new Thickness(1) : default;
        }

        protected override async void OnClosing(WindowClosingEventArgs e)
        {
            // Checked first and regardless of SuppressCloseConfirmation: closing now could leave
            // a truncated file behind.
            if (IsSaving && !AllowCloseWhileSaving)
            {
                e.Cancel = true;
                ShowSaveInProgressNotice();
                return;
            }

            // Not asked while this window itself is saving: the user has already agreed to leave the
            // save behind, and offering another one would lead back to the same wait.
            // A window that was never shown closes without the question: the user has not seen its data.
            if (ShouldConfirmClose && !SuppressCloseConfirmation && _savesInProgress == 0 && _hasBeenShown)
            {
                e.Cancel = true;
                if (!IsVisible) Show(); // a hidden window cannot own the dialog
                bool isReadOnly = _currentData != null && !_currentData.IsWritable;
                var result = await SaveOnCloseDialog.ShowAsync(this, Title, isReadOnly);
                switch (result)
                {
                    case SaveOnCloseResult.Save:
                        // Read-only virtual data cannot be overwritten; always open Save As picker.
                        // After a successful copy-save, clear dirty state and close even though
                        // IsWritable is false (the copy was written; it is safe to close the source).
                        string? savePath = (!isReadOnly && SourcePath is { Length: > 0 } && HasFile)
                            ? SourcePath : null;
                        bool saved = await TrySaveAsAsync(savePath);
                        if (_isClosed) return; // closed by the user while the save was running
                        if (saved && (isReadOnly || !IsModified)) { ClearAllDirty(); Close(); }
                        break;
                    case SaveOnCloseResult.Discard:
                        ClearAllDirty();
                        Close();
                        break;
                        // null (Cancel): do nothing, window stays open
                }
                return;
            }
            base.OnClosing(e);
        }

        private bool _hasBeenShown;

        protected override void OnOpened(EventArgs e)
        {
            _hasBeenShown = true;
            base.OnOpened(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            // Stops any in-flight OrthogonalViewController background compute (ComputeXYProjectionAsync,
            // UpdateSlicesAsync) from posting its result back once this window is gone -- a completion
            // that raced past Close() used to go on to touch now-disposed window-level state (e.g.
            // PositionBesideParent's Screens access threw ObjectDisposedException).
            _orthoController.CancelPendingWork();
            var pendingSaves = PendingSaves().ToArray(); // before the linked children are detached
            base.OnClosed(e);
            CloseXYProjectionWindow();
            CloseLinkedChildren();
            CloseAllLineProfiles();
            CloseCacheMonitor();
            SubscribeLazySource(null);
            CancelValueRangeScan();

            // A running save still reads the data and may hold its lock for as long as the target
            // drive does not respond, so disposing here could break the save or block the UI thread.
            var context = DataContext as IDisposable;
            if (pendingSaves.Length == 0)
                context?.Dispose();
            else
                _ = DisposeAfterAsync(pendingSaves, context);
        }

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            if (DataContext is MatrixPlotterViewModel vm)
            {
                ClearAllDirty();
                Title = vm.Title;
                _view.Lut = vm.Lut;
                _lutSelector.SelectLut(vm.Lut);
                UpdateWindowIcon();
                SetMatrixData(vm.MatrixData);

                vm.PropertyChanged += (_, pe) =>
                {
                    switch (pe.PropertyName)
                    {
                        case nameof(vm.MatrixData):
                            SetMatrixData(vm.MatrixData);
                            SetDirty(DirtyFlags.Data, true);
                            break;
                        case nameof(vm.Lut):
                            _view.Lut = vm.Lut;
                            _lutSelector.SelectLut(vm.Lut);
                            break;
                        case nameof(vm.RangeMode):
                            // Calls the layer-sync primitive directly (not the SyncApply* wrapper),
                            // so this still propagates to any Linked Plotter Sync group — see
                            // ApplyRangeModeToLayers's doc comment. Initializing is excluded too:
                            // SyncViewModelFromView (called at the end of SetMatrixData, still inside
                            // its Initializing scope) pushes the already-finalized View state into the
                            // VM, and that push should not turn around and re-apply the same value
                            // back onto View/RangeBar a second time.
                            if (_reentrancy.IsActive(GuardContext.UiSync | GuardContext.SyncApply | GuardContext.Initializing)) break;
                            // The same push also arrives outside every guard, right after a
                            // RangeBar-driven mode change (ApplyViewMutationAtomically's closing
                            // sync), when the layers already hold this mode. ValueRangeBar.SetMode
                            // has no equality guard, so re-applying it would run the whole
                            // ModeChanged handler a second time for no reason.
                            if (_rangeBar.Mode == vm.RangeMode) break;
                            ApplyRangeModeToLayers(vm.RangeMode);
                            break;
                        case nameof(vm.IsFixedRange):
                            if (_reentrancy.IsActive(GuardContext.UiSync | GuardContext.SyncApply | GuardContext.Initializing)) break;
                            // IsFixedRange cannot name a mode — Fixed, All and Roi all read true —
                            // so it may only act when it genuinely disagrees with the mode in
                            // effect. Without this test, entering All or Roi (both of which set
                            // IsFixedRange true) would upsync to the VM and be collapsed straight
                            // back to Fixed. Set vm.RangeMode to ask for a specific mode.
                            if (vm.IsFixedRange == (_rangeBar.Mode != ValueRangeMode.Current)) break;
                            ApplyRangeModeToLayers(vm.IsFixedRange ? ValueRangeMode.Fixed : ValueRangeMode.Current);
                            if (vm.IsFixedRange) ApplyFixedRangeToLayers(vm.FixedMin, vm.FixedMax);
                            break;
                        case nameof(vm.FixedMin):
                        case nameof(vm.FixedMax):
                            if (_reentrancy.IsActive(GuardContext.UiSync | GuardContext.SyncApply | GuardContext.Initializing)) break;
                            ApplyFixedRangeToLayers(vm.FixedMin, vm.FixedMax);
                            break;
                        case nameof(vm.IsInvertedColor):
                            if (_reentrancy.IsActive(GuardContext.UiSync | GuardContext.SyncApply | GuardContext.Initializing)) break;
                            ApplyInvertedToLayers(vm.IsInvertedColor);
                            break;
                        case nameof(vm.LutDepth):
                            if (_reentrancy.IsActive(GuardContext.UiSync | GuardContext.SyncApply | GuardContext.Initializing)) break;
                            ApplyLutDepthToLayers(vm.LutDepth);
                            break;
                        case nameof(vm.Title):
                            Title = vm.Title;
                            break;
                        case nameof(vm.SourcePath):
                            if (vm.SourcePath != null) { _neverSaved = false; }
                            IsModifiedChanged?.Invoke(this, EventArgs.Empty);
                            break;
                    }
                };
            }
        }

        /// <summary>
        /// Replaces the displayed <see cref="IMatrixData"/>, rebuilds <see cref="AxisTracker"/>s,
        /// and wires <c>ActiveIndexChanged</c> so tracker interactions update <see cref="MxView.FrameIndex"/>.
        /// Called internally whenever <see cref="MxView.MatrixData"/> or <c>ViewModel.MatrixData</c> changes.
        /// </summary>
        /// <summary>
        /// Pushes the current, already-finalized View/Core display state into the ViewModel.
        /// Called at the end of <see cref="SetMatrixData"/> (still inside its
        /// <see cref="GuardContext.Initializing"/> scope), because <see cref="SetMatrixData"/>
        /// establishes initial display defaults (e.g. "All" range mode for in-memory multi-frame
        /// data, or values restored from <c>IMatrixData.Metadata</c> via
        /// <see cref="RestoreViewSettings"/>) by writing directly to <c>_view</c>/<c>_rangeBar</c>,
        /// never through the VM. Without this, a freshly constructed <see cref="MatrixPlotter"/>'s
        /// ViewModel — and therefore the external-control Facade — would report stale
        /// its own property defaults instead of the data's actual initial display state.
        /// </summary>
        private void SyncViewModelFromView()
        {
            if (DataContext is not MatrixPlotterViewModel vm) return;
            if (_view.Lut != null) vm.Lut = _view.Lut;
            // RangeMode before IsFixedRange: the bar owns the mode, the View only mirrors the
            // pinned/unpinned half of it, so the specific value has to land first for the
            // IsFixedRange case's agreement test to see the mode that is actually in effect.
            vm.RangeMode = _rangeBar.Mode;
            vm.IsFixedRange = _view.IsFixedRange;
            vm.ApplyFixedRange(_view.FixedMin, _view.FixedMax);
            vm.IsInvertedColor = _view.IsInvertedColor;
            vm.LutDepth = _view.LutDepth;
        }

        /// <summary>
        /// Runs <paramref name="mutate"/> under <see cref="GuardContext.UiSync"/> so that any
        /// individual <c>_view.Lut</c>/<c>IsFixedRange</c>/<c>FixedMin</c>/<c>FixedMax</c>
        /// assignment inside it cannot trigger a reentrant round-trip (View → VM upsync →
        /// <see cref="OnDataContextChanged"/>'s switch → back down into View/RangeBar) while
        /// <paramref name="mutate"/> is still in the middle of setting several of these in
        /// sequence — that reentrant write can otherwise stomp a property <paramref name="mutate"/>
        /// hasn't gotten to yet with the ViewModel's stale prior value (the exact mechanism behind
        /// a bug where the first Fixed-mode transition after opening a plotter reset FixedMax to
        /// its unset default instead of the real auto-computed max). Once <paramref name="mutate"/>
        /// completes, <see cref="SyncViewModelFromView"/> pushes the final, correct state into the
        /// ViewModel explicitly (the UiSync guard suppressed the reactive upsync during the call).
        /// </summary>
        private void ApplyViewMutationAtomically(Action mutate)
        {
            using (_reentrancy.Begin(GuardContext.UiSync))
            {
                mutate();
            }
            SyncViewModelFromView();
        }

        /// <param name="data">The data to display.</param>
        /// <param name="closeDerivedWindows">
        /// Pass <see langword="true"/> when this call is a deliberate "Replace data" user action
        /// (Log Transform / Normalize / Convert / Crop / Grayscale / Extract / Reverse Stack, etc.)
        /// rather than a routine internal refresh. Closes first every window derived from the data
        /// being replaced: the windows syncing their content from this one (see
        /// <see cref="CloseFollowers"/> for why a follower's subscriptions would otherwise
        /// silently go stale) and the linked windows that share its frame buffers (see
        /// <see cref="CloseLinkedChildren"/>, which would otherwise go on showing, and for virtual data
        /// reading, frames of data this window has let go of). Leave <see langword="false"/> (default)
        /// for internal recompute ticks (followers refreshing themselves, orthogonal live-extract
        /// refresh) where the "same logical view, new data" relationship should be preserved.
        /// </param>
        private void SetMatrixData(IMatrixData? data, bool closeDerivedWindows = false)
        {
            if (closeDerivedWindows)
            {
                CloseFollowers();
                CloseLinkedChildren();
            }
            using var _ = _reentrancy.Begin(GuardContext.Initializing);

            // Capture current state before replacing so we can decide whether to preserve view settings.
            // Fixed mode is sticky: data updates should not silently reset a deliberately chosen range.
            bool isFirstLoad = _currentData == null;
            var previousMode = _rangeBar.Mode;

            // Capture resume snapshot BEFORE tearing down the current state.
            ResumeSnapshot? resume = null;
            if (ResumeSettingsEnabled && _currentData != null)
            {
                var axisIndices = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _axisTrackers)
                    axisIndices[kv.Key] = kv.Value.Axis.Index;
                string? frozenAxis = null;
                foreach (var kv in _axisTrackers)
                    if (kv.Value.FreezeButton.IsChecked == true) { frozenAxis = kv.Key; break; }
                resume = new ResumeSnapshot(axisIndices, frozenAxis, _rangeBar.Mode, _view.FixedMin, _view.FixedMax);
            }

            // Disconnect from the old dataset
            if (_currentData != null && _activeIndexHandler != null)
            {
                _currentData.ActiveIndexChanged -= _activeIndexHandler;
                _activeIndexHandler = null;
            }
            if (_currentData != null && _dataScaleChangedHandler != null)
            {
                _currentData.ScaleChanged -= _dataScaleChangedHandler;
                _dataScaleChangedHandler = null;
            }

            // Dispose any active action — its ROIs were created for the old data context.
            if (_activeTool != null)
            {
                _activeTool.Completed -= OnToolCompleted;
                _activeTool.Cancelled -= OnToolCancelled;
                _activeTool.Dispose();
                _activeTool = null;
            }

            if (!ReferenceEquals(_currentData, data)) CancelValueRangeScan();
            _currentData = data;
            SubscribeLazySource(data);
            if (data != null)
            {
                _dataScaleChangedHandler = (_, _) =>
                {
                    if (_reentrancy.IsActive(GuardContext.SyncApply | GuardContext.Initializing)) return;
                    SyncScaleChanged?.Invoke(this, ("X", ScaleParameter.Min, data.XMin));
                    SyncScaleChanged?.Invoke(this, ("X", ScaleParameter.Max, data.XMax));
                    SyncScaleChanged?.Invoke(this, ("Y", ScaleParameter.Min, data.YMin));
                    SyncScaleChanged?.Invoke(this, ("Y", ScaleParameter.Max, data.YMax));
                };
                data.ScaleChanged += _dataScaleChangedHandler;
            }

            // Invalidate menu panel so it rebuilds with correct save label on next open
            InvalidateMenuPanel();

            // Clearing removes children from the visual tree → OnDetachedFromVisualTree
            // stops any running animations cleanly.
            // Deactivating here hides the side views without giving their room back to the window (only
            // the freeze button's own handler shrinks it), so a view restored below finds the room still there.
            bool orthoWasShowing = _orthoPanel.ShowRight;
            int crosshairIX = _orthoController.CurrentIX, crosshairIY = _orthoController.CurrentIY;
            _orthoController.Deactivate();
            UnwireAllAxisSync();
            _trackerPanel.Children.Clear();
            _axisTrackers.Clear();

            // A fresh dataset never inherits a stale Composite chrome/state from the
            // previous one; RestoreViewSettings (below) re-enters Composite mode explicitly
            // if the new data's metadata calls for it.
            ResetCompositeUiState();

            // Reset FrameIndex to 0 BEFORE swapping MatrixData.
            // If the new data has fewer frames than the current FrameIndex (e.g. single-frame
            // result of a "This frame only" crop replacing a multi-frame hyperstack),
            // the view would immediately attempt to render with the stale out-of-range index
            // and throw in the renderer before the line below corrects it.

            _view.FrameIndex = 0;
            _view.MatrixData = data;
            _view.FrameIndex = data?.ActiveIndex ?? 0;

            MatrixDataChanged?.Invoke(this, data);

            // Sync multi-frame UI first so SetMode sees the correct _isMultiFrame state
            bool isMultiFrame = data is { FrameCount: > 1 };
            _rangeBar.SetMultiFrame(isMultiFrame);
            UpdateExtractFrameAllowed();
            bool isHyperstack = data is { Axes.Count: > 1 };
            _view.ExtractDimensionAllowed = isHyperstack;

            // Value range mode across data updates:
            //   Fixed  → always sticky; keep mode and range values as-is.
            //   Others → apply default logic (All for InMemory multi-frame, Current otherwise).
            // On first load RestoreViewSettings may further override via mxplot.vr.* metadata.
            bool restoreVR = isFirstLoad || previousMode != ValueRangeMode.Fixed;
            if (restoreVR)
            {
                var defaultMode = data is { FrameCount: > 1, IsVirtual: false }
                    ? ValueRangeMode.All
                    : ValueRangeMode.Current;
                _rangeBar.SetMode(defaultMode);

                // SetMode's ModeChanged handler (MatrixPlotter.Initialization.cs) only calls
                // ApplyAllModeRange -- which is what seeds the "unscanned frame count" badge via
                // SetImperfect -- on its All-mode branch; the Current branch just scans the current
                // frame's own range and never touches it. So when defaultMode resolves to Current
                // (any virtual dataset, per the condition above), the badge is left at its unset
                // default and stays blank until the user happens to switch to All mode once. Seed
                // it explicitly here regardless of which mode won (a no-op for non-virtual data).
                if (data != null)
                    RefreshAllModeImperfectBadge(data);
            }

            if (data == null || data.Axes.Count == 0) //no data or single-frame data
            {
                _trackerPanel.IsVisible = false;
                CloseCacheMonitor();
                if (data != null) RestoreViewSettings(data, restoreVR, isFirstLoad);
                CaptureRenderSnapshot();
                CaptureScaleSnapshot(data);
                ClearAllDirty();
                if (data != null && SourcePath == null) { _neverSaved = true; IsModifiedChanged?.Invoke(this, EventArgs.Empty); }
                UpdateRenderRevertButtons();
                UpdateScaleRevertButton();
                RefreshInfoTab();
                SyncViewModelFromView();
                RefreshHistograms();
                RaiseRefreshed();
                return;
            }

            // Forward MatrixData.ActiveIndex changes to the view's FrameIndex.
            // Axis → DimensionStructure → MatrixData.ActiveIndex → ActiveIndexChanged → here.
            // Reads _currentData, not the "data" parameter above, so that re-pointing this same
            // delegate at a later payload's ActiveIndexChanged (UpdateProjectionData's lightweight
            // refresh path, which swaps in a new IMatrixData instance while _currentData is kept
            // current) picks up the live data instead of the original one this closure was built
            // for -- ActiveIndex/ActiveIndexChanged live per MatrixData<T> instance, so a stale
            // "data" read here would report a frozen value from an instance that stopped changing
            // the moment its Dimensions was disposed.
            _activeIndexHandler = (_, _) =>
            {
                _view.FrameIndex = _currentData!.ActiveIndex;
                if (_isCompositeMode) ApplyCompositeFrameIndices();
                _orthoController.UpdateFrameIndicator();
                // Fires for every axis uniformly, the frozen/orthogonal axis's own AxisTracker/
                // AxisIndicator included -- RefreshSlicesIfAxisChanged skips the recompute when
                // that's the only axis that moved, since it can't change what XZ/YZ/the XY-
                // projection window show (see its doc comment).
                _orthoController.RefreshSlicesIfAxisChanged();
                RefreshAllOverlayAnalysis();
                // All mode: the displayed global range must follow the new frame too.
                RefreshAllModeRange();
                // Current mode: update range bar to reflect the new frame's range
                if (_rangeBar.Mode == ValueRangeMode.Current)
                {
                    var (min, max) = _currentData.GetValueRange(_currentData.ActiveIndex);
                    using (_reentrancy.Begin(GuardContext.SyncApply))
                        _rangeBar.SetRange(min, max);
                }

                // Update histogram when frame changes (if settings panel is open)
                if (_lutModeDetails?.IsVisible == true && _histogramPlot != null)
                    UpdateHistogram();
            };
            data.ActiveIndexChanged += _activeIndexHandler;

            foreach (var axis in data.Axes)
                CreateAndWireAxisTracker(data, axis);

            _trackerPanel.IsVisible = true;
            CloseCacheMonitor();

            // Restore axis indices and frozen axis from resume snapshot (ResumeSettingsEnabled).
            if (resume != null)
            {
                foreach (var kv in _axisTrackers)
                {
                    if (resume.AxisIndices.TryGetValue(kv.Key, out int savedIdx))
                    {
                        int clamped = Math.Clamp(savedIdx, 0, kv.Value.Axis.Count - 1);
                        kv.Value.Axis.Index = clamped;
                    }
                }
                if (resume.FrozenAxisName != null && _axisTrackers.ContainsKey(resume.FrozenAxisName))
                {
                    _orthoViewRoomKept = orthoWasShowing;
                    try { SetOrthogonalView(resume.FrozenAxisName); }
                    finally { _orthoViewRoomKept = false; }
                    // Activation puts the crosshair at the centre; a view that was on screen goes back
                    // to the pixel it was on, clamped to the new data.
                    if (orthoWasShowing && crosshairIX >= 0 && crosshairIY >= 0)
                        _orthoController.MoveCrosshairTo(crosshairIX, crosshairIY);
                }
            }

            RestoreViewSettings(data, restoreVR, isFirstLoad);

            // Apply resumed VR settings on top of RestoreViewSettings (resume takes priority
            // over metadata-stored defaults when ResumeSettingsEnabled is true).
            if (resume != null && restoreVR)
            {
                if (resume.VrMode == ValueRangeMode.Fixed && !double.IsNaN(resume.VrMin))
                {
                    _view.IsFixedRange = true;
                    _view.FixedMin = resume.VrMin;
                    _view.FixedMax = resume.VrMax;
                    _rangeBar.SetMode(ValueRangeMode.Fixed);
                    _rangeBar.SetRange(resume.VrMin, resume.VrMax);
                }
                else
                {
                    _rangeBar.SetMode(resume.VrMode);
                }
            }

            CaptureRenderSnapshot();
            CaptureScaleSnapshot(data);
            ClearAllDirty();
            if (SourcePath == null) { _neverSaved = true; IsModifiedChanged?.Invoke(this, EventArgs.Empty); }
            UpdateRenderRevertButtons();
            UpdateScaleRevertButton();
            UpdateStatusBar();
            RefreshInfoTab();
            SyncViewModelFromView();
            RefreshHistograms();
            RaiseRefreshed();
        }

        /// <summary>
        /// Recomputes the histogram panels for the data now on screen, gated on the panel actually
        /// being open. Called from every path that changes a window's content - <see cref="Refresh"/>,
        /// <see cref="SetMatrixData"/> and <see cref="UpdateProjectionData"/> - since none of the
        /// others refresh it: in a mode where the value range never moves (Fixed), the range-change
        /// handler that would otherwise cover it never fires, and the histogram sits on stale data.
        /// </summary>
        private void RefreshHistograms()
        {
            if (_lutModeDetails?.IsVisible == true && _histogramPlot != null)
                UpdateHistogram();
            UpdateCompositeHistograms();
        }

        /// <summary>
        /// Fires <see cref="Refreshed"/> with the <see cref="_isRefreshing"/> re-entrancy guard.
        /// Called from both <see cref="Refresh"/> and <see cref="SetMatrixData"/>.
        /// </summary>
        private void RaiseRefreshed()
        {
            if (_isRefreshing) return;
            _isRefreshing = true;
            try { Refreshed?.Invoke(this, EventArgs.Empty); }
            finally { _isRefreshing = false; }
        }

        /// <summary>
        /// Subscribes to <see cref="Axis.IndexChanged"/>/<see cref="Axis.ScaleChanged"/> so that
        /// programmatic changes to <paramref name="axis"/> — not just AxisTracker slider drags or
        /// InfoTab text-box edits — broadcast to an active <see cref="MatrixPlotterSyncGroup"/>.
        /// <see cref="GuardContext.SyncApply"/> is excluded so an inbound sync application doesn't
        /// re-broadcast; <see cref="GuardContext.Initializing"/> is excluded so internal setup
        /// (resume-restore, metadata-restore, scale revert) never spuriously broadcasts. Paired
        /// with <see cref="UnwireAllAxisSync"/>.
        /// </summary>
        private void WireAxisSync(Axis axis)
        {
            EventHandler indexHandler = (_, _) =>
            {
                if (_reentrancy.IsActive(GuardContext.SyncApply | GuardContext.Initializing)) return;
                SyncAxisIndexChanged?.Invoke(this, (axis.Name, axis.Index));
            };
            EventHandler scaleHandler = (_, _) =>
            {
                if (_reentrancy.IsActive(GuardContext.SyncApply | GuardContext.Initializing)) return;
                if (axis.IsIndexBased) return; // Min/Max meaningless; SyncApplyScale rejects these anyway.
                SyncScaleChanged?.Invoke(this, (axis.Name, ScaleParameter.Min, axis.Min));
                SyncScaleChanged?.Invoke(this, (axis.Name, ScaleParameter.Max, axis.Max));
            };
            axis.IndexChanged += indexHandler;
            axis.ScaleChanged += scaleHandler;
            _axisSyncHandlers[axis] = (indexHandler, scaleHandler);
        }

        /// <summary>
        /// AxisTracker の … AxisConfig メニューから発火するイベントをワイヤリングする。
        /// <list type="bullet">
        /// <item><see cref="AxisTracker.RenameAxisRequested"/> → <see cref="RenameAxisAsync"/></item>
        /// <item><see cref="AxisTracker.ScaleSettingRequested"/> → ハンバーガーメニューの Scale タブを開く</item>
        /// <item><see cref="AxisTracker.CompositeModeRequested"/> → <see cref="EnterCompositeMode"/>（全軸で到達可能。
        /// 実数スケールを持つ軸（<c>!axis.IsIndexBased</c>）の場合はスケール喪失の確認ダイアログを先に出す。
        /// さらに、別の軸が既にComposite recipeを持っている（保存済みメタデータ、または一度Composite
        /// してLUTに戻った後の生存中フィールド、のいずれか）場合は<see cref="CompositeAxisOverwriteConfirmDialog"/>
        /// でrecipe破棄の確認を挟む——<c>mxplot.composite.*</c>キーは軸名で名前空間化されていないため、
        /// 切り替えは無条件に前の軸のrecipeを消す。詳細は<see cref="FindConflictingCompositeAxisName"/>）</item>
        /// </list>
        /// </summary>
        private void WireAxisConfigButtons(AxisTracker tracker, IMatrixData data, Axis axis)
        {
            tracker.RenameAxisRequested   += async (_, _) => await RenameAxisAsync(data, axis);
            tracker.ScaleSettingRequested += (_, _) => 
            {
                if (_menuPanel == null)
                    _menuPanel = BuildMenuPanel();
                ShowMenuPanel();
                if (_scaleTabBody?.Parent is ScrollViewer sv &&
                    sv.Parent is TabItem ti &&
                    ti.Parent is TabControl tc)
                {
                    tc.SelectedItem = ti;
                }
            };
            tracker.CompositeModeRequested += async (_, _) =>
            {
                if (!axis.IsIndexBased && !await ScaleLossConfirmDialog.ShowAsync(this, axis.Name))
                    return;
                string? conflictAxisName = FindConflictingCompositeAxisName(axis.Name);
                if (conflictAxisName != null
                    && !await CompositeAxisOverwriteConfirmDialog.ShowAsync(this, conflictAxisName, axis.Name))
                    return;
                EnterCompositeMode(axis);
            };
        }

        /// <summary>
        /// Returns the name of another axis whose Composite recipe would be discarded by
        /// compositing <paramref name="newAxisName"/> next, or <c>null</c> if there is none.
        /// <para>
        /// Two independent sources can hold "another axis's recipe", and only one may apply at a
        /// time (metadata is only populated while live Composite state is absent, see below):
        /// </para>
        /// <list type="bullet">
        /// <item><b>Saved metadata</b> (<c>mxplot.composite.axis</c>) -- set when a file was loaded
        /// with saved Composite state that has not yet been superseded this session.</item>
        /// <item><b>Live in-memory state</b> (<c>_compositeRecipes</c> / <c>_compositeAxisDimIndex</c>)
        /// -- once <see cref="EnterCompositeMode"/> runs for some axis, <see cref="ExitCompositeMode"/>
        /// (switching back to LUT) does <b>not</b> clear these fields, only <c>ResetCompositeUiState</c>
        /// does (a full data swap). So "Composite axis A, exit to LUT, Composite axis B" still silently
        /// overwrites A's recipe unless caught here -- and by the time this runs, <c>SaveViewSettings</c>
        /// has already wiped the metadata key for A on exit, so only the live fields still know about it.</item>
        /// </list>
        /// <c>internal</c> (not <c>private</c>) so headless tests can exercise this decision directly
        /// without going through the confirmation dialog itself.
        /// </summary>
        internal string? FindConflictingCompositeAxisName(string newAxisName)
        {
            if (_currentData == null) return null;

            if (_currentData.Metadata.TryGetValue(KeyCompositeAxis, out string? savedAxisName)
                && !string.IsNullOrEmpty(savedAxisName)
                && !string.Equals(savedAxisName, newAxisName, StringComparison.OrdinalIgnoreCase))
                return savedAxisName;

            if (_compositeRecipes.Count > 0 && _compositeAxisDimIndex >= 0
                && _compositeAxisDimIndex < _currentData.Dimensions.AxisCount)
            {
                string liveAxisName = _currentData.Dimensions[_compositeAxisDimIndex].Name;
                if (!string.Equals(liveAxisName, newAxisName, StringComparison.OrdinalIgnoreCase))
                    return liveAxisName;
            }

            return null;
        }

        /// <summary>Unsubscribes every handler registered via <see cref="WireAxisSync"/> and clears the map.</summary>
        private void UnwireAllAxisSync()
        {
            foreach (var kv in _axisSyncHandlers)
            {
                kv.Key.IndexChanged -= kv.Value.IndexHandler;
                kv.Key.ScaleChanged -= kv.Value.ScaleHandler;
            }
            _axisSyncHandlers.Clear();
        }

        /// <summary>
        /// Clears and rebuilds the axis tracker panel from <paramref name="data"/>.
        /// Called after <see cref="IMatrixData.DefineDimensions"/> replaces axis objects
        /// (e.g. when a specialized axis is downgraded to a plain <see cref="Axis"/> on rename).
        /// </summary>
        private void RebuildTrackerPanel(IMatrixData data)
        {
            _orthoController.Deactivate();
            // ResetCompositeUiState below drops this window to LUT mode, but only ExitCompositeMode
            // used to tell the orthogonal controller. Left alone it kept the old Composite shape,
            // so once the view was frozen again the side views rendered Composite under a LUT-mode
            // MainView. Done right after Deactivate() so the controller has no data to recompute.
            _orthoController.SetCompositeState(false, -1, 0, null, BlendMode.Additive);
            UnwireAllAxisSync();
            _trackerPanel.Children.Clear();
            _axisTrackers.Clear();
            ResetCompositeUiState();
            foreach (var axis in data.Axes)
                CreateAndWireAxisTracker(data, axis);
            _trackerPanel.IsVisible = data.Axes.Count > 0;
        }

        /// <summary>
        /// Creates one <see cref="AxisTracker"/> for <paramref name="axis"/>, adds it to
        /// <see cref="_trackerPanel"/>/<see cref="_axisTrackers"/>, and wires every event it fires --
        /// the Config-menu events (<see cref="WireAxisConfigButtons"/>), the Freeze button
        /// (<see cref="WireFreezeButton"/>), Sync-broadcast (<see cref="WireAxisSync"/>), the Time
        /// axis's animation interval, and the drag-overlay text (<c>SliderDragStarted</c>/
        /// <c>SliderPointerEntered</c>/<c>IndexChanged</c> -> <see cref="UpdateAxisDragOverlay"/>;
        /// <c>SliderDragEnded</c>/<c>SliderPointerExited</c> -> <see cref="HideAxisDragOverlay"/>,
        /// once neither a drag nor a hover remains).
        /// <para>
        /// Both places that build trackers from scratch -- the initial loop in
        /// <see cref="SetMatrixData"/> and this method's own caller, <see cref="RebuildTrackerPanel"/>
        /// -- must call this same method rather than duplicate the wiring: the two loops drifting out
        /// of sync is exactly what left <see cref="RebuildTrackerPanel"/>'s trackers without the
        /// drag-overlay handlers before this method existed. That gap went unnoticed for a long time
        /// because <see cref="RebuildTrackerPanel"/> used to run only on the narrow "axis downgraded
        /// on rename" path; generalizing Composite to any axis means it now also runs on every
        /// first-time promotion of a not-yet-tagged axis, which made the gap easy to hit.
        /// </para>
        /// </summary>
        private void CreateAndWireAxisTracker(IMatrixData data, Axis axis)
        {
            var tracker = new AxisTracker(axis);
            if (axis.Name.Equals("Time", StringComparison.OrdinalIgnoreCase) && axis.Step > 0)
            {
                // Special case for time axis: convert step to milliseconds and set AnimationInterval
                string unit = axis.Unit.ToLowerInvariant();
                int ms = unit switch
                {
                    "s" => (int)Math.Round(axis.Step * 1000.0),
                    "ms" => (int)Math.Round(axis.Step),
                    _ => 0
                };
                if (ms > 0)
                    tracker.AnimationInterval = ms;
            }

            _trackerPanel.Children.Add(tracker);
            _axisTrackers[axis.Name] = tracker;
            WireFreezeButton(tracker, axis);
            tracker.FreezeButton.IsVisible = !ReceivesNewDataInstances;
            WireAxisSync(axis);
            WireAxisConfigButtons(tracker, data, axis);
            bool isDragging = false;
            bool isHovering = false;
            tracker.SliderDragStarted += (_, _) =>
            {
                isDragging = true;
                UpdateAxisDragOverlay(tracker);
            };
            tracker.IndexChanged += (_, _) =>
            {
                if (_isDraggingAxisTracker) UpdateAxisDragOverlay(tracker);
            };
            tracker.SliderDragEnded += (_, _) =>
            {
                isDragging = false;
                if (!isHovering) HideAxisDragOverlay();
            };
            tracker.SliderPointerEntered += (_, _) =>
            {
                isHovering = true;
                UpdateAxisDragOverlay(tracker);
            };
            tracker.SliderPointerExited += (_, _) =>
            {
                isHovering = false;
                // A drag captures the pointer, so it keeps changing the index (and firing IndexChanged)
                // even once the pointer strays outside the slider's bounds -- don't hide the overlay on
                // this exit while that's still happening, or it would flicker off and straight back on.
                if (!isDragging) HideAxisDragOverlay();
            };
        }


        /// <summary>
        /// Updates the animation interval for the Time axis based on its Step and Unit.
        /// </summary>
        /// <param name="axis">The axis to update. If null, the Time axis from the current data is used.</param>
        /// <param name="showNotice">Whether to show a notice with the updated interval.</param>
        /// <returns>True if the interval was updated; otherwise, false.</returns>
        private bool TryUpdateTimeAxisAnimationInterval(Axis? axis = null, bool showNotice = false)
        {
            axis ??= _currentData?.Axes.FirstOrDefault(a =>
                a.Name.Equals("Time", StringComparison.OrdinalIgnoreCase));

            if (axis == null || axis.Step <= 0)
                return false;

            if (!axis.Name.Equals("Time", StringComparison.OrdinalIgnoreCase))
                return false;

            bool isSeconds = axis.Unit.Equals("s", StringComparison.OrdinalIgnoreCase);
            bool isMilliseconds = axis.Unit.Equals("ms", StringComparison.OrdinalIgnoreCase);
            if (!isSeconds && !isMilliseconds)
                return false;

            int intervalMs = isSeconds
                ? (int)Math.Round(axis.Step * 1000.0)
                : (int)Math.Round(axis.Step);

            if (intervalMs <= 0)
                return false;

            if (!_axisTrackers.TryGetValue(axis.Name, out var tracker))
                return false;

            if (tracker.AnimationInterval == intervalMs)
                return false;

            tracker.AnimationInterval = intervalMs;
            if (showNotice)
                ShowToast($"Animation interval: {intervalMs} ms");
            return true;
        }

        /// <summary>
        /// Re-derives the All-mode global range from the current pixel content and carries it to
        /// the side views when it moved. No-op in every other mode.
        /// </summary>
        /// <remarks>
        /// Only All needs this. Fixed is user-entered and must never move on its own; ROI is
        /// re-derived from <see cref="RefreshAllOverlayAnalysis"/>; and Current needs no wiring at
        /// all, because the renderer computes that range itself to map the LUT and reports it back
        /// through <see cref="MxView.AutoRangeComputed"/>. All renders with
        /// <see cref="MxView.IsFixedRange"/> set, so the renderer reads <c>FixedMin</c>/<c>FixedMax</c>
        /// and derives nothing - if this does not run, the numbers simply stay where they were.
        /// <para>
        /// The cost tracks what the caller dirtied rather than the dataset size:
        /// <see cref="MatrixData{T}.GetArray"/> invalidates a frame's cached range as it hands the
        /// buffer out, and <c>GetGlobalValueRange(forceRefresh: true)</c> rescans only invalid
        /// entries - once per unique buffer, not per frame. An untouched dataset is a walk over the
        /// cache; a wholesale rewrite pays for a full rescan, which is what All asks for.
        /// </para>
        /// <para>
        /// Virtual data stays on the cached-only path inside <see cref="ApplyAllModeRange"/> and
        /// reports the shortfall as imperfect, so it never stalls the window on MMF reads. Only the
        /// active frame is forced, since in All mode nothing else would ever pull it through. A
        /// writable Virtual dataset rewritten wholesale therefore narrows to that one frame and
        /// behaves like Current until the rest is scanned - accepted, and flagged by the asterisk.
        /// </para>
        /// </remarks>
        private void RefreshAllModeRange()
        {
            var data = _currentData;
            if (data == null) return;

            if (_rangeBar.Mode != ValueRangeMode.All)
            {
                // Not currently displaying the All-mode range, but the mode dropdown's "unscanned
                // frame count" badge/tooltip is still user-visible at any time, and the per-frame
                // range cache it reads from keeps shrinking incidentally as frames are viewed in
                // Current mode (the GetValueRange(ActiveIndex) call below/elsewhere populates it).
                // Keep that badge live too, without touching the displayed range -- that's All
                // mode's alone to own.
                RefreshAllModeImperfectBadge(data);
                return;
            }

            if (data.IsVirtual)
                data.GetValueRange(data.ActiveIndex); // caches this frame's range (MMF access, usually fast)

            double prevMin = _view.FixedMin, prevMax = _view.FixedMax;
            ApplyAllModeRange();

            // Side views hold their own fixed range, fed by SyncRenderSettings. Current mode gets
            // that for free via AutoRangeComputed; All has no such feedback, so push it here - and
            // only on an actual move, so a steady dataset does not re-render them every refresh.
            if ((_view.FixedMin != prevMin || _view.FixedMax != prevMax)
                && (_orthoPanel.ShowBottom || _orthoPanel.ShowRight))
                _orthoController.SyncRenderSettings();
        }

        /// <summary>
        /// Updates just the <see cref="ValueRangeBar"/>'s "unscanned frame count" badge/tooltip
        /// from the current cache state (cheap, cache-only lookup -- no scanning), without touching
        /// the actually-displayed range. Called while browsing in a mode other than All so the mode
        /// dropdown's count doesn't go stale until the user happens to switch back to All.
        /// </summary>
        private void RefreshAllModeImperfectBadge(IMatrixData data)
        {
            if (!data.IsVirtual && _valueRangeScanCts == null && !ReferenceEquals(_valueRangeScanDeclinedFor, data))
            {
                // Selecting All on non-Virtual data runs a full scan (see ApplyAllModeRange), so it is
                // never imperfect. Clear explicitly rather than just returning: IsVirtual is dynamic
                // for non-MMF backends (e.g. TIFF Lazy decode turns non-Virtual once fully cached),
                // and a count set while it was still filling would otherwise stay on the menu.
                // While a background scan runs, or after the user cancelled one, fall through and
                // report what is actually cached instead.
                _rangeBar.SetImperfect(false, 0);
                _rangeBar.SetFullScanAvailable(false);
                return;
            }

            int valueMode = data.ElementType.ClampMode((int)_view.ComplexValueMode);

            int invalidCount;
            if (valueMode == 0)
            {
                data.GetGlobalValueRange(out var invalids, false);
                invalidCount = invalids.Count;
            }
            else
            {
                var complexData = (MatrixData<System.Numerics.Complex>)data;
                complexData.GetGlobalValueRange(valueMode, out var invalids, false);
                invalidCount = invalids.Count;
            }

            _rangeBar.SetImperfect(invalidCount > 0, invalidCount);
            // Manual full-scan button: only meaningful for a backend that ApplyAllModeRange never
            // scans automatically on its own (IsVirtual == true covers both MMF, which never
            // auto-scans, and a still-filling Lazy-decode backend). Once IsVirtual flips false --
            // e.g. a Lazy-decode backend finishing its background fill -- this quietly goes false
            // too, hiding the button; the automatic background scan (DeferFullValueRangeScan)
            // takes over from there.
            _rangeBar.SetFullScanAvailable(data.IsVirtual);
        }

        /// <summary>
        /// Applies the global value range to the view and updates the imperfect state.
        /// For non-Virtual data: full scan (forceRefresh=true) -- synchronous when small, otherwise
        /// started in the background (see <see cref="DeferFullValueRangeScan"/>) with the cached-only
        /// result shown meanwhile.
        /// For Virtual data: cached-only lookup (forceRefresh=false); shows imperfect warning when some frames are not yet scanned.
        /// </summary>
        private void ApplyAllModeRange()
        {
            var data = _currentData;
            if (data == null) return;

            double min, max;
            bool imperfect;

            // For a multi-mode element type: use the current display mode; for a single-mode type
            // (the common case): always mode 0.
            int valueMode = data.ElementType.ClampMode((int)_view.ComplexValueMode);

            int invalidCount = 0;
            // Non-Virtual data with many unscanned frames (e.g. a fully cached Lazy decode) scans in
            // the background instead of here; until it finishes, show what is cached, like Virtual.
            if (data.IsVirtual || DeferFullValueRangeScan(data))
            {
                if (valueMode == 0)
                {
                    // Non-Complex or Magnitude mode: use interface method
                    (min, max) = data.GetGlobalValueRange(out var invalids, false);
                    invalidCount = invalids.Count;
                }
                else
                {
                    // Complex with non-Magnitude mode: use typed extension
                    var complexData = (MatrixData<System.Numerics.Complex>)data;
                    (min, max) = complexData.GetGlobalValueRange(valueMode, out var invalids, false);
                    invalidCount = invalids.Count;
                }
                imperfect = invalidCount > 0;
            }
            else
            {
                // InMemory: synchronous full scan; subsequent calls are fast due to caching
                if (valueMode == 0)
                {
                    (min, max) = data.GetGlobalValueRange(out _, true);
                }
                else
                {
                    var complexData = (MatrixData<System.Numerics.Complex>)data;
                    (min, max) = complexData.GetGlobalValueRange(valueMode, out _, true);
                }
                imperfect = false;
            }

            if (!double.IsNaN(min))
            {
                _view.FixedMin = min;
                _view.FixedMax = max;
                _rangeBar.SetRange(min, max);
            }
            _rangeBar.SetImperfect(imperfect, invalidCount);
            _rangeBar.SetFullScanAvailable(data.IsVirtual); // see the matching note in RefreshAllModeImperfectBadge
        }

        // Background scan for All on non-Virtual data with many unscanned frames -- typically a Lazy
        // decode that has just become fully cached, whose ranges are computed on request only. Below
        // these thresholds the scan stays synchronous, so small datasets never flash a progress bar.
        //
        // The pixel threshold is deliberately generous, because non-Virtual means the data is
        // already in RAM and a min/max pass over it is memory-bandwidth bound -- tens of
        // milliseconds for hundreds of megabytes. It only exists to keep a genuinely huge in-memory
        // dataset from freezing the window when the user switches to All; it is not meant to
        // second-guess ordinary image sizes.
        //
        // The old value of 16M put 4K RGB24 (3 channels x 8.29M = 24.9M) on the background path,
        // which broke live capture badly: every frame dirties the per-frame range cache, so All
        // mode restarted a scan ~30x a second, the status bar flickered between the progress bar and
        // the fps readout, and -- because the background path falls back to the cached-only lookup --
        // LUT mode permanently showed the "imperfect" asterisk for whichever channels were not the
        // active frame. All of that was an artefact of declining the scan, not a real shortfall.
        // Scanning 24.9M bytes synchronously is a few milliseconds and is exactly what All asks for.
        //
        // Note the unit is elements, not bytes, so the effective byte cost scales with the value
        // type (250M doubles is 2 GB). The frame-count threshold above covers most of that in
        // practice, since large high-precision datasets tend to be multi-frame.
        private const int BackgroundScanFrameThreshold = 1_000;
        private const long BackgroundScanPixelThreshold = 250_000_000;
        private CancellationTokenSource? _valueRangeScanCts;  // non-null while a scan runs
        private IMatrixData? _valueRangeScanDeclinedFor;     // cancelled by the user; cached-only until a mode is chosen again

        /// <summary>
        /// Returns <see langword="true"/> when a caller about to force a full range scan on
        /// non-Virtual data must use the cached-only lookup instead: a background scan is running
        /// (it re-applies the ranges when done), has just been started, or was cancelled for this data.
        /// </summary>
        private bool DeferFullValueRangeScan(IMatrixData data)
        {
            if (data.IsVirtual) return false; // Virtual callers already use the cached-only lookup
            if (_valueRangeScanCts != null || ReferenceEquals(_valueRangeScanDeclinedFor, data)) return true;
            // _progressActive, not _progressBar.IsVisible: a session that has not been revealed yet
            // still owns the status bar (see the ProgressRevealDelay field group).
            if (_progressActive) return false; // another operation owns the status bar

            data.GetGlobalValueRange(out var invalids, forceRefresh: false);
            if (invalids.Count < BackgroundScanFrameThreshold
                && (long)invalids.Count * data.XCount * data.YCount < BackgroundScanPixelThreshold)
                return false;

            data.GetValueRange(data.ActiveIndex); // so the renderer never reads a range the worker is writing
            _ = RunValueRangeScanAsync(data, invalids);
            return true;
        }

        /// <summary>
        /// Handles the 🔄 button on any range bar (LUT toolbar or Composite header): confirms with
        /// the user, then scans every frame whose range is not cached yet. The work is dataset-wide,
        /// so which bar asked for it makes no difference.
        /// </summary>
        private async Task RequestFullValueRangeScanAsync()
        {
            // Meaningless for the packed-ARGB projection view, same guard as SearchMin/Max.
            if (IsColorCodedProjectionChild) return;
            var data = _currentData;
            if (data == null || _valueRangeScanCts != null) return;

            if (!await FullValueRangeScanConfirmDialog.ShowAsync(this)) return;
            // The window may have loaded different data, or closed, while the dialog was open.
            if (!ReferenceEquals(_currentData, data) || _valueRangeScanCts != null) return;

            data.GetGlobalValueRange(out var invalids, false); // cached-only: what's left to scan
            if (invalids.Count == 0) return; // finished (e.g. background fill) while the dialog was open
            data.GetValueRange(data.ActiveIndex); // keep the renderer's frame off the worker's write path, same as DeferFullValueRangeScan
            _ = RunValueRangeScanAsync(data, invalids);
        }

        private async Task RunValueRangeScanAsync(IMatrixData data, List<int> invalids)
        {
            var cts = new CancellationTokenSource();
            _valueRangeScanCts = cts;
            var progress = BeginProgress("Scanning value range…", blockInput: true, cts);
            bool cancelled;
            try
            {
                progress.Report(-invalids.Count);
                cancelled = await Task.Run(() =>
                {
                    int step = Math.Max(1, invalids.Count / 200);
                    for (int k = 0; k < invalids.Count; k++)
                    {
                        if (cts.IsCancellationRequested) return true;
                        data.GetValueRange(invalids[k]);
                        if (k % step == 0) progress.Report(k);
                    }
                    return false;
                });
            }
            catch (Exception ex) // e.g. the data was disposed as the window closed
            {
                Debug.WriteLine($"[MatrixPlotter] Value-range scan failed: {ex.Message}");
                cancelled = true;
            }
            finally
            {
                _valueRangeScanCts = null;
                EndProgress();
                cts.Dispose();
            }

            if (!ReferenceEquals(_currentData, data)) return;
            if (cancelled) _valueRangeScanDeclinedFor = data; // keep All with the partial range and "*"
            RefreshVirtualDependentState();
        }

        private void CancelValueRangeScan()
        {
            _valueRangeScanCts?.Cancel();
            _valueRangeScanDeclinedFor = null;
        }

        /// <summary>
        /// Builds the per-bin color array for the histogram: the current LUT resampled to
        /// <paramref name="level"/> levels, reversed if <see cref="MxView.IsInvertedColor"/> is set. Shared by
        /// <see cref="UpdateHistogram"/> (full recompute) and <see cref="UpdateHistogramColors"/>
        /// (recolor only) since palette/invert changes affect only this array, never the bins.
        /// </summary>
        private int[] BuildHistogramLutColors(int level)
        {
            var lut = _view.Lut;
            var effectiveLut = (lut != null && lut.Levels != level) ? lut.Resample(level) : lut;
            var aRgbs = effectiveLut?.AsSpan().ToArray() ?? new int[level];
            if (_view.IsInvertedColor) Array.Reverse(aRgbs);
            return aRgbs;
        }

        /// <summary>
        /// Recolors the histogram bars in place for a LUT palette selection or invert-toggle
        /// change, without rescanning pixel data. Which named LUT is selected, and whether it's
        /// inverted, affect only the per-bin color -- never the bin count or the data/view range --
        /// unlike a Level or Range change, where the bin count formula in
        /// <see cref="UpdateHistogram"/> itself depends on those values and a rescan is required.
        /// </summary>
        private void UpdateHistogramColors()
        {
            if (_histogramPlot == null || _currentData == null) return;
            int level = _view.LutDepth;
            if (level <= 0) return;
            _histogramPlot.SetLut(BuildHistogramLutColors(level));
        }

        /// <summary>
        /// Requests a histogram recompute for the current frame's data and LUT. Called when the
        /// settings panel is opened or when Range/Level/frame changes while the panel is visible.
        /// </summary>
        /// <remarks>
        /// Coalescing dirty-flag + single-in-flight loop, not cancel-and-restart: an earlier
        /// version cancelled any still-running computation and started a fresh one on every call,
        /// which meant a computation slower than the caller's own call rate (e.g. Refresh's 5 Hz
        /// histogram throttle against a large Live camera frame) could NEVER finish -- always
        /// pre-empted before it got to paint anything. This version instead lets whatever is
        /// running finish, and re-runs at most once more immediately afterward if a newer request
        /// arrived meanwhile (<see cref="_lutHistogramDirty"/>) -- so the histogram is always
        /// exactly one computation's worth of latency behind the latest data, never stuck forever,
        /// and settles correctly on the final frame once requests stop arriving.
        /// </remarks>
        private async void UpdateHistogram()
        {
            _lutHistogramDirty = true;
            if (_lutHistogramRunning) return;
            _lutHistogramRunning = true;
            try
            {
                while (_lutHistogramDirty)
                {
                    _lutHistogramDirty = false;
                    await UpdateHistogramOnceAsync();
                }
            }
            finally
            {
                _lutHistogramRunning = false;
            }
        }

        /// <summary>
        /// One histogram computation, always run to completion (see <see cref="UpdateHistogram"/>'s
        /// own doc comment for why this is never cancelled mid-flight). Runs the actual binning on
        /// a background thread to avoid blocking the UI.
        /// Mode-specific behavior:
        /// - Fixed: preserves plot zoom, uses valueRange for badge base (1x = plotRange matches valueRange).
        ///   Range bar changes only update viewRange (red lines), not plotRange.
        /// - Roi: preserves plot zoom, uses valueRange for badge base. viewRange (red lines) follows ROI statistics.
        ///   ROI movement only updates viewRange, not plotRange. Behaves like Fixed mode for histogram.
        /// - Current/Auto: resets plot zoom to 1:1 with valueRange, uses valueRange for badge base.
        /// - All: resets plot zoom to 1:1 with viewRange, uses viewRange for badge base (1x = plotRange matches viewRange from range bar).
        /// </summary>
        private async Task UpdateHistogramOnceAsync()
        {
            if (_histogramPlot == null || _currentData == null) return;

            int level = _view.LutDepth;

            // Guard against invalid LUT depth
            if (level <= 0)
            {
                Debug.WriteLine($"[UpdateHistogram] Invalid LutDepth: {level}");
                return;
            }

            var aRgbs = BuildHistogramLutColors(level);

            try
            {
                // Determine the view range (red lines / LUT application range)
                // Read from _rangeBar which is the authoritative source for all modes
                double viewMin, viewMax;
                if (_rangeBar.Mode == ValueRangeMode.Fixed)
                {
                    viewMin = _view.FixedMin;
                    viewMax = _view.FixedMax;
                }
                else
                {
                    // For All/Current/Roi: _rangeBar has already been updated with the correct range
                    // Avoid redundant ScanCurrentFrameRange() calls
                    viewMin = _rangeBar.DisplayedMinValue;
                    viewMax = _rangeBar.DisplayedMaxValue;
                    Debug.WriteLine($"[UpdateHistogram] {_rangeBar.Mode} mode: viewMin={viewMin:F3}, viewMax={viewMax:F3} (from _rangeBar)");
                }

                int frameIndex = _currentData.ActiveIndex;
                var data = _currentData;  // Capture for background thread
                int valueMode = DisplayedValueMode;

                // Calculate bin count parameters on UI thread
                double viewRange = Math.Max(1e-9, viewMax - viewMin);

                // Run heavy computation on background thread
                var (valueMin, valueMax, histogram) = await Task.Run(() =>
                {
                    // Determine the histogram calculation range (actual data range)
                    double vMin, vMax;
                    if (data.ElementType.ValueModeCount > 1)
                        (vMin, vMax) = data.GetValueRange(frameIndex, valueMode);
                    else
                        (vMin, vMax) = data.GetValueRange(frameIndex);

                    // Calculate bin count: scale bins proportionally to the range ratio.
                    double dataRange = Math.Max(1e-9, vMax - vMin);
                    int bins = (int)Math.Ceiling(level * (dataRange / viewRange));
                    bins = Math.Clamp(bins, 3, 4096);

                    // Create histogram
                    int[] hist;
                    if (data is MatrixData<System.Numerics.Complex> complexData)
                    {
                        hist = complexData.CreateHistogram(frameIndex, bins, valueMode, null, vMin, vMax);
                    }
                    else
                    {
                        hist = data.CreateHistogram(frameIndex, bins, vMin, vMax);
                    }

                    return (vMin, vMax, hist);
                });

                // Update UI on UI thread
                // Fixed/Roi mode: preserves plot zoom (user/ROI-controlled window), viewRange follows LUT range
                // Current/All: reset plot to 1:1 with valueRange/viewRange (data-driven window)
                bool preservePlot = _rangeBar.Mode == ValueRangeMode.Fixed || _rangeBar.Mode == ValueRangeMode.Roi;
                bool useViewRangeAsBase = _rangeBar.Mode == ValueRangeMode.All;
                Debug.WriteLine($"[UpdateHistogram] Before SetHistogram: " +
                    $"valueMin={valueMin:F3}, valueMax={valueMax:F3}, " +
                    $"viewMin={viewMin:F3}, viewMax={viewMax:F3}, " +
                    $"preservePlot={preservePlot}, useViewRangeAsBase={useViewRangeAsBase}");
                _histogramPlot.SetHistogram(histogram, valueMin, valueMax, viewMin, viewMax, aRgbs, preservePlot, useViewRangeAsBase);

            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UpdateHistogram] Error: {ex.Message}");
                Debug.WriteLine($"  LutDepth={level}, FrameIndex={_currentData.ActiveIndex}, DataType={_currentData.ElementType.Type.Name}");
            }
        }

        // ── Notice (transient status info) ───────────────────────────────────

        /// <summary>
        /// Displays a transient message in the status bar notice area (e.g., overlay dimensions).
        /// Pass <c>null</c> or empty string to clear.
        /// Safe to call from any thread.
        /// </summary>
        public void SetNotice(string? text)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => SetNotice(text));
                return;
            }
            // No longer cancels _toastCts: that coupling dates back to when ShowToast repurposed
            // this same _noticeText (see the dead overload below) and the two had to take turns.
            // ShowToast now owns its own separate _toastPanel, so the two are independent and a
            // status update here must not cut off an in-progress toast.
            _noticeText.Classes.Remove("toast");
            _noticeText.Opacity = 1.0;
            _noticeText.Text = text ?? string.Empty;
            // _progressRevealed, not _progressActive: this competes with the indicator for the
            // same strip of status bar, so it only has to yield once the indicator is really there.
            _noticeText.IsVisible = !string.IsNullOrEmpty(text) && !_progressRevealed;
        }

        /// <summary>
        /// Displays a transient toast message in the status bar notice area. Unlike
        /// <see cref="SetNotice"/>, which persists until explicitly cleared, this fades out on its
        /// own after a few seconds - suited to one-off confirmations (e.g. "file saved") that
        /// shouldn't linger over other status text.
        /// </summary>
        /// <param name="message"></param>
        public async void ShowToast(string message)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => ShowToast(message));
                return;
            }

            _toastCts?.Cancel();
            _toastCts = new CancellationTokenSource();
            var token = _toastCts.Token;

            // Cancellation here means either SetNotice cancelled us to show its own status text
            // (nothing further to do - it doesn't touch _toastPanel), or a newer ShowToast call
            // superseded us (which owns _toastPanel's state now and must not be clobbered). Only
            // hide the panel ourselves in the former case, i.e. while _toastCts still IS this call's
            // own CTS - if a newer call already replaced it, this reference will no longer match.
            void HideIfStillCurrent()
            {
                if (!ReferenceEquals(_toastCts, null) && _toastCts.Token.Equals(token))
                {
                    _toastPanel.IsVisible = false;
                    _toastPanel.Opacity = 0;
                }
            }

            if (_progressRevealed) return; // only yield once the indicator is really on screen

            _toastText.Text = message;
            _toastPanel.IsVisible = true;
            _toastPanel.Opacity = 0;

            var tt = _toastPanel.RenderTransform as TranslateTransform ?? new TranslateTransform(0, 12);
            _toastPanel.RenderTransform = tt;
            tt.Y = 12;

            // slide-in + fade-in (180ms)
            for (int i = 1; i <= 12; i++)
            {
                if (token.IsCancellationRequested) { HideIfStillCurrent(); return; }
                double t = i / 12.0;
                _toastPanel.Opacity = t;
                tt.Y = (1.0 - t) * 12.0;
                await Task.Delay(15, CancellationToken.None);
            }

            // hold
            try { await Task.Delay(2800, token); }
            catch (OperationCanceledException) { HideIfStillCurrent(); return; }

            // slide-out + fade-out (240ms)
            for (int i = 8; i >= 0; i--)
            {
                if (token.IsCancellationRequested) { HideIfStillCurrent(); return; }
                double t = i / 8.0;
                _toastPanel.Opacity = t;
                tt.Y = (1.0 - t) * 8.0;
                await Task.Delay(30, CancellationToken.None);
            }

            _toastPanel.IsVisible = false;
            _toastPanel.Opacity = 0;
            tt.Y = 12;
        }

        /*
        private async void ShowToast(string message)
        {
            _toastCts?.Cancel();
            _toastCts = new CancellationTokenSource();
            var cts = _toastCts;
            _noticeText.Classes.Add("toast");
            _noticeText.Text = message;
            _noticeText.Opacity = 1.0;
            _noticeText.IsVisible = !_progressRevealed;
            try
            {
                await Task.Delay(1500, cts.Token);
                for (int step = 9; step >= 0; step--)
                {
                    if (cts.IsCancellationRequested) return;
                    _noticeText.Opacity = step / 10.0;
                    await Task.Delay(60, cts.Token);
                }
            }
            catch (OperationCanceledException) { return; }
            _noticeText.IsVisible = false;
            _noticeText.Classes.Remove("toast");
            _noticeText.Text = string.Empty;
            _noticeText.Opacity = 1.0;
            
        }
        */



        private void UpdateStatusBar()
        {

            var data = _view.MatrixData;
            if (data == null)
            {
                _infoText.Text = string.Empty;
                _virtualBadge.IsVisible = false;
                _zoomText.Text = string.Empty;
                return;
            }

            string zoomStr = _view.IsFitToView
                ? $"|  {_view.Zoom * 100:0}% [Fit]"
                : $"|  {_view.Zoom * 100:0}%";

            long totalBytes = 1L * data.FrameCount * data.XCount * data.YCount * data.ElementSize;
            string sizeStr = totalBytes switch
            {
                >= 1L << 30 => $"{totalBytes / (1024.0 * 1024.0 * 1024.0):F1} GB",
                >= 1L << 20 => $"{totalBytes / (1024.0 * 1024.0):F1} MB",
                >= 1L << 10 => $"{totalBytes / 1024.0:F1} KB",
                _ => $"{totalBytes} B"
            };

            // A multi-mode type shows the mode it is displayed in, e.g. "Complex (Mag)" or "Vector3 (Length)".
            var elementType = data.ElementType;
            string typeLabel = elementType.Name;
            string? modeName = null;
            if (elementType.ValueModeCount > 1)
            {
                int mode = _view.ShownValueMode(data);
                modeName = elementType.ValueModes[mode].Name;
                // Complex's two long mode names are shortened to keep the status bar compact.
                string shortName = data is MatrixData<System.Numerics.Complex>
                    ? (ComplexValueMode)mode switch
                    {
                        ComplexValueMode.Magnitude => "Mag",
                        ComplexValueMode.Imaginary => "Imag",
                        _ => modeName,
                    }
                    : modeName;
                typeLabel = $"{elementType.Name} ({shortName})";
            }

            _infoText.Text = $"[{typeLabel}]  {sizeStr}";
            string tooltip = $"{data.XCount}×{data.YCount}";
            if (data.FrameCount > 1) tooltip += $"  |  {data.FrameCount} frames";
            tooltip += $"  |  {elementType.Name}";
            if (modeName != null)
                tooltip += $"  |  Mode: {modeName}";
            ToolTip.SetTip(_infoText, tooltip);
            UpdateVirtualBadge(data);
            _zoomText.Text = $"  {zoomStr}";
            string zoomTip = _view.IsFitToView
                ? "Fit to view (double-click image to toggle)"
                : $"{_view.Zoom * 100:0.##}% (double-click image to fit)";
            ToolTip.SetTip(_zoomText, zoomTip + "\nClick here to set zoom / view size");
        }

        // Matches ValueRangeBar's "imperfect" amber (Color.FromRgb(255, 190, 0)) -- an established,
        // deliberately mid-tone warning color already proven readable on both light and dark themes
        // in this codebase, rather than a pure yellow that washes out on a light background.
        private static readonly IBrush CachedBadgeBrush = new SolidColorBrush(Color.FromRgb(255, 190, 0));

        /// <summary>
        /// Refreshes the "(Mapped)" / "(Cached NN%)" status-bar badge for the current backend.
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        ///   <item>MMF-backed (<see cref="IMatrixData.GetDiagnosticCacheableList"/> resolves to an
        ///   <see cref="IMmfFrameList"/>): "(Mapped)", colored by writability, clickable to open the
        ///   Cache Monitor. Its cache occupancy is not a "progress" signal (see
        ///   <see cref="ILazyDataSource.IsVirtual"/>'s remarks on <see cref="MmfFrames{T}"/>'s
        ///   override), so no percentage.</item>
        ///   <item>Any other on-demand backend (resolves, but not to an <see cref="IMmfFrameList"/>,
        ///   e.g. TIFF Lazy decode): "(Cached NN%)", amber, not clickable -- there is no generic
        ///   Cache Monitor for an arbitrary <see cref="ICacheableFrameList"/>. A
        ///   <see cref="_cachedBadgeTimer"/> keeps this live while background prefetch fills the
        ///   cache with the user not otherwise touching the view. Named "Cached", not "Loading" --
        ///   a bounded cache does not guarantee eventually reaching 100% for a very large dataset,
        ///   so the label must not promise completion it may never reach.</item>
        ///   <item>Plain in-memory data: badge hidden (<see cref="IMatrixData.IsVirtual"/> is false).</item>
        /// </list>
        /// </remarks>
        private void UpdateVirtualBadge(IMatrixData data)
        {
            _virtualBadge.IsVisible = data.IsVirtual;
            if (!data.IsVirtual)
            {
                StopCachedBadgeTimer();
                return;
            }

            bool writable = data.IsWritable;
            IBrush writabilityBrush = writable
                ? new SolidColorBrush(Color.FromRgb(220, 80, 80))   // red-ish for writable
                : Brushes.DodgerBlue;                                // blue for read-only

            var cacheable = data.GetDiagnosticCacheableList();

            if (cacheable is IMmfFrameList)
            {
                StopCachedBadgeTimer();
                _virtualBadge.Text = "(Mapped)";
                _virtualBadge.Foreground = writabilityBrush;
                _virtualBadge.Cursor = new Cursor(StandardCursorType.Hand);
                ToolTip.SetTip(_virtualBadge,
                    (writable ? "Memory-mapped frames (Writable)" : "Memory-mapped frames (Read-Only)")
                    + "\nClick to open back-end Cache Monitor");
                return;
            }

            if (cacheable != null)
            {
                int stored = cacheable.GetCacheStatus().CachedIndices.Count;
                int pct = data.FrameCount > 0 ? (int)(100.0 * stored / data.FrameCount) : 0;
                _virtualBadge.Text = $"(Cached {pct}%)";
                _virtualBadge.Foreground = CachedBadgeBrush;
                _virtualBadge.Cursor = Cursor.Default;
                ToolTip.SetTip(_virtualBadge,
                    $"On-demand decode backend -- {stored}/{data.FrameCount} frames cached in RAM\n"
                    + "(decoded from disk on first access; no Cache Monitor for this backend)");
                StartCachedBadgeTimer();
                return;
            }

            // IsVirtual but neither diagnostic accessor resolved -- shouldn't normally happen, but
            // fall back to a generic label rather than showing nothing.
            StopCachedBadgeTimer();
            _virtualBadge.Text = "(Virtual)";
            _virtualBadge.Foreground = writabilityBrush;
            _virtualBadge.Cursor = Cursor.Default;
            ToolTip.SetTip(_virtualBadge, writable ? "Virtual frames (Writable)" : "Virtual frames (Read-Only)");
        }

        private void StartCachedBadgeTimer()
        {
            if (_cachedBadgeTimer != null) return;
            _cachedBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _cachedBadgeTimer.Tick += (_, _) => UpdateStatusBar();
            _cachedBadgeTimer.Start();
        }

        private void StopCachedBadgeTimer()
        {
            if (_cachedBadgeTimer == null) return;
            _cachedBadgeTimer.Stop();
            _cachedBadgeTimer = null;
        }

        // ── ILazyDataSource.IsVirtualChanged subscription ─────────────────

        /// <summary>
        /// Points the <see cref="ILazyDataSource.IsVirtualChanged"/> subscription at
        /// <paramref name="data"/>'s backend (or at nothing), and catches up on a flip that may have
        /// happened before the subscription existed. Call wherever <see cref="_currentData"/> is
        /// replaced.
        /// </summary>
        private void SubscribeLazySource(IMatrixData? data)
        {
            var source = data?.GetDiagnosticCacheableList() as ILazyDataSource;
            if (ReferenceEquals(source, _lazySource)) return;

            if (_lazySource != null)
                _lazySource.IsVirtualChanged -= OnLazySourceIsVirtualChanged;
            _lazySource = source;
            if (source == null) return;

            // Subscribe first, then compare: a small file can finish filling between this window's
            // load-time decisions (default range mode, imperfect badge) and the subscription. A flip
            // after this line is reported by the event; one before it shows up as a mismatch below.
            // Either way the refresh is idempotent, so seeing both is harmless.
            bool observed = source.IsVirtual;
            source.IsVirtualChanged += OnLazySourceIsVirtualChanged;
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(source, _lazySource) && source.IsVirtual != observed)
                    RefreshVirtualDependentState();
            }, DispatcherPriority.Background);
        }

        private void OnLazySourceIsVirtualChanged(object? sender, EventArgs e)
        {
            // Raised on a prefetch thread.
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(sender, _lazySource))
                    RefreshVirtualDependentState();
            }, DispatcherPriority.Background);
        }

        /// <summary>
        /// Re-derives every piece of window state that branches on <see cref="IMatrixData.IsVirtual"/>
        /// after it flips without any content change (so no <see cref="Refresh"/> runs).
        /// </summary>
        /// <remarks>
        /// The main case is a Lazy-decode backend finishing its background fill. While Virtual, All
        /// used the cached-only lookup and flagged unscanned frames; once non-Virtual it takes the
        /// InMemory full-scan path, which also clears the "*" badge. The reverse flip (eviction after
        /// leaving Volume mode) goes back to the cached-only path, where frames scanned in the
        /// meantime keep their ranges.
        /// </remarks>
        private void RefreshVirtualDependentState()
        {
            if (_currentData == null) return;

            RefreshAllModeRange(); // All: re-derives range + imperfect; other modes: menu badge only
            if (_isCompositeMode) ApplyCompositeRanges();

            if (_rangeBar.Mode == ValueRangeMode.All && _lutModeDetails?.IsVisible == true && _histogramPlot != null)
                UpdateHistogram();

            UpdateStatusBar(); // shows/hides the "(Cached NN%)" badge and starts/stops its timer
        }

        // ── Status-bar progress reporter ──────────────────────────────────

        /// <summary>
        /// Shows an inline progress indicator in the status bar and returns an
        /// <see cref="IProgress{T}"/> compatible with <see cref="IProgressReportable"/>.
        /// <para>
        /// <b>Protocol:</b> report <c>-N</c> to declare <c>N</c> total steps
        /// (switches from indeterminate to determinate mode), then report
        /// <c>0, 1, …, N-1</c> for each completed step. The caller must invoke
        /// <see cref="EndProgress"/> when the operation finishes.
        /// </para>
        /// </summary>
        /// <param name="cts">
        /// When supplied, a Cancel button appears next to the progress bar and cancels this source.
        /// The caller keeps ownership (creation and disposal); this class only wires the click.
        /// </param>
        /// <example>
        /// <code>
        /// var progress = plotter.BeginProgress("Saving…");
        /// if (writer is IProgressReportable p) p.ProgressReporter = progress;
        /// await Task.Run(() => writer.Write(data, path));
        /// plotter.EndProgress();
        /// </code>
        /// </example>
        public IProgress<int> BeginProgress(string label = "Processing…", bool blockInput = false,
                                            CancellationTokenSource? cts = null)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                IProgress<int>? result = null;
                Dispatcher.UIThread.Invoke(() => result = BeginProgress(label, blockInput, cts));
                return result!;
            }

            // Open the session and record its state, but show nothing yet - see the
            // ProgressRevealDelay field group. The reveal happens in RevealProgress().
            _progressLabel = label;
            _progressPendingTotal = 0;
            _progressPendingValue = 0;
            _progressActive = true;
            _progressRevealed = false;
            _progressCts = cts;

            if (blockInput)
            {
                var layer = OverlayLayer.GetOverlayLayer(this);
                if (layer != null)
                {
                    // The blocker deliberately stops above the status bar so the Cancel button
                    // stays reachable — blocking input must not also block the way out.
                    double statusHeight = _statusBarBorder.Bounds.Height;
                    _inputBlocker = new Border
                    {
                        IsHitTestVisible = true,
                        Background = Brushes.Transparent,
                        Cursor = new Cursor(StandardCursorType.Wait),
                        VerticalAlignment = VerticalAlignment.Top,
                        Width = layer.Bounds.Width,
                        Height = Math.Max(0, layer.Bounds.Height - statusHeight),
                    };
                    void OnBoundsChanged(object? s, AvaloniaPropertyChangedEventArgs e)
                    {
                        if (e.Property == BoundsProperty && s is Control c && _inputBlocker != null)
                        {
                            _inputBlocker.Width = c.Bounds.Width;
                            _inputBlocker.Height = Math.Max(0, c.Bounds.Height - _statusBarBorder.Bounds.Height);
                        }
                    }
                    layer.PropertyChanged += OnBoundsChanged;
                    _inputBlockerCleanup = () => layer.PropertyChanged -= OnBoundsChanged;
                    layer.Children.Add(_inputBlocker);
                }
            }

            _progressRevealTimer ??= new DispatcherTimer();
            _progressRevealTimer.Interval = ProgressRevealDelay;
            _progressRevealTimer.Tick -= OnProgressRevealTick; // reused across sessions - never subscribe twice
            _progressRevealTimer.Tick += OnProgressRevealTick;
            _progressRevealTimer.Stop();  // restart the delay cleanly even if a previous session left it running
            _progressRevealTimer.Start();

            return new StatusBarProgress(this, label);
        }

        private void OnProgressRevealTick(object? sender, EventArgs e)
        {
            _progressRevealTimer?.Stop();
            if (_progressActive && !_progressRevealed) RevealProgress();
        }

        /// <summary>
        /// Puts the progress indicator on screen for the session <see cref="BeginProgress"/> opened,
        /// replaying whatever the operation has reported so far - a determinate operation that is
        /// already at 80/100 when it becomes slow enough to show must not restart from
        /// indeterminate.
        /// </summary>
        /// <remarks>
        /// Note this is only ever reached from a timer tick, so a caller that does its work
        /// synchronously on the UI thread never reveals the bar. That is not a regression: such an
        /// operation blocks the dispatcher, so no layout or render pass could have drawn the bar
        /// anyway. Showing progress for blocking work needs the work moved off the UI thread, which
        /// is what every caller that reports real progress already does.
        /// </remarks>
        private void RevealProgress()
        {
            _progressRevealed = true;

            _progressText.Text = _progressLabel;
            _progressBar.IsIndeterminate = true;
            _progressBar.Value = 0;
            _infoText.IsVisible = false;
            _virtualBadge.IsVisible = false;
            _zoomText.IsVisible = false;
            _noticeText.IsVisible = false;
            _progressSep.IsVisible = false;
            _progressText.Margin = new Thickness(8, 0, 4, 0);
            _progressText.IsVisible = true;
            _progressBar.IsVisible = true;

            _progressCancelBtn.IsEnabled = true;
            _progressCancelBtn.IsVisible = _progressCts != null;

            if (_progressPendingTotal > 0)
            {
                ApplyProgressTotal(_progressPendingTotal);
                ApplyProgressValue(_progressPendingValue);
            }
        }

        /// <summary>
        /// Cancels the operation currently reporting progress, if it declared itself cancellable.
        /// The button disables itself immediately: cancellation is observed at the next checkpoint,
        /// and a second click would only look like the first one failed.
        /// </summary>
        private void OnProgressCancelClick()
        {
            if (_progressCts == null) return;
            _progressCancelBtn.IsEnabled = false;
            _progressText.Text = "Cancelling…";
            _progressCts.Cancel();
        }

        /// <summary>
        /// Hides the status-bar progress indicator. Safe to call from any thread.
        /// </summary>
        public void EndProgress()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(EndProgress);
                return;
            }

            _progressRevealTimer?.Stop();
            _progressActive = false;

            if (_inputBlocker != null)
            {
                _inputBlockerCleanup?.Invoke();
                _inputBlockerCleanup = null;
                (_inputBlocker.Parent as Panel)?.Children.Remove(_inputBlocker);
                _inputBlocker = null;
            }

            if (!_progressRevealed)
            {
                // The session finished inside the reveal delay. Nothing was hidden, so there is
                // nothing to restore - and skipping the status-bar rebuild is the whole point:
                // during live capture this path runs on every frame.
                _progressCts = null;
                _progressPendingTotal = 0;
                _progressPendingValue = 0;
                return;
            }
            _progressRevealed = false;

            _progressSep.IsVisible = false;
            _progressText.IsVisible = false;
            _progressText.Margin = new Thickness(4, 0, 4, 0);
            _progressBar.IsVisible = false;
            _progressBar.Value = 0;
            _progressCancelBtn.IsVisible = false;
            _progressCts = null;

            _infoText.IsVisible = true;
            _zoomText.IsVisible = true;
            _noticeText.IsVisible = !string.IsNullOrEmpty(_noticeText.Text);
            UpdateStatusBar(); // restores text content and _virtualBadge
        }

        /// <summary>
        /// Records a report from the running operation, and applies it to the controls only if the
        /// session has been revealed. Recording unconditionally is what lets a late reveal show the
        /// real state instead of starting over - see <see cref="RevealProgress"/>.
        /// </summary>
        private void OnProgressReport(string label, int value)
        {
            _progressLabel = label;

            if (value < 0)
            {
                _progressPendingTotal = -value;
                _progressPendingValue = 0;
                if (_progressRevealed) ApplyProgressTotal(_progressPendingTotal);
            }
            else
            {
                _progressPendingValue = value;
                if (_progressRevealed) ApplyProgressValue(value);
            }
        }

        private void ApplyProgressTotal(int total)
        {
            _progressBar.IsIndeterminate = false;
            _progressBar.Maximum = total;
            _progressBar.Value = 0;
            _progressText.Text = $"{_progressLabel} 0/{total}";
        }

        private void ApplyProgressValue(int value)
        {
            int total = (int)_progressBar.Maximum;
            if (total > 0 && value + 1 < total)
            {
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = value + 1;
                _progressText.Text = $"{_progressLabel} {value + 1}/{total}";
            }
            else if (total > 0)
            {
                // Every frame has been handed over, but the operation still owns the status bar:
                // closing a large file, for example, can take a while on a network drive.
                _progressBar.Value = total;
                _progressBar.IsIndeterminate = true;
                _progressText.Text = $"{_progressLabel} finishing…";
            }
        }

        private sealed class StatusBarProgress(MatrixPlotter owner, string label) : IProgress<int>
        {
            public void Report(int value)
            {
                if (Dispatcher.UIThread.CheckAccess())
                    owner.OnProgressReport(label, value);
                else
                    Dispatcher.UIThread.Post(() => owner.OnProgressReport(label, value));
            }
        }

        private void OpenOrActivateCacheMonitor()
        {
            // MMF-only: CacheMonitorWindow requires an IMmfFrameList (see its constructor). A
            // non-MMF on-demand backend (e.g. TIFF Lazy decode) shows "(Cached NN%)" instead of
            // "(Mapped)" and is not clickable, but guard here too since PointerPressed fires
            // regardless of cursor styling.
            if (_currentData == null || _currentData.GetDiagnosticCacheableList() is not IMmfFrameList) return;

            if (_cacheMonitorWindow == null)
            {
                _cacheMonitorWindow = new CacheMonitorWindow(_currentData);
                _cacheMonitorWindow.Closed += (_, _) => _cacheMonitorWindow = null;
                // Register with the dashboard and declare this plotter as parent.
                // NotifyCreated posts RegisterWindow; SetParentLink is called after so it is
                // guaranteed to be set before the posted delegate executes (established pattern).
                PlotWindowNotifier.NotifyCreated(_cacheMonitorWindow);
                PlotWindowNotifier.SetParentLink(_cacheMonitorWindow, this);
                _cacheMonitorWindow.Show();
            }
            else
            {
                _cacheMonitorWindow.Activate();
            }
        }

        private void CloseCacheMonitor()
        {
            _cacheMonitorWindow?.Close();
            _cacheMonitorWindow = null;
            // Also stop the "(Cached NN%)" polling timer here -- every call site of this method is
            // already a "virtual-backend diagnostic UI teardown" moment (window closing, data
            // changing); UpdateStatusBar restarts it if the new state still needs it.
            StopCachedBadgeTimer();
        }

        /// <summary>
        /// Closes all linked child plotters and removes event subscriptions.
        /// Called from <see cref="OnClosed"/> so that children do not outlive the parent, and when
        /// the parent's data is replaced, since the children share frame buffers of the data it drops.
        /// </summary>
        private void CloseLinkedChildren()
        {
            // Iterate over a snapshot — Close handlers mutate _linkedChildren via UnlinkRefresh
            foreach (var child in _linkedChildren.ToArray())
            {
                child.Refreshed -= OnLinkedChildRefreshed;
                Refreshed -= child.OnLinkedParentRefreshed;
                child.Closed -= OnLinkedChildClosed;
                child._linkedParents.Remove(this);
                child.AllowCloseWhileSaving |= AllowCloseWhileSaving;
                child.Close();
            }
            _linkedChildren.Clear();
        }

        // ── Plugin support ────────────────────────────────────────────────────

        /// <summary>Creates a context capturing the current plotter state for plugin execution.</summary>
        internal IMatrixPlotterContext CreatePluginContext()
            => new MatrixPlotterContextImpl(this);

        private sealed class MatrixPlotterContextImpl : IMatrixPlotterContext
        {
            private readonly MatrixPlotter _host;

            internal MatrixPlotterContextImpl(MatrixPlotter host) => _host = host;

            public IMatrixData Data
                => _host._currentData
                   ?? throw new InvalidOperationException("No data is loaded in this plotter.");

            public double DisplayMinValue
            {
                get => _host._view.FixedMin;
                set => _host.ApplyViewMutationAtomically(() =>
                {
                    _host._view.IsFixedRange = true;
                    _host._view.FixedMin = value;
                });
            }

            public double DisplayMaxValue
            {
                get => _host._view.FixedMax;
                set => _host.ApplyViewMutationAtomically(() =>
                {
                    _host._view.IsFixedRange = true;
                    _host._view.FixedMax = value;
                });
            }

            public TopLevel? Owner => _host;

            public string Title => _host.Title ?? string.Empty;

            public IPlotWindowService WindowService => MatrixPlotterPluginRegistry.WindowService;

            public IDisposable ShowLiveMatrixPlotter(IMatrixData initial, string title,
                Func<PlotLiveInput, CancellationToken, IMatrixData?> transform)
            {
                ArgumentNullException.ThrowIfNull(initial);
                ArgumentNullException.ThrowIfNull(transform);
                return _host.OpenPluginFollowerWindow(initial, title, transform);
            }

            public int ActiveFrameIndex => _host._view.FrameIndex;

            public LookupTable? CurrentLut => _host._view.Lut;

            public bool IsLutInverted => _host._view.IsInvertedColor;

            public WriteableBitmap RenderFrame(int frameIndex,
                                               double valueMin = double.NaN,
                                               double valueMax = double.NaN)
            {
                // Single-frame path only. When composite mode is active, use RenderFrameAsComposite
                // instead (planned for v0.2.0 — see design notes in IMatrixPlotterContext.cs).
                var data = Data;
                var lut = CurrentLut ?? ColorThemes.Grayscale;

                if (double.IsNaN(valueMin) || double.IsNaN(valueMax))
                {
                    if (_host._view.IsFixedRange)
                    {
                        valueMin = _host._view.FixedMin;
                        valueMax = _host._view.FixedMax;
                    }
                    else
                    {
                        (valueMin, valueMax) = data.GetValueRange(frameIndex);
                    }
                }

                return Rendering.LutBitmapWriter.CreateBitmap(data, frameIndex, lut, valueMin, valueMax);
            }
        }
    }
}
