using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Layout;
using Avalonia.Media;
using MxPlot.UI.Avalonia.Helpers;
using MxPlot.UI.Avalonia.Rendering;
using System;

namespace MxPlot.UI.Avalonia.Controls
{
    /// <summary>
    /// The <c>[Composite]</c> button of a display header: its menu chooses the value-range scope and, for a host
    /// without another way to do it, offers to switch back to LUT mode.
    /// </summary>
    public class CompositeModeButton : Button
    {
        private readonly Func<CompositeRangeScope> _scope;
        private readonly Action<CompositeRangeScope> _chooseScope;
        private readonly Action? _switchToLut;
        private readonly Func<IImage?>? _lutPreview;
        private readonly ContextMenu _menu = new();

        /// <summary>Creates the button.</summary>
        /// <param name="scope">Returns the current scope; asked each time the menu opens.</param>
        /// <param name="chooseScope">Called with the scope chosen in the menu.</param>
        /// <param name="switchToLut">
        /// Called when "Switch to LUT mode" is chosen; <see langword="null"/> leaves the entry out.
        /// </param>
        /// <param name="lutPreview">Returns the color bar of the LUT that would be shown, if any.</param>
        public CompositeModeButton(Func<CompositeRangeScope> scope, Action<CompositeRangeScope> chooseScope,
            Action? switchToLut, Func<IImage?>? lutPreview = null)
        {
            _scope = scope;
            _chooseScope = chooseScope;
            _switchToLut = switchToLut;
            _lutPreview = lutPreview;

            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3,
                Children =
                {
                    new TextBlock { Text = "Composite", FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
                },
            };
            Height = 20;
            MinHeight = 0;
            Padding = new Thickness(6, 0);
            Margin = new Thickness(4, 0);
            VerticalAlignment = VerticalAlignment.Center;
            VerticalContentAlignment = VerticalAlignment.Center;
            Background = Brushes.Transparent;
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 160, 160, 160));
            BorderThickness = new Thickness(1);
            ContextMenu = _menu;
        }

        /// <inheritdoc/>
        protected override Type StyleKeyOverride => typeof(Button);

        /// <inheritdoc/>
        protected override void OnClick()
        {
            base.OnClick();

            // Built on every click so that the marked entry is the current scope.
            _menu.Items.Clear();
            AddScopeItem(CompositeRangeScope.Global, "Shared range", "One Min/Max for all channels");
            AddScopeItem(CompositeRangeScope.ChannelWise, "Per-channel range", "Each channel keeps its own");
            if (_switchToLut is { } toLut) AddSwitchItem(toLut);

            _menu.PlacementTarget = this;
            _menu.Placement = PlacementMode.AnchorAndGravity;
            _menu.PlacementAnchor = PopupAnchor.BottomLeft;
            _menu.PlacementGravity = PopupGravity.BottomRight;
            _menu.Open(this);
        }

        private void AddSwitchItem(Action toLut)
        {
            _menu.Items.Add(new Separator());
            var switchToLut = new MenuItem
            {
                Header = "Switch to LUT mode",
                Icon = _lutPreview?.Invoke() is { } preview
                    ? new Image { Source = preview, Width = 14, Height = 14, Stretch = Stretch.Fill }
                    : new PathIcon { Data = MenuIcons.Palette, Width = 14, Height = 14 },
                FontSize = 11,
            };
            switchToLut.Click += (_, _) => toLut();
            _menu.Items.Add(switchToLut);
        }

        private void AddScopeItem(CompositeRangeScope scope, string label, string description)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, -24, 0) };
            header.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                MinWidth = 100,
                VerticalAlignment = VerticalAlignment.Center,
            });
            header.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(140, 140, 140)),
                VerticalAlignment = VerticalAlignment.Center,
            });
            // The selected entry is marked in the icon slot (not with MenuItem's own toggle glyph) so the
            // dot and the "Switch to LUT mode" icon share one column. The unchecked entry gets an empty
            // placeholder of the same size to keep the labels aligned. PathIcon stretches the geometry to
            // its own size, so the dot is drawn small inside a 14x14 slot.
            var marker = new Border { Width = 14, Height = 14 };
            if (_scope() == scope)
                marker.Child = new PathIcon { Data = MenuIcons.RadioDot, Width = 8, Height = 8 };
            var item = new MenuItem { Header = header, Icon = marker };
            item.Click += (_, _) => _chooseScope(scope);
            _menu.Items.Add(item);
        }
    }
}
