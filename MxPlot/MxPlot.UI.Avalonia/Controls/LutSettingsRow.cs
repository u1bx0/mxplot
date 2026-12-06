using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using System;

namespace MxPlot.UI.Avalonia.Controls
{
    /// <summary>
    /// The detail row of a LUT display: <c>[Level] [number] [invert] | [histogram]</c>. The histogram takes the
    /// remaining width, within limits. The owner wires the controls to its display settings.
    /// </summary>
    public class LutSettingsRow : StackPanel
    {
        private const double MaxHistogramWidth = 280.0;
        private const double MinHistogramWidth = 50.0;
        // The width of everything but the histogram: label, number box, invert button, separator and spacing.
        private const double FixedElementsWidth = 197.0;

        private readonly Border _separator;

        /// <summary>Creates the row.</summary>
        public LutSettingsRow()
        {
            Orientation = Orientation.Horizontal;
            Spacing = 4;

            LevelLabel = new TextBlock
            {
                Text = "Level:",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            LevelBox = new NumericUpDown
            {
                Minimum = 2,
                Maximum = 4096,
                Value = 256,
                Increment = 1,
                Width = 60,
                Height = 20,
                MinHeight = 0,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new global::Avalonia.Thickness(4, 0),
            };
            LevelBox.Classes.Add("compact");

            InvertButton = new ToggleButton
            {
                // A half-filled circle: a circle outline with its right half filled. PathIcon only fills, so
                // the outline is part of the geometry.
                // Original - no upstream match
                Content = new PathIcon
                {
                    Data = Geometry.Parse(
                        "F1 " +
                        "M 8,1 A 7,7 0 0,1 8,15 A 7,7 0 0,1 8,1 Z " +
                        "M 8,2 A 6,6 0 0,0 8,14 L 8,2 Z"),
                    Width = 14,
                    Height = 14,
                },
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                MinHeight = 0,
                Height = 20,
                Margin = new global::Avalonia.Thickness(2, 0, 0, 0),
                Padding = new global::Avalonia.Thickness(5, 0),
            };
            ToolTip.SetTip(InvertButton, "Invert LUT");

            _separator = new Border
            {
                Width = 1,
                Background = Brushes.Gray,
                Margin = new global::Avalonia.Thickness(5, 3),
            };

            Histogram = new HistogramPlotControl
            {
                Width = MaxHistogramWidth,
                Height = 24,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new global::Avalonia.Thickness(0, 2, 0, 4),
            };

            Children.Add(LevelLabel);
            Children.Add(LevelBox);
            Children.Add(InvertButton);
            Children.Add(_separator);
            Children.Add(Histogram);

            SizeChanged += (_, e) => Histogram.Width
                = Math.Clamp(e.NewSize.Width - FixedElementsWidth, MinHistogramWidth, MaxHistogramWidth);
        }

        /// <summary>The label before the number of levels.</summary>
        public TextBlock LevelLabel { get; }

        /// <summary>The number of levels of the lookup table.</summary>
        public NumericUpDown LevelBox { get; }

        /// <summary>Checked while the lookup table is inverted.</summary>
        public ToggleButton InvertButton { get; }

        /// <summary>The histogram with the draggable bounds of the value range.</summary>
        public HistogramPlotControl Histogram { get; }

        /// <summary>
        /// Whether the level and invert settings are shown; without them the row holds the label and the
        /// histogram. <see langword="true"/> by default.
        /// </summary>
        public bool AreLutSettingsVisible
        {
            get => LevelBox.IsVisible;
            set => LevelBox.IsVisible = InvertButton.IsVisible = _separator.IsVisible = value;
        }

        /// <inheritdoc/>
        protected override Type StyleKeyOverride => typeof(StackPanel);
    }
}
