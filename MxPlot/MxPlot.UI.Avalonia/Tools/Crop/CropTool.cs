using Avalonia.Controls;
using MxPlot.Core;
using MxPlot.UI.Avalonia.Overlays.Shapes;
using System;

namespace MxPlot.UI.Avalonia.Tools
{
    /// <summary>
    /// Interactive crop.
    /// <list type="bullet">
    ///   <item>Puts an ROI on the main view and, while the orthogonal views are open, on the side views.</item>
    ///   <item>Shows a panel with the mode (XY, Substack, 3D), the output options and Apply / Cancel.</item>
    ///   <item>On Apply: sets <see cref="Parameters"/> and fires <see cref="Completed"/>; the host cuts the data.</item>
    ///   <item>On Cancel or forced <see cref="Dispose"/>: removes all overlays silently.</item>
    /// </list>
    /// Windows synced to this one run a <c>CropSyncedTool</c>, which follows the region reported by
    /// <c>RoiBoundsChanged</c>.
    /// </summary>
    public sealed class CropTool : IPlotterTool
    {
        private readonly CropRoiSet _rois = new();
        private PlotterToolContext? _ctx;
        private CropPanel? _panel;
        private CropPanelHost? _panelHost;
        private bool _disposed;
        private CropMode _mode = CropMode.XY;
        private CropRoiBounds? _finalBounds;

        // The selection of each part, preserved across mode switches.
        private CropRegion? _xyCache;
        private (int Start, int Count)? _zCache;

        private static bool _lastReplaceData = false;
        private static bool _lastThisFrameOnly = false;

        public CropTool() { }

        public event EventHandler<IMatrixData?>? Completed;
        public event EventHandler? Cancelled;

        /// <summary>Parameters computed on Apply click, read by the host after Completed fires.</summary>
        public CropParameters? Parameters { get; private set; }

        /// <summary>Describes the crop region and output options chosen by the user.</summary>
        /// <param name="FrameIndex">The frame index that was cropped. Meaningful only when <see cref="ThisFrameOnly"/> is <c>true</c>.</param>
        public sealed record CropParameters(
            int X, int Y, int Width, int Height,
            bool ReplaceData, bool ThisFrameOnly, int FrameIndex = 0,
            CropMode Mode = CropMode.XY,
            string? ZAxisName = null,
            int ZStart = 0, int ZCount = -1);

        /// <summary>
        /// Optional initial XY ROI in data pixel-index space, set before <see cref="Invoke"/>. Without it
        /// the ROI takes the middle half of the data.
        /// </summary>
        internal CropRoiBounds? InitialLeaderBounds { get; set; }

        /// <summary>
        /// Set before <see cref="Invoke"/> to disable the panel's "Replace data" checkbox.
        /// See <c>MatrixPlotter.IsReplaceDataBlocked</c>.
        /// </summary>
        internal bool IsReplaceDataBlocked { get; set; }

        /// <summary>The current region, or <c>null</c> when the tool is not running.</summary>
        internal CropRoiBounds? CurrentBounds => _ctx?.Data == null ? null : Bounds();

        /// <summary>The region captured immediately before <see cref="Completed"/> was fired.</summary>
        internal CropRoiBounds? FinalBounds => _finalBounds;

        /// <summary>Raised when the user changes the region or the mode.</summary>
        internal event EventHandler<CropRoiBounds>? RoiBoundsChanged;

        private string AxisName => _ctx?.DepthAxisName ?? "Z";

        private bool HasOrtho => _ctx?.OrthoPanel != null;

        // ── IPlotterTool ────────────────────────────────────────────────────

