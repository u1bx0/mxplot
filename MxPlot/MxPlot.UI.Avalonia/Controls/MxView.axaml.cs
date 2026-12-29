using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MxPlot.Core;
using MxPlot.UI.Avalonia.Helpers;
using MxPlot.UI.Avalonia.Overlays;
using MxPlot.UI.Avalonia.Overlays.Shapes;
using MxPlot.UI.Avalonia.Rendering;
using MxPlot.UI.Avalonia.Views;
using System.IO;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Controls
{
    /// <summary>
    /// Integrates <see cref="RenderSurface"/> with horizontal/vertical <see cref="ScrollBar"/> controls.
    /// Layout is built programmatically (no AXAML dependency).
    /// </summary>
    public class MxView : UserControl
    {
        // ── Rendering options (forwarded to RenderSurface) ─────────────────

        public static readonly StyledProperty<bool> IsFixedRangeProperty =
            AvaloniaProperty.Register<MxView, bool>(nameof(IsFixedRange));
        public static readonly StyledProperty<double> FixedMinProperty =
            AvaloniaProperty.Register<MxView, double>(nameof(FixedMin));
        public static readonly StyledProperty<double> FixedMaxProperty =
            AvaloniaProperty.Register<MxView, double>(nameof(FixedMax), defaultValue: 1.0);
        public static readonly StyledProperty<bool> IsInvertedColorProperty =
            AvaloniaProperty.Register<MxView, bool>(nameof(IsInvertedColor));
        public static readonly StyledProperty<int> LutDepthProperty =
            AvaloniaProperty.Register<MxView, int>(nameof(LutDepth), defaultValue: 256);

        public static readonly StyledProperty<RenderingMode> RenderingModeProperty =
            AvaloniaProperty.Register<MxView, RenderingMode>(
                nameof(RenderingMode), defaultValue: RenderingMode.Lut);

        public static readonly StyledProperty<System.Collections.Generic.IReadOnlyList<BlendRecipe>?> CompositeRecipesProperty =
            AvaloniaProperty.Register<MxView, System.Collections.Generic.IReadOnlyList<BlendRecipe>?>(
                nameof(CompositeRecipes));

        public static readonly StyledProperty<BlendMode> CompositeBlendModeProperty =
            AvaloniaProperty.Register<MxView, BlendMode>(
                nameof(CompositeBlendMode), defaultValue: BlendMode.Additive);

        public static readonly StyledProperty<int[]?> CompositeFrameIndicesProperty =
            AvaloniaProperty.Register<MxView, int[]?>(
                nameof(CompositeFrameIndices));

        public static readonly StyledProperty<ColorCodedRenderInfo?> ColorCodedInfoProperty =
            AvaloniaProperty.Register<MxView, ColorCodedRenderInfo?>(
                nameof(ColorCodedInfo));

        public bool IsFixedRange { get => GetValue(IsFixedRangeProperty); set => SetValue(IsFixedRangeProperty, value); }
        public double FixedMin { get => GetValue(FixedMinProperty); set => SetValue(FixedMinProperty, value); }
        public double FixedMax { get => GetValue(FixedMaxProperty); set => SetValue(FixedMaxProperty, value); }
        public bool IsInvertedColor { get => GetValue(IsInvertedColorProperty); set => SetValue(IsInvertedColorProperty, value); }
        public int LutDepth { get => GetValue(LutDepthProperty); set => SetValue(LutDepthProperty, value); }

        public RenderingMode RenderingMode
        {
            get => GetValue(RenderingModeProperty);
            set => SetValue(RenderingModeProperty, value);
        }
        public System.Collections.Generic.IReadOnlyList<BlendRecipe>? CompositeRecipes
        {
            get => GetValue(CompositeRecipesProperty);
            set => SetValue(CompositeRecipesProperty, value);
        }
        public BlendMode CompositeBlendMode
        {
            get => GetValue(CompositeBlendModeProperty);
            set => SetValue(CompositeBlendModeProperty, value);
        }
        public int[]? CompositeFrameIndices
        {
            get => GetValue(CompositeFrameIndicesProperty);
            set => SetValue(CompositeFrameIndicesProperty, value);
        }
        public ColorCodedRenderInfo? ColorCodedInfo
        {
            get => GetValue(ColorCodedInfoProperty);
            set => SetValue(ColorCodedInfoProperty, value);
        }

        /// <summary>
        /// Gets or sets the display mode for Complex-valued matrix data.
        /// Forwarded directly to the internal RenderSurface.
        /// Has no effect on non-Complex data types.
        /// </summary>
        public ComplexValueMode ComplexValueMode
        {
            get => _surface.ComplexValueMode;
            set => _surface.ComplexValueMode = value;
        }

        /// <summary>
        /// The value mode <paramref name="data"/> is shown in: the selected <see cref="ComplexValueMode"/> for
        /// Complex data, and 0 for anything else.
        /// </summary>
        internal int ShownValueMode(IMatrixData data) => _surface.ShownValueMode(data);

        /// <summary>Fired each time the auto value range is computed. Carries (Min, Max).</summary>
        public event EventHandler<(double Min, double Max)>? AutoRangeComputed;

        /// <summary>
        /// Raised on the UI thread whenever <see cref="MatrixData"/> changes.
        /// <para>
        /// <see cref="MatrixPlotter"/> subscribes to this event so that setting
        /// <c>plotter.MainView.MatrixData = data</c> automatically triggers the same
        /// axis-tracker / range-bar / orthogonal-view synchronisation as
        /// <see cref="MatrixPlotter.SetMatrixData"/>.
        /// </para>
        /// </summary>
        public event EventHandler<IMatrixData?>? MatrixDataChanged;

        /// <summary>
        /// Raised on the UI thread whenever one of a curated set of rendering-affecting
        /// properties changes: <see cref="Lut"/>, <see cref="IsFixedRange"/>,
        /// <see cref="FixedMin"/>, <see cref="FixedMax"/>, <see cref="FrameIndex"/>,
        /// <see cref="IsInvertedColor"/>, <see cref="LutDepth"/>
        /// (see <see cref="s_renderingProperties"/>).
        /// <para>
        /// <see cref="MatrixPlotter"/> subscribes to this so that setting e.g.
        /// <c>plotter.MainView.Lut = value</c> directly is reflected back into
        /// <see cref="MatrixPlotter.ViewModel"/> and UI chrome, the same way
        /// <see cref="MatrixDataChanged"/> already does for <see cref="MatrixData"/>.
        /// </para>
        /// </summary>
        public event EventHandler<AvaloniaPropertyChangedEventArgs>? RenderingPropertyChanged;

        /// <summary>
        /// The subset of <see cref="AvaloniaProperty"/> declarations that raise
        /// <see cref="RenderingPropertyChanged"/> from <see cref="OnPropertyChanged"/>.
        /// Add a property here (O(1) cost) to extend external-control sync to it.
        /// <para>
        /// Populated in the static constructor rather than inline: this field is declared
        /// before <see cref="LutProperty"/> in source order, and C# initializes static fields
        /// top-to-bottom, so an inline initializer here would capture <c>null</c> for
        /// <see cref="LutProperty"/>. A static constructor always runs after every static
        /// field initializer in the type, regardless of declaration order.
        /// </para>
        /// </summary>
        private static readonly HashSet<AvaloniaProperty> s_renderingProperties;

        static MxView()
        {
            s_renderingProperties = new HashSet<AvaloniaProperty>
            {
                LutProperty, IsFixedRangeProperty, FixedMinProperty, FixedMaxProperty, FrameIndexProperty,
                IsInvertedColorProperty, LutDepthProperty,
            };
        }

        /// <summary>Raised after content is successfully copied to the clipboard via Ctrl+C.</summary>
        public event EventHandler<string>? CopiedToClipboard;

        /// <summary>Raised when the user chooses Crop from the surface context menu.</summary>
        public event EventHandler? CropRequested;

        /// <summary>Raised when the user chooses Extract Frame from the surface context menu.</summary>
        public event EventHandler? ExtractFrameRequested;

        /// <summary>Raised when the user chooses Extract... from the surface context menu.</summary>
        public event EventHandler? ExtractDimensionRequested;

        /// <summary>
        /// Raised when the user changes <see cref="ComplexValueMode"/> via the context menu.
        /// <see cref="MatrixPlotter"/> subscribes to this to synchronize all views (Main/Bottom/Right).
        /// </summary>
        internal event EventHandler<ComplexValueMode>? SyncComplexValueModeRequested;

        /// <summary>
        /// Controls whether the Extract Frame menu item appears in the built-in context menu.
        /// Set to <c>true</c> by <see cref="Views.MatrixPlotter"/> when multi-frame data is loaded.
        /// </summary>
        public bool ExtractFrameAllowed { get; set; } = false;

        /// <summary>
        /// Controls whether the Extract... menu item appears in the built-in context menu.
        /// Set to <c>true</c> by <see cref="Views.MatrixPlotter"/> when hyperstack data (Axes.Count &gt; 1) is loaded.
        /// </summary>
        public bool ExtractDimensionAllowed { get; set; } = false;

        /// <summary>
        /// Controls whether the built-in surface context menu (Copy Image, Crop, Overlay submenu)
        /// is shown when right-clicking on an empty area.
        /// Defaults to <c>false</c>. Set to <c>true</c> in <see cref="Views.MatrixPlotter"/> to
        /// enable the full context menu for the main view.
        /// </summary>
        public bool EnableBuiltInContextMenu { get; set; } = false;

        /// <summary>
        /// Called when the context menu is opening to obtain the list of available export formats
        /// for this view. Returns an empty sequence when <c>null</c>.
        /// Each element is a <c>(label, hint, requiresStack, action)</c> tuple where
        /// <c>action</c> is an async delegate that runs the export.
        /// </summary>
        public Func<System.Collections.Generic.IEnumerable<(string Label, string Hint, bool RequiresStack, Func<System.Threading.Tasks.Task> Action)>>? ExportFormatsProvider { get; set; }

        /// <summary>
        /// Optional provider for extra <see cref="MenuItem"/> entries injected at the top of the
        /// context menu, before the built-in items (or as the only items when
        /// <see cref="EnableBuiltInContextMenu"/> is <c>false</c>).
        /// Used by <see cref="Views.MatrixPlotter"/> to add view-specific items such as
        /// <c>Axis Scale…</c> to the side-view context menu.
        /// A <see cref="Separator"/> is automatically inserted after the injected items.
        /// </summary>
        public Func<System.Collections.Generic.IEnumerable<MenuItem>>? SideViewMenuItemsProvider { get; set; }

        /// <summary>Returns the computed value range for the current frame.</summary>
        public (double Min, double Max) ScanCurrentFrameRange() => _surface.ScanCurrentFrameRange();

        /// <summary>
        /// Returns the computed value range for the current frame using the specified value mode.
        /// For Complex data, use the appropriate mode index; for primitives, valueMode is ignored.
        /// </summary>
        internal (double Min, double Max) ScanCurrentFrameRange(int valueMode) => _surface.ScanCurrentFrameRange(valueMode);

        /// <summary>
        /// Converts a screen position (relative to this <see cref="MxView"/>) to data coordinates.
        /// Accounts for <see cref="Transform"/> (rotation/flip), zoom, and pan.
        /// Returns (XMin..XMax, YMin..YMax) scaled values when <see cref="MatrixData"/> is set;
        /// otherwise returns fractional pixel indices. Y increases upward (YMax = top, YMin = bottom).
        /// </summary>
        public Point ScreenToData(Point screenPos) => _surface.ScreenToData(screenPos);

        /// <summary>
        /// Converts data coordinates to a screen position (relative to this <see cref="MxView"/>).
        /// Inverse of <see cref="ScreenToData"/>. Accounts for <see cref="Transform"/>, zoom, and pan.
        /// </summary>
        public Point DataToScreen(Point dataPos) => _surface.DataToScreen(dataPos);

        // ── Avalonia Styled Properties ────────────────────────────────────────

        public static readonly StyledProperty<IMatrixData?> MatrixDataProperty =
            AvaloniaProperty.Register<MxView, IMatrixData?>(nameof(MatrixData));

        public static readonly StyledProperty<LookupTable?> LutProperty =
            AvaloniaProperty.Register<MxView, LookupTable?>(nameof(Lut),
                defaultValue: ColorThemes.Grayscale);

        public static readonly StyledProperty<int> FrameIndexProperty =
            AvaloniaProperty.Register<MxView, int>(nameof(FrameIndex), defaultValue: 0);

        public IMatrixData? MatrixData
        {
            get => GetValue(MatrixDataProperty);
            set
            {
                if (_isDependentView)
                    throw new InvalidOperationException(
                        "MatrixData cannot be set directly on a dependent view. " +
                        "Its data is managed by OrthogonalViewController.");
                SetValue(MatrixDataProperty, value);
            }
        }

        public LookupTable? Lut
        {
            get => GetValue(LutProperty);
            set => SetValue(LutProperty, value);
        }

        public int FrameIndex
        {
            get => GetValue(FrameIndexProperty);
            set => SetValue(FrameIndexProperty, value);
        }

        /// <summary>Current zoom factor (1.0 = 100%).</summary>
        public double Zoom => _surface.Zoom;
        /// <summary>True when the image is fitted to the viewport.</summary>
        public bool IsFitToView => _surface.IsFitToView;
        /// <summary>Raw horizontal translation before clamping (used for cross-view sync).</summary>
        public double RawTransX => _surface.RawTransX;
        /// <summary>Raw vertical translation before clamping (used for cross-view sync).</summary>
        public double RawTransY => _surface.RawTransY;
        /// <summary>Aspect scale factors derived from the current MatrixData step sizes.</summary>
        internal (double ax, double ay) GetAspectScales() => _surface.GetAspectScales();

        /// <summary>
        /// When set, replaces <c>MatrixData.YStep</c> in the internal aspect-scale calculation.
        /// Used by <see cref="OrthogonalViewController"/> in Custom scale mode to adjust the
        /// orthogonal axis display size without mutating the underlying matrix data geometry.
        /// Set to <c>null</c> to use the actual <c>YStep</c> (default).
        /// </summary>
        internal double? OrthoAxisStepOverride
        {
            get => _surface.OrthoAxisStepOverride;
            set => _surface.OrthoAxisStepOverride = value;
        }

        /// <summary>Returns the current overlay viewport for world-to-screen coordinate conversions.</summary>
        internal AvaloniaViewport GetOverlayViewport() => _surface.GetOverlayViewport();

        /// <summary>Sets zoom to an arbitrary factor anchored to the viewport centre. Exits fit-to-view mode.</summary>
        public void SetZoom(double zoom) => _surface.SetZoom(zoom);

        /// <summary>
        /// Padding (in DIPs) added around the bitmap when fitting to the viewport.
        /// The bitmap is scaled so that this many pixels remain on each side.
        /// Defaults to 3. Set to 0 to fit edge-to-edge.
        /// </summary>
        public double BitmapPadding
        {
            get => _surface.BitmapPadding;
            set => _surface.BitmapPadding = value;
        }

        /// <summary>
        /// Controls where the bitmap is pinned when smaller than the viewport.
        /// Setting this re-applies <see cref="FitToView"/> (if active) or snaps to the new position.
        /// </summary>
        public ContentAlignment ContentAlignment
        {
            get => _surface.ContentAlignment;
            set => _surface.ContentAlignment = value;
        }

        /// <summary>
        /// Scrolls so the axis indicator appears in the viewport.
        /// When <paramref name="forceCenter"/> is <c>true</c>, always centres the indicator
        /// even if it is already visible (used after zoom changes). Otherwise no-op if already visible.
        /// </summary>
        public void ScrollToAxisIndicator(bool forceCenter = false) => _surface.ScrollToAxisIndicator(forceCenter);

        /// <summary>
        /// Fired on the UI thread immediately after the rendered bitmap is updated.
        /// Forwarded from <see cref="RenderSurface.BitmapRefreshed"/> and re-exposed here
        /// so that <see cref="MxPlot.UI.Avalonia.Views.MatrixPlotter.ViewUpdated"/> can forward it
        /// further without depending on the <c>internal sealed</c> <see cref="RenderSurface"/> directly.
        /// </summary>
        internal event EventHandler? BitmapRefreshed
        {
            add => _surface.BitmapRefreshed += value;
            remove => _surface.BitmapRefreshed -= value;
        }

        /// <summary>
        /// Returns a reference to the internal rendered <see cref="WriteableBitmap"/>,
        /// or <c>null</c> when no data is loaded.
        /// The bitmap is valid for reading immediately after <see cref="BitmapRefreshed"/> fires.
        /// </summary>
        internal WriteableBitmap? GetRenderedBitmap() => _surface.Bitmap;

        /// <summary>Fired when zoom, translation, or bitmap size changes.</summary>
        public event EventHandler? ScrollStateChanged;

        /// <summary>
        /// Fired whenever the viewport changes in a way that may affect overlay button
        /// visibility: zoom/pan/resize (<see cref="ScrollStateChanged"/>), bitmap rebuild
        /// (<see cref="BitmapRefreshed"/>), or scrollbar visibility change after cross-view sync
        /// (<see cref="ApplyZoomAndTrans"/>). <see cref="OrthogonalPanel"/> subscribes to this
        /// single event instead of maintaining three separate subscriptions per view.
        /// </summary>
        internal event EventHandler? ViewportChanged;

        // ── Busy indicator ────────────────────────────────────────────────────

        /// <summary>
        /// When <c>true</c>, shows a small spinning indicator in the top-left corner
        /// to signal that background work (e.g. projection computation) is in progress.
        /// </summary>
        public bool IsBusy
        {
            get => _busyIndicator.IsActive;
            set => _busyIndicator.IsActive = value;
        }

        /// <summary>
        /// Short text beside the busy indicator that marks the shown data as not fully read yet (e.g. "1/16" while every
        /// 16th row is real), or <c>null</c>. Assigning <see cref="MatrixData"/> clears it.
        /// </summary>
        internal string? PartialContentLabel
        {
            get => _partialLabel.IsVisible ? _partialLabelText.Text : null;
            set
            {
                _partialLabelText.Text = value;
                _partialLabel.IsVisible = value != null;
            }
        }

        // ── Crosshair API ─────────────────────────────────────────────────────

        /// <summary>When true, a draggable crosshair overlay is drawn on the surface.</summary>
        public bool ShowCrosshair
        {
            get => _surface.ShowCrosshair;
            set
            {
                _surface.ShowCrosshair = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>When false, hides the horizontal crosshair line (Y-position indicator).</summary>
        public bool ShowCrosshairH
        {
            get => _surface.ShowCrosshairH;
            set
            {
                _surface.ShowCrosshairH = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>When false, hides the vertical crosshair line (X-position indicator).</summary>
        public bool ShowCrosshairV
        {
            get => _surface.ShowCrosshairV;
            set
            {
                _surface.ShowCrosshairV = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>When true, pixels are stretched proportionally to their physical step sizes.</summary>
        public bool IsAspectCorrectionEnabled
        {
            get => _surface.IsAspectCorrectionEnabled;
            set => _surface.IsAspectCorrectionEnabled = value;
        }

        /// <summary>
        /// Raised after <see cref="IsAspectCorrectionEnabled"/> changed. <see cref="MatrixPlotter"/>
        /// subscribes so that setting it directly on <c>MainView</c> / <c>BottomView</c> / <c>RightView</c>
        /// brings the other views and the Scale tab along.
        /// </summary>
        public event EventHandler? AspectCorrectionChanged;

        /// <summary>Moves the crosshair to the given data-space position and redraws.</summary>
        public void SetCrosshairDataPosition(Point dataPos) => _surface.SetCrosshairDataPosition(dataPos);

        /// <summary>
        /// When set, the position overlay on this view shows the overlay's info text instead of
        /// the mouse coordinate/value. Set to <c>null</c> to restore normal mouse display.
        /// </summary>
        public string? OverlayInfoText
        {
            get => _surface.OverlayInfoText;
            set
            {
                if (_surface.OverlayInfoText == value) return;
                _surface.OverlayInfoText = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>
        /// Corner where <see cref="OverlayInfoText"/> is anchored when it is non-<c>null</c>.
        /// Defaults to <see cref="OverlayInfoTextAnchor.BottomLeft"/> (same position as the normal
        /// mouse coordinate overlay). Set to <see cref="OverlayInfoTextAnchor.TopRight"/> to display
        /// the text in the top-right corner, e.g. while dragging an <see cref="Controls.AxisTracker"/>.
        /// </summary>
        public OverlayInfoTextAnchor OverlayInfoTextAnchor
        {
            get => _surface.OverlayInfoTextAnchor;
            set => _surface.OverlayInfoTextAnchor = value;
        }

        /// <summary>Fired when the user drags the crosshair to a new data-space position.</summary>
        public event EventHandler<Point>? CrosshairMoved
        {
            add => _surface.CrosshairMoved += value;
            remove => _surface.CrosshairMoved -= value;
        }

        // ── ViewTransform / AxisIndicator API ────────────────────────────────

        /// <summary>Visual transform applied to the rendered bitmap.</summary>
        public ViewTransform Transform
        {
            get => _surface.Transform;
            set => _surface.Transform = value;
        }

        /// <summary>
        /// When true, the bitmap Y-axis is flipped so YMax is at the screen top (scientific convention).
        /// Defaults to true. Set to false for orthogonal side views whose ViewTransform handles orientation.
        /// </summary>
        /// <summary>
        /// How much of the machine the pixel loop that builds the bitmap may use.
        /// <see cref="RenderSurface.ParallelismAuto"/> (the default) decides from the frame size,
        /// <c>0</c> keeps it on one thread, <c>-1</c> is unrestricted, and a positive value caps
        /// the degree of parallelism - the same encoding as <c>MatrixDataPlotter.Parallelism</c>
        /// in the MatrixDataPlot library, plus Auto.
        /// </summary>
        /// <remarks>
        /// Set this when the host would rather spend its cores elsewhere, on an acquisition or
        /// processing thread that matters more than redraw latency. Measured on a 4096x4096 LUT
        /// frame with 32 logical processors: a cap of 8 reaches 77% of the best time on a quarter
        /// of the machine.
        /// </remarks>
        public int Parallelism
        {
            get => _surface.Parallelism;
            set => _surface.Parallelism = value;
        }

        public bool FlipY
        {
            get => _surface.FlipY;
            set => _surface.FlipY = value;
        }

        /// <summary>
        /// When set, draws an indicator line at the given bitmap-pixel row.
        /// See <see cref="RenderSurface.AxisIndicatorPx"/> for orientation details.
        /// </summary>
        public int? AxisIndicatorPx
        {
            get => _surface.AxisIndicatorPx;
            set
            {
                _surface.AxisIndicatorPx = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>
        /// Whether the axis indicator is drawn and can be dragged.
        /// See <see cref="RenderSurface.ShowAxisIndicator"/>.
        /// </summary>
        public bool ShowAxisIndicator
        {
            get => _surface.ShowAxisIndicator;
            set
            {
                _surface.ShowAxisIndicator = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>
        /// When set, draws a line at the given bitmap column, perpendicular to the axis indicator.
        /// See <see cref="RenderSurface.CrossIndicatorPx"/>.
        /// </summary>
        public int? CrossIndicatorPx
        {
            get => _surface.CrossIndicatorPx;
            set
            {
                _surface.CrossIndicatorPx = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>Text label drawn near the cross indicator line (e.g. <c>"x=1.25 um"</c>).</summary>
        public string? CrossIndicatorLabel
        {
            get => _surface.CrossIndicatorLabel;
            set
            {
                _surface.CrossIndicatorLabel = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>Fired when the user drags the cross indicator to a new bitmap-column index.</summary>
        public event EventHandler<int>? CrossIndicatorDragged
        {
            add => _surface.CrossIndicatorDragged += value;
            remove => _surface.CrossIndicatorDragged -= value;
        }

        /// <summary>Text label drawn near the axis indicator line (e.g. <c>"Z=1.250 mm"</c>). Set by <see cref="OrthogonalViewController"/>.</summary>
        public string? AxisIndicatorLabel
        {
            get => _surface.AxisIndicatorLabel;
            set
            {
                _surface.AxisIndicatorLabel = value;
                _surface.InvalidateVisual();
            }
        }

        /// <summary>Fired when the user drags the axis indicator to a new bitmap-row index.</summary>
        public event EventHandler<int>? AxisIndicatorDragged
        {
            add => _surface.AxisIndicatorDragged += value;
            remove => _surface.AxisIndicatorDragged -= value;
        }

        /// <summary>Fired when the user releases the axis indicator after dragging.</summary>
        public event EventHandler? AxisIndicatorDragEnded
        {
            add => _surface.AxisIndicatorDragEnded += value;
            remove => _surface.AxisIndicatorDragEnded -= value;
        }

        /// <summary>True while the user is actively dragging the axis indicator.</summary>
        public bool IsAxisIndicatorDragging => _surface.IsAxisIndicatorDragging;

        // ── Child controls ────────────────────────────────────────────────────

        private readonly RenderSurface _surface;

        /// <summary>Test seam: lets the headless suite verify what this view forwards downstream.</summary>
        internal RenderSurface Surface => _surface;
        private readonly ScrollBar _hScrollBar;
        private readonly ScrollBar _vScrollBar;
        private readonly BusyIndicator _busyIndicator;
        private readonly Border _partialLabel;
        private readonly TextBlock _partialLabelText;

        private bool _syncingScrollBars;
        private bool _isDependentView;

        /// <summary>
        /// Manages user overlay objects drawn on this view.
        /// Attach overlays via <see cref="OverlayManager.AddObject"/> or
        /// start interactive creation with <see cref="OverlayManager.StartCreating"/>.
        /// </summary>
        public OverlayManager OverlayManager { get; }

        /// <summary>
        /// Converts a point in <see cref="RenderSurface"/>-local coordinates to OS screen pixel coordinates.
        /// Use this to position floating windows near overlay objects.
        /// </summary>
        internal PixelPoint SurfacePointToScreen(Point surfaceLocalPos) =>
            _surface.PointToScreen(surfaceLocalPos);

        /// <summary>
        /// Marks this view as a dependent view managed by an external controller (e.g. <see cref="OrthogonalViewController"/>).
        /// Once set, direct assignment to <see cref="MatrixData"/> from outside the assembly throws
        /// <see cref="InvalidOperationException"/>. Use <see cref="SetMatrixDataInternal"/> for controller-internal updates.
        /// </summary>
        internal void SetAsDependentView() => _isDependentView = true;

        /// <summary>
        /// Sets <see cref="MatrixData"/> bypassing the dependent-view guard.
        /// For use by internal controllers (e.g. <see cref="OrthogonalViewController"/>) only.
        /// </summary>
        internal void SetMatrixDataInternal(IMatrixData? value) => SetValue(MatrixDataProperty, value);

        // ── Constructor (builds layout in code) ───────────────────────────────

        public MxView()
        {
            // LutDepth is pushed explicitly: OnPropertyChanged only forwards *changes*, and the
            // two controls register different defaults (MxView 256, RenderSurface 0 = "use the
            // LUT's own level count"). Without this the surface stays at 0 until the user first
            // touches the Level box, so a custom .mlut with few levels renders at its own level
            // count while the Level box already reads 256.
            _surface = new RenderSurface { ClipToBounds = true, LutLevel = LutDepth };

            // Wire up overlay manager
            OverlayManager = new OverlayManager
            {
                InvalidateVisual = () => _surface.InvalidateVisual(),
                SetCursor = cursor => _surface.Cursor = cursor,
                GetViewport = () => _surface.GetOverlayViewport(),
                SetClipboardText = text => TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text) ?? Task.CompletedTask,
                GetClipboardText = () => TopLevel.GetTopLevel(this)?.Clipboard?.GetTextAsync() ?? Task.FromResult<string?>(null),
            };
            _surface.OverlayManager = OverlayManager;
            OverlayManager.Copied += (_, _) => CopiedToClipboard?.Invoke(this, "Overlay copied to clipboard");
            _hScrollBar = new ScrollBar
            {
                Orientation = Orientation.Horizontal,
                Minimum = 0,
                IsVisible = false,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Opacity = 0.75,
            };
            _vScrollBar = new ScrollBar
            {
                Orientation = Orientation.Vertical,
                Minimum = 0,
                IsVisible = false,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch,
                Opacity = 0.75,
            };

            _busyIndicator = new BusyIndicator();
            _partialLabelText = new TextBlock { FontSize = 11, Foreground = Brushes.White };
            _partialLabel = new Border
            {
                Child = _partialLabelText,
                Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1),
                Margin = new Thickness(38, 11, 0, 0), // right of the busy indicator
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                IsVisible = false,
            };

            var panel = new Panel();
            panel.Children.Add(_surface);
            panel.Children.Add(_hScrollBar);
            panel.Children.Add(_vScrollBar);
            panel.Children.Add(_busyIndicator);
            panel.Children.Add(_partialLabel);

            Content = panel;

            // Surface → scrollbar sync + forward ScrollStateChanged
            _surface.ScrollStateChanged += (_, _) =>
            {
                SyncScrollBars();
                ScrollStateChanged?.Invoke(this, EventArgs.Empty);
                ViewportChanged?.Invoke(this, EventArgs.Empty);
            };
            _surface.BitmapRefreshed += (_, _) => ViewportChanged?.Invoke(this, EventArgs.Empty);
            _surface.AspectCorrectionChanged += (_, _) => AspectCorrectionChanged?.Invoke(this, EventArgs.Empty);
            _surface.AutoRangeComputed += (_, args) => AutoRangeComputed?.Invoke(this, args);

            // Scrollbar → surface
            _hScrollBar.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty && !_syncingScrollBars)
                    _surface.SetScrollX(_hScrollBar.Value);
            };
            _vScrollBar.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty && !_syncingScrollBars)
                    _surface.SetScrollY(_vScrollBar.Value);
            };

            // Right-click → dynamic context menu with overlay creation items
            _surface.ContextRequested += OnSurfaceContextRequested;

            // Ctrl+C: overlay copy when selected (handled by OverlayManager), else image copy dialog
            _surface.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && !e.Handled)
                {
                    e.Handled = true;
                    await ShowCopyDialogAsync();
                }
            };
        }

        // ── Forward property changes to surface ───────────────────────────────

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == MatrixDataProperty)
            {
                FrameIndex = MatrixData?.ActiveIndex ?? 0; // reset frame index to ActiveIndex when it is available, otherwise 0
                _surface.Lut = Lut;        // sync LUT first so AllocateBitmap doesn't bail on null
                _surface.MatrixData = MatrixData;
                PartialContentLabel = null;
                MatrixDataChanged?.Invoke(this, MatrixData);
            }
            else if (change.Property == LutProperty) _surface.Lut = Lut;
            else if (change.Property == FrameIndexProperty) _surface.FrameIndex = FrameIndex;
            else if (change.Property == IsFixedRangeProperty) _surface.IsFixedRange = IsFixedRange;
            else if (change.Property == FixedMinProperty) _surface.FixedMin = FixedMin;
            else if (change.Property == FixedMaxProperty) _surface.FixedMax = FixedMax;
            else if (change.Property == IsInvertedColorProperty) _surface.IsInvertedColor = IsInvertedColor;
            else if (change.Property == LutDepthProperty) _surface.LutLevel = LutDepth;
            else if (change.Property == RenderingModeProperty) _surface.RenderingMode = RenderingMode;
            else if (change.Property == CompositeRecipesProperty) _surface.CompositeRecipes = CompositeRecipes;
            else if (change.Property == CompositeBlendModeProperty) _surface.CompositeBlendMode = CompositeBlendMode;
            else if (change.Property == CompositeFrameIndicesProperty) _surface.CompositeFrameIndices = CompositeFrameIndices;
            else if (change.Property == ColorCodedInfoProperty) _surface.ColorCodedInfo = ColorCodedInfo;

            if (s_renderingProperties.Contains(change.Property))
                RenderingPropertyChanged?.Invoke(this, change);
        }

        // ── Scrollbar synchronisation ─────────────────────────────────────────

        private void SyncScrollBars()
        {
            if (_surface.Bitmap == null) return;
            bool prevShowH = _hScrollBar.IsVisible;
            bool prevShowV = _vScrollBar.IsVisible;
            _syncingScrollBars = true;
            try
            {
                var (bmpW, bmpH) = _surface.GetEffectiveBmpDims();
                double vpW = _surface.Bounds.Width;
                double vpH = _surface.Bounds.Height;
                double m = _surface.PanMargin;

                bool showH = bmpW - vpW >= 1.0;
                bool showV = bmpH - vpH >= 1.0;

                _hScrollBar.IsVisible = showH;
                if (showH)
                {
                    double excessW = bmpW - vpW + 2 * m;
                    _hScrollBar.Maximum = excessW;
                    _hScrollBar.ViewportSize = vpW;
                    _hScrollBar.Value = Math.Clamp(m - _surface.TransX, 0, excessW);
                }

                _vScrollBar.IsVisible = showV;
                if (showV)
                {
                    double excessH = bmpH - vpH + 2 * m;
                    _vScrollBar.Maximum = excessH;
                    _vScrollBar.ViewportSize = vpH;
                    _vScrollBar.Value = Math.Clamp(m - _surface.TransY, 0, excessH);
                }
                // Keep right-aligned labels clear of the vertical scrollbar
                double sbW = _vScrollBar.Bounds.Width > 0 ? _vScrollBar.Bounds.Width : 14.0;
                _surface.RightInset = showV ? sbW : 0.0;
            }
            finally { _syncingScrollBars = false; }
            if (_hScrollBar.IsVisible != prevShowH || _vScrollBar.IsVisible != prevShowV)
                ViewportChanged?.Invoke(this, EventArgs.Empty);
        }

        // ── Public helpers ────────────────────────────────────────────────────

        /// <summary>Resets zoom and centers the image to fill the viewport.</summary>
        public void FitToView() => _surface.FitToView();

        /// <summary>
        /// Requests a redraw of the surface without rebuilding the bitmap.
        /// Used internally after axis-scale property edits where pixel values are unchanged.
        /// </summary>
        internal void InvalidateSurface() => _surface.InvalidateVisual();

        /// <summary>
        /// Fired at the top of <see cref="Refresh"/>, before the bitmap is rebuilt. Distinct from
        /// <see cref="BitmapRefreshed"/> (which also fires for routine property-driven repaints such
        /// as a LUT or range change): this event fires only when <see cref="Refresh"/> itself — the
        /// public "pixel values changed externally" entry point — is called. <see cref="MxView"/> has
        /// no way to know why <see cref="Refresh"/> was called (only that it was), so this signals
        /// exactly that and nothing more; an owner that embeds <see cref="MxView"/> as an internal
        /// component (e.g. <see cref="MxPlot.UI.Avalonia.Views.MatrixPlotter"/>) can subscribe to
        /// react even when <see cref="Refresh"/> is invoked directly on this control rather than
        /// through the owner.
        /// </summary>
        public event EventHandler? RefreshRequested;

        /// <summary>
        /// Rebuilds the bitmap from the current <see cref="MatrixData"/> pixel values and redraws.
        /// Call this after modifying data values in-place (e.g. after writing new samples into the array).
        /// </summary>
        public void Refresh()
        {
            RefreshRequested?.Invoke(this, EventArgs.Empty);
            _surface.RebuildAndInvalidate();
        }

        /// <summary>
        /// Applies zoom and translation directly for cross-view sync.
        /// Exits fit-to-view mode and updates the scrollbars.
        /// </summary>
        public void ApplyZoomAndTrans(double zoom, double tx, double ty)
        {
            _surface.ApplyZoomAndTrans(zoom, tx, ty);
            SyncScrollBars();
        }

        /// <summary>True when the horizontal scrollbar is visible (content wider than the viewport).</summary>
        internal bool HasHorizontalScrollbar => _hScrollBar.IsVisible;

        /// <summary>True when the vertical scrollbar is visible (content taller than the viewport).</summary>
        internal bool HasVerticalScrollbar => _vScrollBar.IsVisible;

        /// <summary>
        /// Returns the post-transform, aspect-corrected bitmap dimensions in screen pixels
        /// at the current zoom level. Accounts for <see cref="ViewTransform"/> rotations.
        /// </summary>
        internal (double w, double h) GetEffectiveBmpDims() => _surface.GetEffectiveBmpDims();
        internal (double w, double h) GetNaturalDims() => _surface.GetNaturalDims();

        // ── Image rendering / export ─────────────────────────────────────────

        /// <summary>
        /// Renders the current frame at the specified pixel dimensions into a new bitmap.
        /// Applies <see cref="ViewTransform"/>, aspect correction, and optionally user overlays.
        /// Returns <c>null</c> when no data is loaded.
        /// </summary>
        public RenderTargetBitmap? RenderToBitmap(int width, int height, bool withOverlays = false)
        {
            if (_surface.Bitmap == null) return null;
            var rtb = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            RenderToBitmap(rtb, withOverlays);
            return rtb;
        }

        /// <summary>
        /// Renders the current frame into a caller-owned <paramref name="target"/>, at that bitmap's
        /// own <c>PixelSize</c> -- the same output as the allocating
        /// overload above, which is implemented in terms of this one. For callers that render
        /// repeatedly (e.g. feeding every frame of a live capture to a video encoder) and want one
        /// bitmap reused instead of one allocated per frame.
        /// </summary>
        /// <remarks>
        /// Touches nothing outside <paramref name="target"/>: the live view is neither re-rendered
        /// nor changed. This used to end with an InvalidateVisual, from when the capture path
        /// rendered the live control itself (<c>RenderTargetBitmap.Render(_surface)</c>) with
        /// <see cref="Overlays.OverlayManager.BeginCapture"/>'s visibility override in effect --
        /// that left the override baked into the on-screen visual until it was invalidated. Drawing
        /// through <see cref="RenderSurface.RenderClean"/> into an independent bitmap replaced that
        /// long ago, so there is no longer anything to restore.
        /// <see cref="RenderSurface.RenderClean"/> also applies the overlay override itself, hence
        /// no BeginCapture/EndCapture wrapper here either - it would only set the same value twice.
        /// The drawing context clears <paramref name="target"/> to transparent, so a reused bitmap
        /// never shows the previous frame through wherever this one does not reach.
        /// </remarks>
        public void RenderToBitmap(RenderTargetBitmap target, bool withOverlays = false)
        {
            if (_surface.Bitmap == null) return;
            var px = target.PixelSize;
            using var ctx = target.CreateDrawingContext();
            _surface.RenderClean(ctx, px.Width, px.Height, withOverlays);
        }

        /// <summary>
        /// Saves the current frame as a PNG file at <paramref name="path"/>.
        /// Overwrites existing files without confirmation.
        /// </summary>
        public void SaveAsPng(string path, int width, int height, bool withOverlays = false)
        {
            var rtb = RenderToBitmap(width, height, withOverlays);
            rtb?.Save(path);
        }

        // ── Clipboard copy ────────────────────────────────────────────────────

        /// <summary>
        /// Shows the copy dialog, then dispatches to
        /// <see cref="CopyImageAsync"/> or <see cref="CopyCsvAsync"/> based on the user's choice.
        /// </summary>
        internal async Task ShowCopyDialogAsync()
        {
            if (_surface.Bitmap == null) return;
            var owner = TopLevel.GetTopLevel(_surface) as Window;
            if (owner == null) return;

            var (natW, natH) = _surface.GetNaturalDims();
            int naturalW = Math.Max(1, (int)Math.Round(natW));
            int naturalH = Math.Max(1, (int)Math.Round(natH));

            var (effW, effH) = _surface.GetEffectiveBmpDims();
            int displayW = Math.Max(1, (int)Math.Round(effW));
            int displayH = Math.Max(1, (int)Math.Round(effH));

            // Build a correctly-transformed thumbnail (applies ViewTransform such as XZ/ZY flips)
            const double maxThumbW = 78, maxThumbH = 58;
            double ta = (double)naturalW / naturalH;
            int tw = ta >= maxThumbW / maxThumbH ? (int)maxThumbW : Math.Max(1, (int)Math.Round(maxThumbH * ta));
            int th = ta >= maxThumbW / maxThumbH ? Math.Max(1, (int)Math.Round(maxThumbW / ta)) : (int)maxThumbH;
            var thumb = RenderToBitmap(tw, th);

            var dlg = new CopyImageDialog(thumb, naturalW, naturalH, displayW, displayH,
                refreshPreview: ov => RenderToBitmap(tw, th, ov),
                showOverlaysOption: OverlayManager.Objects.Count > 0);
            await dlg.ShowDialog(owner);
            if (dlg.Result == null) return;

            var res = dlg.Result;
            if (res.Mode == CopyMode.Text)
            {
                await CopyCsvAsync(res.Separator);
                CopiedToClipboard?.Invoke(this, "Data copied to clipboard");
            }
            else
            {
                await CopyImageAsync(res.Width, res.Height, res.WithOverlays);
                CopiedToClipboard?.Invoke(this, "Image copied to clipboard");
            }
        }

        /// <summary>
        /// Renders the current frame at the specified pixel dimensions and copies it to the clipboard as a bitmap.
        /// </summary>
        public async Task CopyImageAsync(int width, int height, bool withOverlays = false)
        {
            var rtb = RenderToBitmap(width, height, withOverlays);
            if (rtb == null) return;
            var clipboard = TopLevel.GetTopLevel(_surface)?.Clipboard;
            if (clipboard == null) return;

            // Cache PNG bytes for same-process retrieval on macOS.
            // On macOS, Avalonia's GetDataAsync cannot read back native NSPasteboard image
            // data written by SetBitmapAsync, so MxPlotAppWindow.GetClipboardBitmapAsync
            // uses this cache when the in-process clipboard format is detected.
            using var ms = new MemoryStream();
            rtb.Save(ms);
            LastCopiedPng = ms.ToArray();

            await clipboard.SetBitmapAsync(rtb);
        }

        /// <summary>
        /// PNG bytes of the most recently copied image within this process.
        /// Read by <c>MxPlotAppWindow.GetClipboardBitmapAsync</c> on macOS where
        /// <c>GetDataAsync</c> cannot retrieve native NSPasteboard image data.
        /// </summary>
        public static byte[]? LastCopiedPng { get; private set; }

        /// <summary>Sets <see cref="LastCopiedPng"/> from within the assembly (e.g. region copy).</summary>
        internal static void SetLastCopiedPng(byte[]? bytes) => LastCopiedPng = bytes;

        /// <summary>
        /// Copies the current frame data to the clipboard as delimited text.
        /// </summary>
        public async Task CopyCsvAsync(string separator = "\t")
        {
            var data = MatrixData;
            if (data == null) return;

            int frame = FrameIndex;
            var sb = new StringBuilder();

            for (int y = data.YCount - 1; y >= 0; y--) // Iterate in Y-reversed order so that the first line corresponds to the top of the displayed image
            {
                for (int x = 0; x < data.XCount; x++)
                {
                    if (x > 0) sb.Append(separator);
                    sb.Append(data.GetValueAt(x, y, frame).ToString("G6", CultureInfo.InvariantCulture));
                }
                sb.AppendLine();
            }

            var clipboard = TopLevel.GetTopLevel(_surface)?.Clipboard;
            if (clipboard == null) return;
            await clipboard.SetTextAsync(sb.ToString());
        }

        // ── Overlay context menu ──────────────────────────────────────────────

        private void OnSurfaceContextRequested(object? sender, ContextRequestedEventArgs e)
        {
            e.TryGetPosition(_surface, out var pos);

            Debug.WriteLine($"[MxView.OnSurfaceContextRequested] e.Handled = {e.Handled}, pos={pos}");

            var menu = new ContextMenu();


            // ① Object-specific items (click landed on an existing overlay)
            bool hasObjectItems = false;
            foreach (var oi in OverlayManager.GetContextMenuItems(pos))
            {
                var item = BuildMenuItem(oi);
                if (item != null)
                {
                    menu.Items.Add(item);
                    hasObjectItems = true;
                }
            }
            if (hasObjectItems)
            {
                // Overlay has items: show only the overlay context menu, suppress the standard MxView menu.
                menu.Open(_surface);
                e.Handled = true;
                return;
            }

            // Right-click missed every overlay: clear any current selection before falling
            // through to the plotter's own menu below, so a selected-but-not-hit overlay
            // doesn't linger selected with no menu to show for it (PowerPoint-style click-away
            // deselect, as opposed to Illustrator's selection-follows-the-object convention).
            // A no-op when nothing is selected.
            OverlayManager.ClearSelection();

            // Extra items injected by the host (e.g. Axis Scale… for side views)
            bool hasExtraItems = false;
            if (SideViewMenuItemsProvider != null)
            {
                foreach (var extraItem in SideViewMenuItemsProvider())
                {
                    menu.Items.Add(extraItem);
                    hasExtraItems = true;
                }
                if (hasExtraItems)
                    menu.Items.Add(new Separator());
            }

            if (!EnableBuiltInContextMenu)
            {
                if (hasExtraItems)
                {
                    menu.Open(_surface);
                    e.Handled = true;
                }
                return;
            }

            // ── Complex display mode submenu ─────────────────────────────────────
            // Complex only: its entries are ComplexValueMode. A registered custom struct with several
            // value modes is shown in its first one, with no choice offered (see ShownValueMode).
            if (MatrixData is MatrixData<System.Numerics.Complex>)
            {
                var complexMenu = new MenuItem { Header = "Complex Value", FontSize = 11 };
                complexMenu.Icon = MakeIconSlot(MenuIcons.ComplexZ);

                foreach (var mode in Enum.GetValues<ComplexValueMode>())
                {
                    var capture = mode;
                    var item = new MenuItem
                    {
                        Header = capture switch
                        {
                            ComplexValueMode.Magnitude => "Magnitude",
                            ComplexValueMode.Real      => "Real",
                            ComplexValueMode.Imaginary => "Imaginary",
                            ComplexValueMode.Phase     => "Phase",
                            ComplexValueMode.Power     => "Power",
                            _                          => capture.ToString(),
                        },
                        FontSize = 11,
                        ToggleType = MenuItemToggleType.Radio,
                        IsChecked  = _surface.ComplexValueMode == mode,
                    };
                    item.Click += (_, _) =>
                    {
                        _surface.ComplexValueMode = capture;
                        // Trigger OrthogonalViewController sync across all views
                        SyncComplexValueModeRequested?.Invoke(this, capture);
                    };
                    complexMenu.Items.Add(item);
                }

                menu.Items.Add(complexMenu);
                menu.Items.Add(new Separator());
            }

            // ② Copy image to clipboard
            var copyItem = new MenuItem { Header = "Copy Image\u2026", FontSize = 11 };
            copyItem.Icon = MakeIconSlot(MenuIcons.Image);
            copyItem.Click += async (_, _) => await ShowCopyDialogAsync();
            menu.Items.Add(copyItem);

            // ② Export as submenu (provided by MatrixPlotter; filtering is done by the provider)
            var exportFormats = ExportFormatsProvider?.Invoke().ToArray() ?? [];
            if (exportFormats.Length > 0)
            {
                var exportMenu = new MenuItem { Header = "Export as", FontSize = 11 };
                exportMenu.Icon = MakeIconSlot(MenuIcons.Save);
                foreach (var fmt in exportFormats)
                {
                    var fmtCapture = fmt;
                    var fmtItem = new MenuItem { Header = fmtCapture.Label, FontSize = 11 };
                    if (!string.IsNullOrEmpty(fmtCapture.Hint))
                        ToolTip.SetTip(fmtItem, fmtCapture.Hint);
                    fmtItem.Click += async (_, _) => await fmtCapture.Action();
                    exportMenu.Items.Add(fmtItem);
                }
                menu.Items.Add(exportMenu);
            }

            menu.Items.Add(new Separator());

            // ③ Crop shortcut
            menu.Items.Add(MakeItem("Crop", () => CropRequested?.Invoke(this, EventArgs.Empty), MenuIcons.Crop));
            if (ExtractFrameAllowed)
                menu.Items.Add(MakeItem("Extract Frame", () => ExtractFrameRequested?.Invoke(this, EventArgs.Empty), MenuIcons.Duplicate));
            if (ExtractDimensionAllowed)
                menu.Items.Add(MakeItem("Extract...", () => ExtractDimensionRequested?.Invoke(this, EventArgs.Empty), MenuIcons.Duplicate));
            menu.Items.Add(new Separator());

            // ④ The two overlays used most are offered here as well as in the submenu.
            menu.Items.Add(MakeItem("Add Line", () => OverlayManager.StartCreating(new LineObject()), MenuIcons.Plus));
            menu.Items.Add(MakeItem("Add Rectangle", () => OverlayManager.StartCreating(new RectObject()), MenuIcons.Plus));

            // ⑤ Overlay creation submenu
            var overlayMenu = new MenuItem { Header = "Overlay", FontSize = 11 };
            overlayMenu.Icon = MakeIconSlot(MenuIcons.Layers);

            overlayMenu.Items.Add(MakeItem("Add Line", () => OverlayManager.StartCreating(new LineObject()), MenuIcons.Plus));
            overlayMenu.Items.Add(MakeItem("Add Rectangle", () => OverlayManager.StartCreating(new RectObject()), MenuIcons.Plus));
            overlayMenu.Items.Add(MakeItem("Add Oval", () => OverlayManager.StartCreating(new OvalObject()), MenuIcons.Plus));
            overlayMenu.Items.Add(MakeItem("Add Target", () => OverlayManager.StartCreating(new TargetingObject()), MenuIcons.Plus));
            overlayMenu.Items.Add(MakeItem("Add Text", () =>
            {
                // TextObject.FontSize is in data-pixel units (ScaleFontWithZoom ties it to the
                // image, not the screen), so a fixed default reads as tiny on a large image and
                // oversized on a small one. Scale the initial size to the image instead -- 8% of
                // the shorter dimension (rounded to a whole pixel), floored so a very small image
                // doesn't get illegible text.
                var text = new TextObject { ShowBorder = false };
                if (MatrixData is { } md)
                    text.FontSize = Math.Max(6.0, Math.Round(0.08 * Math.Min(md.XCount, md.YCount)));
                OverlayManager.StartCreating(text);
            }, MenuIcons.Plus));
            overlayMenu.Items.Add(MakeItem("Select Area", () => OverlayManager.StartCreating(new SelectionRect()), MenuIcons.SelectRect));
            overlayMenu.Items.Add(new Separator());
            overlayMenu.Items.Add(MakeItem("Paste", () => OverlayManager.PasteOverlays(), MenuIcons.Paste));
            overlayMenu.Items.Add(MakeItem("Clear All", () => OverlayManager.ClearAll(), MenuIcons.TrashCan));
            overlayMenu.Items.Add(MakeItem(
                OverlayManager.OverlaysVisible ? "Hide Overlays" : "Show Overlays",
                () => OverlayManager.OverlaysVisible = !OverlayManager.OverlaysVisible,
                OverlayManager.OverlaysVisible ? MenuIcons.EyeOff : MenuIcons.Eye));

            menu.Items.Add(overlayMenu);

            menu.Open(_surface);
            e.Handled = true;
        }

        private static Control? BuildMenuItem(OverlayMenuEntry oi) => OverlayMenuFactory.Create(oi);

        private static MenuItem MakeItem(string header, Action click, Geometry? icon = null)
        {
            var item = new MenuItem { Header = header, FontSize = 11 };
            if (icon != null)
                item.Icon = MakeIconSlot(icon);
            item.Click += (_, _) => click();
            return item;
        }

        private static PathIcon MakeIconSlot(Geometry icon) => OverlayMenuFactory.MakeIconSlot(icon);
    }
}
