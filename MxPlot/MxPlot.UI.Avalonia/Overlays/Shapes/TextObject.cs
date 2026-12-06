using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using MxPlot.Core;
using MxPlot.UI.Avalonia.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MxPlot.UI.Avalonia.Overlays.Shapes
{
    /// <summary>
    /// A text label overlay with a resizable bounding-box border and clipped text rendering.
    /// </summary>
    public sealed class TextObject : BoundingBoxBase
    {
        public string Text            { get; set; } = "Text";
        public double FontSize        { get; set; } = 12.0;
        public string FontFamily      { get; set; } = "Arial";
        public Color  BackgroundColor  { get; set; } = Color.FromArgb(180, 255, 255, 255);
        public bool   ShowBackground   { get; set; } = true;
        public bool   ShowBorder        { get; set; } = true;
        /// <summary>
        /// When <c>true</c>, font size scales proportionally with the viewport zoom
        /// so that 100% zoom corresponds to the raw <see cref="FontSize"/> value.
        /// </summary>
        public bool   ScaleFontWithZoom { get; set; } = true;

        /// <summary>
        /// The data source used to resolve format tokens such as <c>{i}</c> and <c>{p}</c>.
        /// Set by <see cref="MatrixPlotter"/> when this object is added to an overlay manager.
        /// </summary>
        public IMatrixData? DataContext { get; set; }

        /// <summary>
        /// The axes whose indices and positions the format tokens read, in place of the axes of
        /// <see cref="DataContext"/>. For a host that keeps the position of each axis itself.
        /// </summary>
        public IReadOnlyList<Axis>? Axes { get; set; }

        /// <summary>
        /// Menu entry for "Edit…".
        /// The host assigns <see cref="OverlayMenuEntry.Handler"/> after the object is added;
        /// the entry is hidden when no handler is assigned.
        /// </summary>
        public OverlayMenuEntry Edit { get; } = new("Edit…", icon: MenuIcons.Edit, tooltip: "Edit this text");

        /// <summary>Double-click invokes the <see cref="Edit"/> handler rather than the pen editor.</summary>
        public override void OnDoubleClicked() => Edit.Handler?.Invoke();

        public TextObject() { PenColor = Colors.Black; }

        public TextObject(double x, double y, string text) : this()
        {
            X = x; Y = y; Text = text;
            Width  = 80;
            Height = 28;
        }

        public override void SetCreationBounds(Point start, Point end)
        {
            SetCreationBoundsInternal(start, end);
            //if (Width  < 30) Width  = 80;
            //if (Height < 16) Height = 28;
        }

        public override void Draw(AvaloniaOverlayGraphics g)
        {
            if (Width <= 0 || Height <= 0) return;

            if (ShowBackground)
                g.FillRectangle(BackgroundColor, X, Y, Width, Height);

            var (color, dash) = GetDrawingPen();
            if (ShowBorder)
                g.DrawRectangle(color, PenWidth, dash, X, Y, Width, Height, IsScaledPenWidth);

            g.DrawStringInRect(GetFormattedText(), PenColor, X, Y, Width, Height,
                screenPad: 4.0, fontSize: FontSize, fontFamily: FontFamily,
                scaleWithZoom: ScaleFontWithZoom);

            DrawHandles(g);
        }

        public override HandleType HitTest(Point location, AvaloniaViewport vp)
        {
            var result = HitTestBoundingBox(location, vp, testEdges: true);
            if (result != HandleType.None) return result;

            // Interior fill: also selectable when clicking inside the box
            var tl = vp.WorldToScreen(new Point(X,         Y));
            var br = vp.WorldToScreen(new Point(X + Width, Y + Height));
            var rect = new Rect(Math.Min(tl.X, br.X), Math.Min(tl.Y, br.Y),
                                Math.Abs(br.X - tl.X), Math.Abs(br.Y - tl.Y));
            return rect.Contains(location) ? HandleType.Body : HandleType.None;
        }

        // {axis:kind} with an optional decimals, where the axis is a number or a name: {p}, {N:i}, {Name:pF2}
        private static readonly Regex TokenPattern = new(@"\{(?:(\d+|[A-Za-z_][A-Za-z0-9_]*):)?([ip])(?:F(\d+))?\}");

        /// <summary>
        /// Resolves format tokens in <see cref="Text"/> against the current axis state of <see cref="Axes"/>, or of
        /// <see cref="DataContext"/> when <see cref="Axes"/> is not set.
        /// </summary>
        /// <remarks>
        /// Supported tokens, where an axis is given by its order N or by its name (not case sensitive):
        /// <c>{i}</c> = index of axis 0,
        /// <c>{p}</c> = value of axis 0,
        /// <c>{N:i}</c> or <c>{Name:i}</c> = index of the axis,
        /// <c>{N:p}</c> or <c>{Name:p}</c> = value of the axis,
        /// <c>{N:pFn}</c> or <c>{Name:pFn}</c> = value of the axis formatted to n decimal places.
        /// A token of an axis that does not exist gives <c>NaN</c>.
        /// </remarks>
        internal string GetFormattedText()
        {
            var axes = Axes ?? DataContext?.Axes;
            if (axes == null || axes.Count == 0 || !Text.Contains('{'))
                return Text;
            try
            {
                return TokenPattern.Replace(Text, m =>
                {
                    Axis? axis = null;
                    string spec = m.Groups[1].Value;
                    if (spec.Length == 0)
                        axis = axes[0];
                    else if (char.IsDigit(spec[0]))
                        axis = int.TryParse(spec, out int order) && order < axes.Count ? axes[order] : null;
                    else
                        axis = axes.FirstOrDefault(a => string.Equals(a.Name, spec, StringComparison.OrdinalIgnoreCase));
                    if (axis == null)
                        return "NaN";
                    if (m.Groups[2].Value == "i")
                        return axis.Index.ToString();
                    double pos = axis.Value;
                    return m.Groups[3].Success && int.TryParse(m.Groups[3].Value, out int decimals)
                        ? pos.ToString($"F{decimals}")
                        : pos.ToString();
                });
            }
            catch
            {
                return Text;
            }
        }

        public override void Move(double dx, double dy) { X += dx; Y += dy; }

        public override void Resize(HandleType handle, Point worldNewPos) =>
            ResizeBoundingBox(handle, worldNewPos);

        public override Cursor GetCursor(HandleType handle, AvaloniaViewport vp) =>
            GetResizeCursor(handle, vp);

        public override IEnumerable<OverlayMenuEntry>? GetContextMenuItems()
        {
            yield return Edit;
            yield return OverlayMenuEntry.Separator();
            // Edit… already covers text, font, colors and options, so the generic pen editor is not offered.
            foreach (var item in base.GetContextMenuItems() ?? [])
            {
                if (ReferenceEquals(item, PenEdit)) continue;
                yield return item;
            }
        }
    }
}