        public void Invoke(PlotterToolContext ctx)
        {
            _ctx = ctx;
            var data = ctx.Data;
            if (data == null) return;

            var initial = InitialLeaderBounds is { } b
                ? new CropRegion(b.X, b.Y, b.Width, b.Height)
                : DefaultRegion(data);
            _rois.Attach(ctx.MainView.OverlayManager, data.XCount, data.YCount, initial);
            _rois.Xy.ShowSizeEditHint = true;
            _rois.Xy.SizeEditRequested += async (_, _) => await EditXySizeAsync();
            _rois.Edited += OnRoiEdited;
            AttachSides();

            bool isMultiFrame = data.FrameCount > 1;
            _panel = new CropPanel(isMultiFrame, data.IsVirtual, IsReplaceDataBlocked,
                _lastReplaceData, _lastThisFrameOnly);
            _panel.ApplyRequested += Apply;
            _panel.CancelRequested += Cancel;
            _panel.SizeRequested += async () =>
            {
                // Substack keeps the XY area at full extent, so the Z range is the size to edit there.
                if (_mode == CropMode.Substack) await EditZRangeAsync();
                else await EditXySizeAsync();
            };
            _panel.ModeSelected += OnModeSelected;
            _panel.Resized += () => _panelHost?.Position();
            _panel.SetModes(HasOrtho, AxisName, _mode);
            _panel.ShowMode(_mode, AxisName);
            _panelHost = CropPanelHost.Show(ctx, _panel.Root, () => _rois.Xy);
            UpdateInfoText();
        }

        public void Dispose()
        {
            if (_disposed) return;
            Cleanup();
        }

        /// <summary>
        /// Called by the host whenever the orthogonal view axis or data context changes while the crop is
        /// in progress.
        /// </summary>
        /// <remarks>
        /// Switching the depth axis calls this twice: first with no depth axis, then with the new one.
        /// Without side views the mode falls back to <see cref="CropMode.XY"/>; side ROIs start at the
        /// full extent of their axis.
        /// </remarks>
        public void NotifyContextChanged(PlotterToolContext newContext)
        {
            if (_disposed || _ctx == null || newContext.Data is not { } data) return;
            _ctx = newContext;
            _panelHost?.UseViewContext(newContext);

            _rois.SetXyExtent(data.XCount, data.YCount);
            _rois.Show(_rois.Region.ClampXY(data.XCount, data.YCount));

            _panel?.SetModes(HasOrtho, AxisName, _mode);
            if (!HasOrtho && _mode != CropMode.XY) OnModeSelected(CropMode.XY);
            _panel?.ShowMode(_mode, AxisName);

            if (newContext.OrthoPanel == null || newContext.DepthAxisName == null)
            {
                _rois.DetachSides();
            }
            else if (_rois.HasSides)
            {
                int zCount = data[newContext.DepthAxisName]?.Count ?? 1;
                _rois.SetZExtent(zCount);
                _rois.Show(_rois.Region with { ZStart = 0, ZCount = zCount });
            }
            else
            {
                AttachSides();
            }
        }

        // ── Region ────────────────────────────────────────────────────────────

        private static CropRegion DefaultRegion(IMatrixData data) =>
            new(data.XCount / 4, data.YCount - data.YCount / 4 - data.YCount / 2, data.XCount / 2, data.YCount / 2);

        /// <summary>Adds the side ROIs, covering the whole depth axis, when the orthogonal views are open.</summary>
        private void AttachSides()
        {
            if (_ctx?.Data is not { } data || _ctx.OrthoPanel is not { } ortho || _ctx.DepthAxisName == null) return;

            int zCount = data.Axes.FindAxis(_ctx.DepthAxisName)?.Count ?? 1;
            _rois.AttachSides(ortho.BottomView.OverlayManager, ortho.RightView.OverlayManager, zCount);
            _rois.Show(_rois.Region with { ZStart = 0, ZCount = zCount });
            foreach (var roi in new[] { _rois.Xz!, _rois.Zy! })
            {
                roi.ShowSizeEditHint = true;
                roi.SizeEditRequested += async (_, _) => await EditZRangeAsync();
            }
        }

        private CropRoiBounds Bounds()
        {
            var r = _rois.Region;
            bool hasZ = _mode != CropMode.XY && _rois.HasSides;
            return new CropRoiBounds(r.X, r.Y, r.Width, r.Height,
                ZAxisName: hasZ ? _ctx?.DepthAxisName : null,
                ZStart: hasZ ? r.ZStart : 0,
                ZCount: hasZ ? r.ZCount : -1,
                Mode: _mode);
        }

        /// <summary>Follows an edit of a ROI or of a dialog: adjusts the mode, then reports the region.</summary>
        private void OnRoiEdited()
        {
            // An edit that the current mode cannot express makes it a 3D crop: Substack ignores the XY
            // area, and XY keeps the whole depth axis. This is decided before RoiBoundsChanged so that
            // synced windows receive the new mode.
            bool needsVolume =
                (_mode == CropMode.Substack && !_rois.IsFullXY)
                || (_mode == CropMode.XY && _rois.HasSides && !_rois.Region.IsFullZ(_rois.ZCount));
            if (needsVolume) PromoteToVolume();

            UpdateInfoText();
            _panelHost?.Position();
            RoiBoundsChanged?.Invoke(this, Bounds());
        }

