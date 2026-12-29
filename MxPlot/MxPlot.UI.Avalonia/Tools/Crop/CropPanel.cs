using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MxPlot.UI.Avalonia.Helpers;
using MxPlot.UI.Avalonia.Views;
using System;

namespace MxPlot.UI.Avalonia.Tools
{
    /// <summary>
    /// The panel of the window that starts a crop. It holds no crop state: it reports what the user does
    /// and shows what <see cref="CropTool"/> tells it.
    /// </summary>
    internal sealed class CropPanel
    {
        private const double FontSize = CropPanelHost.FontSize;

        private static bool _expanded = false; // kept across invocations

        private readonly Button _sizeButton;
        private readonly ComboBox? _modeCombo;
        private readonly PathIcon? _hintIcon;
        private readonly TextBlock _infoText;
        private readonly TextBlock _zInfoText;
        private readonly CheckBox _replaceDataChk;
        private readonly CheckBox _thisFrameOnlyChk;
        private bool _refreshingModes;

        public event Action? ApplyRequested;
        public event Action? CancelRequested;
        public event Action? SizeRequested;
        public event Action<CropMode>? ModeSelected;

        /// <summary>Raised when the panel has changed its size and may need to be placed again.</summary>
        public event Action? Resized;

        public Border Root { get; }

        public CropPanel(bool isMultiFrame, bool isVirtual, bool isReplaceDataBlocked, bool replaceData, bool thisFrameOnly)
        {
            // Header: [Crop button (+ mode ComboBox if multi-frame)] [✓] [✗] [▼/▲]
            // The Crop button opens the size dialog without the user having to find the ROI,
            // which may be only a few pixels wide on a large image.
            _sizeButton = MakeHeaderButton("Crop", FontSize, new Thickness(4, 1, 4, 1));
            _sizeButton.FontWeight = FontWeight.Bold;
            _sizeButton.VerticalAlignment = VerticalAlignment.Center;
            _sizeButton.Click += (_, _) => SizeRequested?.Invoke();

            Control modeControl;
            if (isMultiFrame)
            {
                _modeCombo = new ComboBox
                {
                    FontSize = FontSize,
                    Padding = new Thickness(4, 1, 4, 1),
                    MinHeight = 0,
                    Height = 20,
                    Width = 72,
                    Margin = new Thickness(4, 0, 0, 0),
                };
                _modeCombo.SelectionChanged += (_, _) =>
                {
                    if (_refreshingModes) return;
                    if (_modeCombo.SelectedItem is ComboBoxItem { Tag: CropMode m })
                        ModeSelected?.Invoke(m);
                };
                _hintIcon = new PathIcon
                {
                    Data = MenuIcons.Info,
                    Width = 12,
                    Height = 12,
                    Foreground = new SolidColorBrush(Color.Parse("#29B6F6")),
                    Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsVisible = false,
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(_sizeButton);
                row.Children.Add(_hintIcon);
                row.Children.Add(_modeCombo);
                modeControl = row;
            }
            else
            {
                _sizeButton.HorizontalAlignment = HorizontalAlignment.Left;
                modeControl = _sizeButton;
            }

            // Compact ✓ / ✗ buttons shown in collapsed mode
            var compactApply = MakeHeaderButton("\u2713", FontSize, new Thickness(4, 1, 4, 1));
            compactApply.Margin = new Thickness(4, 0, 0, 0);
            ToolTip.SetTip(compactApply, "Apply");
            compactApply.Click += (_, _) => ApplyRequested?.Invoke();

            var compactCancel = MakeHeaderButton("\u2717", FontSize, new Thickness(4, 1, 4, 1));
            compactCancel.Margin = new Thickness(2, 0, 0, 0);
            ToolTip.SetTip(compactCancel, "Cancel");
            compactCancel.Click += (_, _) => CancelRequested?.Invoke();

            var expand = MakeHeaderButton("", 8, new Thickness(3, 1, 3, 1));
            expand.Margin = new Thickness(2, 0, 0, 0);

            var header = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
            header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            for (int i = 0; i < 3; i++) header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            Control[] cells = [modeControl, compactApply, compactCancel, expand];
            for (int i = 0; i < cells.Length; i++)
            {
                Grid.SetColumn(cells[i], i);
                header.Children.Add(cells[i]);
            }

            // Detail rows (collapsible)
            _infoText = CropPanelHost.MakeInfoText(2);
            _zInfoText = CropPanelHost.MakeInfoText(1);
            _zInfoText.IsVisible = false;

            _replaceDataChk = ControlFactory.MakeCheckBox("Replace data", fontSize: FontSize);
            _replaceDataChk.Margin = new Thickness(0, 0, 0, -10);
            _replaceDataChk.IsChecked = replaceData;
            ProcessingDialogBase.LockBlockedReplaceCheckBox(_replaceDataChk, isReplaceDataBlocked);

            _thisFrameOnlyChk = ControlFactory.MakeCheckBox("This frame only", fontSize: FontSize);
            _thisFrameOnlyChk.Margin = new Thickness(0, 0, 0, -7);
            _thisFrameOnlyChk.IsVisible = isMultiFrame;
            _thisFrameOnlyChk.IsChecked = isMultiFrame && thisFrameOnly;

            var apply = MakeActionButton("Apply");
            apply.Click += (_, _) => ApplyRequested?.Invoke();
            var cancel = MakeActionButton("Cancel");
            cancel.Click += (_, _) => CancelRequested?.Invoke();
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 4,
                Margin = new Thickness(0, 6, 0, 0),
            };
            buttons.Children.Add(apply);
            buttons.Children.Add(cancel);

            var detail = new StackPanel { Spacing = 0 };
            detail.Children.Add(_infoText);
            detail.Children.Add(_zInfoText);
            detail.Children.Add(_replaceDataChk);
            if (isMultiFrame) detail.Children.Add(_thisFrameOnlyChk);
            if (isVirtual)
            {
                detail.Children.Add(new TextBlock
                {
                    Text = "\u26a0 Virtual frames \u2014 crop may take time",
                    FontSize = CropPanelHost.InfoFontSize,
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 180, 0)),
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }
            detail.Children.Add(buttons);

            void ApplyExpanded()
            {
                detail.IsVisible = _expanded;
                compactApply.IsVisible = !_expanded;
                compactCancel.IsVisible = !_expanded;
                expand.Content = _expanded ? "\u25b2" : "\u25bc";
                ToolTip.SetTip(expand, _expanded ? "Collapse" : "Expand");
            }
            ApplyExpanded();
            expand.Click += (_, _) =>
            {
                _expanded = !_expanded;
                ApplyExpanded();
                Resized?.Invoke();
            };

            var stack = new StackPanel { Spacing = 0 };
            stack.Children.Add(header);
            stack.Children.Add(detail);
            // A darkened shade of the ROI's yellow, which stays visible on a light theme.
            Root = CropPanelHost.MakeFrame(stack, Color.FromArgb(180, 0xD4, 0xB0, 0x00));
        }

