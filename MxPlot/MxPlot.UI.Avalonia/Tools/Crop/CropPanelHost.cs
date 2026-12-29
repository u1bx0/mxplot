using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MxPlot.UI.Avalonia.Overlays.Shapes;
using System;

namespace MxPlot.UI.Avalonia.Tools
{
    /// <summary>
    /// Keeps a crop panel in the window's overlay layer, on the main view: in its top-left corner, or in
    /// the first corner that does not cover a given ROI.
    /// </summary>
    internal sealed class CropPanelHost : IDisposable
    {
        public const double PanelWidth = 200;
        public const double FontSize = 11;
        public const double InfoFontSize = 10;

        private readonly PlotterToolContext _ctx;
        private readonly OverlayLayer _overlay;
        private readonly Border _panel;
        private readonly Func<RoiObject?> _keepClear;
        private readonly EventHandler _layoutHandler;
        private readonly EventHandler _themeHandler;
        private PlotterToolContext _viewContext;

        private CropPanelHost(PlotterToolContext ctx, OverlayLayer overlay, Border panel, Func<RoiObject?> keepClear)
        {
            _ctx = ctx;
            _viewContext = ctx;
            _overlay = overlay;
            _panel = panel;
            _keepClear = keepClear;
            _layoutHandler = (_, _) => Position();
            _themeHandler = (_, _) => _panel.Background = MenuBackground();
        }

        /// <summary>Wraps <paramref name="content"/> in the panel frame shared by both crop panels.</summary>
        public static Border MakeFrame(Control content, Color borderColor)
        {
            content.Margin = new Thickness(10, 8, 10, 10);
            return new Border
            {
                Child = content,
                BorderBrush = new SolidColorBrush(borderColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Width = PanelWidth,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = MenuBackground(),
            };
        }

        public static TextBlock MakeInfoText(double topMargin) => new()
        {
            FontSize = InfoFontSize,
            Opacity = 0.85,
            Margin = new Thickness(0, topMargin, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        /// <summary>Shows the panel; returns <c>null</c> when the window has no overlay layer.</summary>
        public static CropPanelHost? Show(PlotterToolContext ctx, Border panel, Func<RoiObject?> keepClear)
        {
            var overlay = OverlayLayer.GetOverlayLayer(ctx.HostVisual);
            if (overlay == null) return null;

            var host = new CropPanelHost(ctx, overlay, panel, keepClear);
            overlay.Children.Add(panel);
            host.Position();
            if (ctx.HostVisual is Control control) control.LayoutUpdated += host._layoutHandler;
            if (Application.Current is { } app) app.ActualThemeVariantChanged += host._themeHandler;
            return host;
        }

        public void UseViewContext(PlotterToolContext ctx) => _viewContext = ctx;

        public void Position()
        {
            var mainView = _viewContext.MainView;
            var origin = mainView.TranslatePoint(new Point(0, 0), _overlay);
            if (!origin.HasValue) return;
            var pt = origin.Value;
            const double Margin = 4.0;

            var chosen = new Point(pt.X + Margin, pt.Y + Margin);
            if (_keepClear() is { } roi)
            {
                double viewW = mainView.Bounds.Width;
                double viewH = mainView.Bounds.Height;
                double panelW = _panel.Bounds.Width > 0 ? _panel.Bounds.Width : PanelWidth;
                double panelH = _panel.Bounds.Height > 0 ? _panel.Bounds.Height : 120;

                var vp = mainView.GetOverlayViewport();
                var a = vp.WorldToScreen(new Point(roi.X, roi.Y));
                var b = vp.WorldToScreen(new Point(roi.X + roi.Width, roi.Y + roi.Height));
                var roiRect = new Rect(
                    new Point(pt.X + Math.Min(a.X, b.X), pt.Y + Math.Min(a.Y, b.Y)),
                    new Point(pt.X + Math.Max(a.X, b.X), pt.Y + Math.Max(a.Y, b.Y)));

                Point[] candidates =
                [
                    chosen,
                    new(pt.X + viewW - panelW - Margin, pt.Y + Margin),
                    new(pt.X + Margin, pt.Y + viewH - panelH - Margin),
                    new(pt.X + viewW - panelW - Margin, pt.Y + viewH - panelH - Margin),
                ];
                foreach (var c in candidates)
                {
                    if (!new Rect(c.X, c.Y, panelW, panelH).Intersects(roiRect))
                    {
                        chosen = c;
                        break;
                    }
                }
            }

            Canvas.SetLeft(_panel, chosen.X);
            Canvas.SetTop(_panel, chosen.Y);
        }

        public void Dispose()
        {
            _overlay.Children.Remove(_panel);
            if (_ctx.HostVisual is Control control) control.LayoutUpdated -= _layoutHandler;
            if (Application.Current is { } app) app.ActualThemeVariantChanged -= _themeHandler;
        }

        private static IBrush? MenuBackground() =>
            Application.Current?.TryGetResource("MenuPopupBg", Application.Current.ActualThemeVariant, out var r) == true
                ? r as IBrush
                : new SolidColorBrush(Color.FromArgb(220, 36, 36, 36));
    }
}