        private void PromoteToVolume()
        {
            _mode = CropMode.Volume;
            _rois.Xy.IsMoveOnly = false;
            _panel?.ShowRowsFor(_mode, HasOrtho);
            _panel?.ShowMode(_mode, AxisName);
        }

        /// <summary>
        /// Called when the user picks a mode. Saves the parts that held a selection, then shows the parts
        /// the new mode cuts: full XY for Substack, full Z for XY.
        /// </summary>
        private void OnModeSelected(CropMode newMode)
        {
            var oldMode = _mode;
            _mode = newMode;

            if (_ctx?.Data is { } data && _rois.HasSides)
            {
                var r = _rois.Region;
                if (oldMode != CropMode.Substack) _xyCache = r;
                if (oldMode != CropMode.XY) _zCache = (r.ZStart, r.ZCount);

                if (newMode == CropMode.Substack)
                    r = r with { X = 0, Y = 0, Width = data.XCount, Height = data.YCount };
                else if (oldMode == CropMode.Substack && _xyCache is { } c)
                    r = (r with { X = c.X, Y = c.Y, Width = c.Width, Height = c.Height }).ClampXY(data.XCount, data.YCount);

                if (newMode == CropMode.XY)
                    r = r with { ZStart = 0, ZCount = _rois.ZCount };
                else if (oldMode == CropMode.XY)
                    r = WithSavedZ(r);

                _rois.Show(r);
            }

            // Substack keeps the XY ROI at full extent, so it cannot be dragged or resized by its handles.
            _rois.Xy.IsMoveOnly = newMode == CropMode.Substack;
            _panel?.ShowRowsFor(newMode, HasOrtho);
            _panel?.ShowMode(newMode, AxisName);
            UpdateInfoText();

            if (_ctx?.Data != null)
                RoiBoundsChanged?.Invoke(this, Bounds());
        }

        /// <summary>The saved Z range fitted to the axis, or its middle half when there is none.</summary>
        private CropRegion WithSavedZ(CropRegion r)
        {
            int extent = _rois.ZCount;
            if (_zCache is { } z)
            {
                int count = Math.Min(z.Count, extent);
                return r with { ZStart = Math.Clamp(z.Start, 0, extent - count), ZCount = count };
            }
            return r with { ZStart = extent / 4, ZCount = Math.Max(1, extent / 2) };
        }

        // ── Panel text ────────────────────────────────────────────────────────

        private void UpdateInfoText()
        {
            if (_panel == null || _ctx?.Data is not { } data) return;
            var r = _rois.Region;

            bool hasScale = data.XCount > 1 && data.YCount > 1
                         && !double.IsNaN(data.XStep) && !double.IsNaN(data.YStep);
            if (hasScale)
            {
                double physX = data.XMin + r.X * data.XStep;
                double physY = data.YMin + r.Y * data.YStep;
                double scaledW = r.Width * Math.Abs(data.XStep);
                double scaledH = r.Height * Math.Abs(data.YStep);
                _panel.SetInfo($"W \u00d7 H = {scaledW:G4}\u00d7{scaledH:G4} [{r.Width}\u00d7{r.Height}]");
                _rois.Xy.PositionLabel = $"({physX:G4}, {physY:G4})\n[{r.X}, {r.Y}]";
            }
            else
            {
                _panel.SetInfo($"W \u00d7 H = {r.Width} \u00d7 {r.Height} px");
                _rois.Xy.PositionLabel = $"[{r.X}, {r.Y}]";
            }

            UpdateZInfoText(data);
        }