        private static Button MakeHeaderButton(string content, double fontSize, Thickness padding) => new()
        {
            Content = content,
            FontSize = fontSize,
            Padding = padding,
            MinWidth = 0,
            MinHeight = 0,
            Height = 20,
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        private static Button MakeActionButton(string content) => new()
        {
            Content = content,
            FontSize = FontSize,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 58,
        };

        public bool ReplaceData => _replaceDataChk.IsChecked == true;

        public bool ThisFrameOnly => _thisFrameOnlyChk.IsChecked == true;

        /// <summary>
        /// Offers the modes that are available: Substack and 3D need the orthogonal views, whose depth
        /// axis is <paramref name="axisName"/>.
        /// </summary>
        public void SetModes(bool hasOrtho, string axisName, CropMode selected)
        {
            if (_modeCombo == null) return;
            _refreshingModes = true;
            try
            {
                _modeCombo.IsVisible = hasOrtho;
                _hintIcon!.IsVisible = !hasOrtho;
                ToolTip.SetTip(_hintIcon, hasOrtho ? null : "Open orthogonal view to enable Substack / 3D crop");

                _modeCombo.Items.Clear();
                AddMode(CropMode.XY, "XY", axisName);
                if (hasOrtho)
                {
                    AddMode(CropMode.Substack, axisName, axisName);
                    AddMode(CropMode.Volume, "3D", axisName);
                }
            }
            finally
            {
                _refreshingModes = false;
            }
        }

        private void AddMode(CropMode mode, string label, string axisName)
        {
            var item = new ComboBoxItem { Content = label, Tag = mode };
            ToolTip.SetTip(item, Describe(mode, axisName));
            _modeCombo!.Items.Add(item);
        }

        /// <summary>Selects <paramref name="mode"/> and updates what depends on it, without raising <see cref="ModeSelected"/>.</summary>
        public void ShowMode(CropMode mode, string axisName)
        {
            ToolTip.SetTip(_sizeButton, mode == CropMode.Substack
                ? $"Set the {axisName} range"
                : "Set the ROI size (same as double-clicking the ROI)");
            if (_modeCombo == null) return;

            _refreshingModes = true;
            try
            {
                foreach (var item in _modeCombo.Items)
                    if (item is ComboBoxItem { Tag: CropMode m } && m == mode)
                        _modeCombo.SelectedItem = item;
                ToolTip.SetTip(_modeCombo, Describe(mode, axisName));
            }
            finally
            {
                _refreshingModes = false;
            }
        }

        private static string Describe(CropMode mode, string axisName) => mode switch
        {
            CropMode.Substack => $"Substack along {axisName} axis (full XY retained)",
            CropMode.Volume => $"Crop XY region and {axisName} range simultaneously",
            _ => "Crop XY region (all frames retained)",
        };

        /// <summary>Shows or hides the rows that depend on the mode.</summary>
        public void ShowRowsFor(CropMode mode, bool hasOrtho)
        {
            _thisFrameOnlyChk.IsEnabled = mode == CropMode.XY;
            if (mode != CropMode.XY) _thisFrameOnlyChk.IsChecked = false;
            _infoText.IsVisible = mode != CropMode.Substack;
            _zInfoText.IsVisible = mode != CropMode.XY && hasOrtho;
        }

        public void SetInfo(string text)
        {
            _infoText.Text = text;
            ToolTip.SetTip(_infoText, text);
        }

        public bool IsZInfoVisible => _zInfoText.IsVisible;

        public void SetZInfo(string text) => _zInfoText.Text = text;
    }
}
