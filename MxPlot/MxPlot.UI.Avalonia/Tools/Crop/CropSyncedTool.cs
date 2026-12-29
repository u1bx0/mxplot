using Avalonia.Media;
using MxPlot.Core;
using System;

namespace MxPlot.UI.Avalonia.Tools
{
    /// <summary>
    /// The crop of a window synced to the window that started one. Its region is that window's region
    /// moved by an offset of its own, fitted to this window's data. The user can move the ROIs, which
    /// changes the offset, but not resize them; the other window decides when to apply or cancel.
    /// </summary>
    internal sealed class CropSyncedTool : IPlotterTool
    {
        private static readonly Color Accent = Color.Parse("#E57373");

        private readonly CropRoiSet _rois = new(Accent, moveOnly: true);
        private PlotterToolContext? _ctx;
        private CropSyncedPanel? _panel;
        private CropPanelHost? _panelHost;
        private bool _disposed;

        private CropRoiBounds _leader;
        private int _offsetX;
        private int _offsetY;
        private int _offsetZ;

        // The depth-axis range to cut, which is kept while the side views show another axis or are closed.
        private CropMode _mode = CropMode.XY;
        private string? _zAxisName;
        private int _zStart;
        private int _zCount = -1;

        public CropSyncedTool(CropRoiBounds initial) => _leader = initial;

        public event EventHandler<IMatrixData?>? Completed;
        public event EventHandler? Cancelled;

        /// <summary>Parameters computed by <see cref="ForceApply"/>, read by the host after <see cref="Completed"/> fires.</summary>
        public CropTool.CropParameters? Parameters { get; private set; }

        /// <summary>The "Replace data" setting of the window being followed; set before <see cref="ForceApply"/>.</summary>
        public bool ReplaceData { get; set; }

        /// <summary>The "This frame only" setting of the window being followed; set before <see cref="ForceApply"/>.</summary>
        public bool ThisFrameOnly { get; set; }

        /// <summary>
        /// The frame index of the window being followed, used when <see cref="ThisFrameOnly"/> is set and
        /// this window has that frame.
        /// </summary>
        public int LeaderFrameIndex { get; set; }

        public void Invoke(PlotterToolContext ctx)
        {
            _ctx = ctx;
            var data = ctx.Data;
            if (data == null) return;

            _mode = _leader.Mode;
            _zAxisName = _leader.ZAxisName;
            _zStart = _leader.ZStart;
            _zCount = _leader.ZCount;

            var wanted = new CropRegion(_leader.X, _leader.Y, _leader.Width, _leader.Height);
            _rois.Attach(ctx.MainView.OverlayManager, data.XCount, data.YCount, wanted);
            _offsetX = _rois.Region.X - _leader.X;
            _offsetY = _rois.Region.Y - _leader.Y;
            _rois.Edited += OnRoiMoved;
            AttachSides();

            _panel = new CropSyncedPanel(Accent);
            _panel.ResetOffsetRequested += ResetOffset;
            _panelHost = CropPanelHost.Show(ctx, _panel.Root, () => null);
            UpdateInfoText();
        }

        public void NotifyContextChanged(PlotterToolContext newContext)
        {
            if (_disposed || _ctx == null || newContext.Data is not { } data) return;
            _ctx = newContext;
            _panelHost?.UseViewContext(newContext);

            _rois.SetXyExtent(data.XCount, data.YCount);
            var region = _rois.Region.ClampXY(data.XCount, data.YCount);

            if (newContext.OrthoPanel == null || newContext.DepthAxisName == null)
            {
                _rois.DetachSides();
                _rois.Show(region);
                return;
            }

            _rois.Show(region);
            if (_rois.HasSides)
            {
                _rois.SetZExtent(data[newContext.DepthAxisName]?.Count ?? 1);
                ShowZRange();
            }
            else
            {
                AttachSides();
            }
        }