        private void UpdateZInfoText(IMatrixData data)
        {
            if (_panel is not { IsZInfoVisible: true } || !_rois.HasSides) return;

            var axis = _ctx?.DepthAxisName != null ? data.Dimensions[_ctx.DepthAxisName] : null;
            int start = _rois.Region.ZStart;
            int count = _rois.Region.ZCount;
            int end = start + count - 1;

            if (axis != null && axis.Step != 0)
            {
                string unit = string.IsNullOrEmpty(axis.Unit) ? "" : $" {axis.Unit}";
                _panel.SetZInfo($"{axis.Name}: {axis.Min + start * axis.Step:G4} to {axis.Min + end * axis.Step:G4}{unit} "
                    + $"[{start + 1}\u2013{end + 1}: {count}]");
            }
            else
            {
                _panel.SetZInfo($"{axis?.Name ?? "Z"}: {start + 1}\u2013{end + 1} [{count}]");
            }
        }

        // ── Size dialogs ──────────────────────────────────────────────────────

        private async System.Threading.Tasks.Task EditXySizeAsync()
        {
            if (_ctx == null || TopLevel.GetTopLevel(_ctx.HostVisual) is not Window owner) return;

            RoiObject roi = _rois.Xy;
            var dlg = new CropRoiSizeDialog(roi.Width, roi.Height, _ctx.Data);
            var result = await dlg.ShowCenteredOnAsync(owner, _ctx.HostVisual);

            if (result is { } r && _ctx != null)
            {
                roi.ApplySizeFromDialog(r.W, r.H);
                _ctx.MainView.OverlayManager.InvalidateVisual();
            }
        }

        private async System.Threading.Tasks.Task EditZRangeAsync()
        {
            if (_ctx == null || !_rois.HasSides || TopLevel.GetTopLevel(_ctx.HostVisual) is not Window owner) return;

            var axis = _ctx.DepthAxisName != null ? _ctx.Data?.Dimensions[_ctx.DepthAxisName] : null;
            double step = axis?.Step ?? 0;
            string unit = axis?.Unit ?? "";
            string name = axis?.Name ?? "Z";

            var dlg = new CropRoiSizeDialog(
                currentWidthPx: _rois.Region.ZStart,
                currentHeightPx: _rois.Region.ZCount,
                widthLabel: $"{name} start:",
                heightLabel: $"{name} count:",
                widthScaleStep: step,
                heightScaleStep: step,
                widthScaleUnit: unit,
                heightScaleUnit: unit,
                maxWidthPx: _rois.ZCount - 1,   // start can be at most ZCount-1
                maxHeightPx: _rois.ZCount,      // count can be at most ZCount
                linkHeightMaxToWidth: true);    // count max = ZCount - start
            dlg.Title = "Z Range";

            var result = await dlg.ShowCenteredOnAsync(owner, _ctx.HostVisual);

            if (result is { } r && _ctx != null && _rois.HasSides)
            {
                int count = Math.Clamp((int)Math.Round(r.H), 1, _rois.ZCount);
                int start = Math.Clamp((int)Math.Round(r.W), 0, _rois.ZCount - count);
                _rois.Show(_rois.Region with { ZStart = start, ZCount = count });
                OnRoiEdited();
            }
        }

        // ── Completion ────────────────────────────────────────────────────────

        private void Apply()
        {
            Parameters = ComputeParameters();
            _finalBounds = _ctx?.Data == null ? null : Bounds();
            Cleanup();
            Completed?.Invoke(this, null);
        }

        private void Cancel()
        {
            Cleanup();
            Cancelled?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Programmatically cancels the crop (equivalent to the user clicking Cancel).</summary>
        internal void ForceCancel() => Cancel();

        private CropParameters? ComputeParameters()
        {
            if (_ctx?.Data == null) return null;

            bool replaceData = _panel?.ReplaceData == true;
            bool thisFrameOnly = _panel?.ThisFrameOnly == true;
            _lastReplaceData = replaceData;
            _lastThisFrameOnly = thisFrameOnly;

            var r = _rois.Region;
            bool hasZ = _mode != CropMode.XY;
            // FrameIndex -1: the host takes its own active index.
            return new CropParameters(r.X, r.Y, r.Width, r.Height, replaceData, thisFrameOnly, -1,
                Mode: _mode,
                ZAxisName: hasZ ? _ctx.DepthAxisName : null,
                ZStart: hasZ && _rois.HasSides ? r.ZStart : 0,
                ZCount: hasZ && _rois.HasSides ? r.ZCount : -1);
        }

        private void Cleanup()
        {
            _disposed = true;
            if (_ctx == null) return;
            _rois.Remove();
            _panelHost?.Dispose();
            _ctx = null;
        }
    }
}
