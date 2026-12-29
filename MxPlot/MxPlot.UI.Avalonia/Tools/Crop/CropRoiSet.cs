using Avalonia;
using Avalonia.Media;
using MxPlot.UI.Avalonia.Overlays;
using MxPlot.UI.Avalonia.Overlays.Shapes;
using System;

namespace MxPlot.UI.Avalonia.Tools
{
    /// <summary>
    /// The ROIs that show one <see cref="CropRegion"/>: on the main (XY) view and, while the orthogonal
    /// views are open, on the XZ (bottom) and ZY (right) views. The region is the state; the ROIs display
    /// it. When the user edits one ROI, the region is read from it and the others are drawn again.
    /// </summary>
    /// <remarks>
    /// This class alone converts between data indices and the ROIs' world coordinates, in which pixel
    /// centres are integers, so edges lie at n − 0.5:
    /// <list type="bullet">
    ///   <item>XY view: bitmap space (Y down), so Y is inverted.</item>
    ///   <item>XZ view: horizontal = data X, vertical = Z index, not inverted.</item>
    ///   <item>ZY view: horizontal = data Y, vertical = Z inverted.</item>
    /// </list>
    /// </remarks>
    internal sealed class CropRoiSet
    {
        private enum Plane { XY, XZ, ZY }

        private readonly Color? _accent;
        private readonly bool _moveOnly;
        private OverlayManager? _main;
        private OverlayManager? _bottom;
        private OverlayManager? _right;
        private int _xCount;
        private int _yCount;

        public CropRoiSet(Color? accent = null, bool moveOnly = false)
        {
            _accent = accent;
            _moveOnly = moveOnly;
            Xy = NewRoi();
        }

        public RoiObject Xy { get; }

        /// <summary>The ROI of the XZ view; <c>null</c> while the side views have none.</summary>
        public RoiObject? Xz { get; private set; }

        /// <summary>The ROI of the ZY view; <c>null</c> while the side views have none.</summary>
        public RoiObject? Zy { get; private set; }

        public bool HasSides => Xz != null;

        /// <summary>The number of positions along the depth axis of the side views.</summary>
        public int ZCount { get; private set; }

        public CropRegion Region { get; private set; }

        public bool IsFullXY => Region.IsFullXY(_xCount, _yCount);

        /// <summary>Raised after the user has moved or resized one of the ROIs and the others have followed.</summary>
        public event Action? Edited;

        private RoiObject NewRoi()
        {
            var roi = new RoiObject { IsMoveOnly = _moveOnly };
            if (_accent is { } c) roi.AccentColor = c;
            return roi;
        }

        /// <summary>Puts the XY ROI on the main view and shows <paramref name="region"/> fitted to the data.</summary>
        public void Attach(OverlayManager main, int xCount, int yCount, CropRegion region)
        {
            _main = main;
            SetXyExtent(xCount, yCount);
            Xy.BoundsChanged += (_, _) => OnEdited(Plane.XY);
            Show(region.ClampXY(xCount, yCount));
            main.AddObject(Xy);
        }

        public void SetXyExtent(int xCount, int yCount)
        {
            _xCount = xCount;
            _yCount = yCount;
            Xy.DataBounds = new Rect(-0.5, -0.5, xCount, yCount);
        }

        /// <summary>Adds the two side ROIs. Call <see cref="Show"/> afterwards to place them.</summary>
        public void AttachSides(OverlayManager bottom, OverlayManager right, int zCount)
        {
            _bottom = bottom;
            _right = right;
            Xz = NewRoi();
            Zy = NewRoi();
            SetZExtent(zCount);
            Xz.BoundsChanged += (_, _) => OnEdited(Plane.XZ);
            Zy.BoundsChanged += (_, _) => OnEdited(Plane.ZY);
            bottom.AddObject(Xz);
            right.AddObject(Zy);
        }

        public void SetZExtent(int zCount)
        {
            ZCount = zCount;
            if (Xz != null) Xz.DataBounds = new Rect(-0.5, -0.5, _xCount, zCount);
            if (Zy != null) Zy.DataBounds = new Rect(-0.5, -0.5, _yCount, zCount);
        }

        public void DetachSides()
        {
            if (Xz != null) _bottom?.RemoveObject(Xz);
            if (Zy != null) _right?.RemoveObject(Zy);
            Xz = null;
            Zy = null;
        }

        public void Remove()
        {
            DetachSides();
            _main?.RemoveObject(Xy);
        }

        /// <summary>Takes <paramref name="region"/> as it is and draws all ROIs from it.</summary>
        public void Show(CropRegion region)
        {
            Region = region;
            Draw(source: null);
        }

        // The edited ROI is left alone: a drag moves it in small steps, which snapping it back to the
        // rounded region would swallow.
        private void Draw(RoiObject? source)
        {
            var r = Region;
            if (source != Xy) Set(Xy, r.X - 0.5, _yCount - r.Y - r.Height - 0.5, r.Width, r.Height);
            if (Xz != null && source != Xz) Set(Xz, r.X - 0.5, r.ZStart - 0.5, r.Width, r.ZCount);
            if (Zy != null && source != Zy) Set(Zy, r.Y - 0.5, ZCount - r.ZStart - r.ZCount - 0.5, r.Height, r.ZCount);

            _main?.InvalidateVisual();
            if (!HasSides) return;
            _bottom?.InvalidateVisual();
            _right?.InvalidateVisual();
        }

        private static void Set(RoiObject roi, double x, double y, double width, double height)
        {
            roi.X = x;
            roi.Y = y;
            roi.Width = width;
            roi.Height = height;
        }

        private void OnEdited(Plane plane)
        {
            var source = plane switch { Plane.XY => Xy, Plane.XZ => Xz!, _ => Zy! };

            // Each edge is rounded by itself and the size taken from the rounded edges, so that
            // floating-point noise cannot drop a row or column.
            int left = Edge(source.X);
            int right = Edge(source.X + source.Width);
            int top = Edge(source.Y);
            int bottom = Edge(source.Y + source.Height);

            Region = plane switch
            {
                Plane.XY => Region with { X = left, Y = _yCount - bottom, Width = right - left, Height = bottom - top },
                Plane.XZ => Region with { X = left, Width = right - left, ZStart = top, ZCount = bottom - top },
                _ => Region with { Y = left, Height = right - left, ZStart = ZCount - bottom, ZCount = bottom - top },
            };
            Draw(source);
            Edited?.Invoke();
        }

        private static int Edge(double world) => (int)Math.Round(world + 0.5, MidpointRounding.AwayFromZero);
    }
}
