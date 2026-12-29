using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System;

namespace MxPlot.UI.Avalonia.Tools
{
    /// <summary>The panel of a window synced to another window's crop.</summary>
    internal sealed class CropSyncedPanel
    {
        private readonly TextBlock _infoText;
        private readonly TextBlock _zInfoText;
        private readonly Button _resetOffset;

        public event Action? ResetOffsetRequested;

        public Border Root { get; }

        public CropSyncedPanel(Color accent)
        {
            _infoText = CropPanelHost.MakeInfoText(2);
            _zInfoText = CropPanelHost.MakeInfoText(1);
            _zInfoText.IsVisible = false;

            var title = new TextBlock
            {
                Text = "\u2192 Crop (Synced)",
                FontWeight = FontWeight.Bold,
                FontSize = CropPanelHost.FontSize,
                Foreground = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Center,
            };

            // Shown only while this window's ROI is offset from the one it follows.
            _resetOffset = new Button
            {
                Content = "\u21ba",
                FontSize = CropPanelHost.FontSize,
                Padding = new Thickness(4, 1, 4, 1),
                MinWidth = 0,
                MinHeight = 0,
                Height = 20,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsVisible = false,
            };
            ToolTip.SetTip(_resetOffset, "Reset offset");
            _resetOffset.Click += (_, _) => ResetOffsetRequested?.Invoke();

            // Fixed height keeps the rows below from moving when the button appears.
            var header = new Grid { Height = 20 };
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            Grid.SetColumn(title, 0);
            Grid.SetColumn(_resetOffset, 1);
            header.Children.Add(title);
            header.Children.Add(_resetOffset);

            var stack = new StackPanel { Spacing = 0 };
            stack.Children.Add(header);
            stack.Children.Add(_infoText);
            stack.Children.Add(_zInfoText);
            Root = CropPanelHost.MakeFrame(stack, Color.FromArgb(180, accent.R, accent.G, accent.B));
        }

        public bool CanResetOffset { set => _resetOffset.IsVisible = value; }

        public void SetInfo(string text)
        {
            _infoText.Text = text;
            ToolTip.SetTip(_infoText, text);
        }

        /// <summary>Shows <paramref name="text"/> in the depth-axis row, or hides the row when it is <c>null</c>.</summary>
        public void SetZInfo(string? text)
        {
            if (text != null) _zInfoText.Text = text;
            _zInfoText.IsVisible = text != null;
        }
    }
}