        /// <summary>Moves this window's region to follow the new region of the window that started the crop.</summary>
        public void SyncUpdateLeaderBounds(CropRoiBounds leader)
        {
            if (_disposed || _ctx?.Data is not { } data) return;
            _leader = leader;

            var region = (_rois.Region with
            {
                X = leader.X + _offsetX,
                Y = leader.Y + _offsetY,
                Width = leader.Width,
                Height = leader.Height,
            }).ClampXY(data.XCount, data.YCount);
            _offsetX = region.X - leader.X;
            _offsetY = region.Y - leader.Y;

            bool hasLeaderAxis = leader.ZAxisName != null && data.Axes.FindAxis(leader.ZAxisName) != null;
            if (hasLeaderAxis)
            {
                _mode = leader.Mode;
                _zAxisName = leader.ZAxisName;
                _zStart = Math.Clamp(leader.ZStart + _offsetZ, 0, data[leader.ZAxisName!]?.Count - 1 ?? 0);
                _zCount = leader.ZCount;
                _offsetZ = _zStart - leader.ZStart;
            }
            else
            {
                // Without the axis being cut, all of its positions are retained.
                _mode = CropMode.XY;
                if (leader.ZCount == -1)
                {
                    _zStart = 0;
                    _zCount = -1;
                    _offsetZ = 0;
                }
            }

            _rois.Show(region);
            if (_rois.HasSides && (SideAxisIs(leader.ZAxisName) || leader.ZCount == -1))
                ShowZRange();

            _panel?.SetZInfo(leader.Mode == CropMode.XY || leader.ZCount <= 0 ? null
                : hasLeaderAxis ? $"{leader.ZAxisName}: {_zStart + 1}\u2013{_zStart + _zCount} ({_zCount})"
                : "All frames retained");
            UpdateInfoText();
        }

        /// <summary>
        /// Puts this window's region back on the position of the one it follows. An offset remains where
        /// this window's data is too small to hold the region there.
        /// </summary>
        private void ResetOffset()
        {
            _offsetX = 0;
            _offsetY = 0;
            _offsetZ = 0;
            SyncUpdateLeaderBounds(_leader);
        }

        private bool SideAxisIs(string? axisName) =>
            _ctx?.DepthAxisName != null && string.Equals(_ctx.DepthAxisName, axisName, StringComparison.OrdinalIgnoreCase);

        private void AttachSides()
        {
            if (_ctx?.Data is not { } data || _ctx.OrthoPanel is not { } ortho || _ctx.DepthAxisName == null) return;

            int zCount = data.Axes.FindAxis(_ctx.DepthAxisName)?.Count ?? 1;
            _rois.AttachSides(ortho.BottomView.OverlayManager, ortho.RightView.OverlayManager, zCount);
            ShowZRange();
        }

        /// <summary>
        /// Shows the range to cut on the side ROIs, or the full extent when they show another axis than
        /// the one being cut.
        /// </summary>
        private void ShowZRange()
        {
            int extent = _rois.ZCount;
            bool shows = SideAxisIs(_zAxisName) && _zCount > 0;
            int start = shows ? Math.Clamp(_zStart, 0, extent - 1) : 0;
            int count = shows ? Math.Min(_zCount, extent - start) : extent;
            _rois.Show(_rois.Region with { ZStart = start, ZCount = count });
        }

        private void OnRoiMoved()
        {
            var region = _rois.Region;
            _offsetX = region.X - _leader.X;
            _offsetY = region.Y - _leader.Y;
            if (_rois.HasSides && SideAxisIs(_leader.ZAxisName))
            {
                _zStart = region.ZStart;
                _zCount = region.ZCount;
                _offsetZ = _zStart - _leader.ZStart;
            }
            UpdateInfoText();
        }

        private void UpdateInfoText()
        {
            if (_panel == null) return;
            _panel.CanResetOffset = _offsetX != 0 || _offsetY != 0 || _offsetZ != 0;

            var region = _rois.Region;
            string offset = _rois.HasSides
                ? $"({Signed(_offsetX)}, {Signed(_offsetY)}, {Signed(_offsetZ)})"
                : $"({Signed(_offsetX)}, {Signed(_offsetY)}) px";
            _panel.SetInfo($"Offset = {offset}\nSize = {region.Width} \u00d7 {region.Height} px");

            static string Signed(int v) => v >= 0 ? $"+{v}" : $"{v}";
        }

        /// <summary>Applies the crop with this window's region, as the window it follows applies its own.</summary>
        public void ForceApply()
        {
            Parameters = ComputeParameters();
            Cleanup();
            Completed?.Invoke(this, null);
        }

        public void ForceCancel()
        {
            Cleanup();
            Cancelled?.Invoke(this, EventArgs.Empty);
        }

        private CropTool.CropParameters? ComputeParameters()
        {
            if (_ctx?.Data is not { } data) return null;

            var mode = _mode;
            if (mode != CropMode.XY && (_zAxisName == null || data.Axes.FindAxis(_zAxisName) == null))
                mode = CropMode.XY;
            bool hasZ = mode != CropMode.XY;

            var r = _rois.Region;
            return new CropTool.CropParameters(r.X, r.Y, r.Width, r.Height, ReplaceData, ThisFrameOnly,
                ThisFrameOnly ? LeaderFrameIndex : -1,
                Mode: mode,
                ZAxisName: hasZ ? _zAxisName : null,
                ZStart: hasZ ? _zStart : 0,
                ZCount: hasZ ? _zCount : -1);
        }

        public void Dispose()
        {
            if (_disposed) return;
            Cleanup();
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
