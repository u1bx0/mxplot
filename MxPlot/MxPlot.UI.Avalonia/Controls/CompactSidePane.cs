using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using System;

namespace MxPlot.UI.Avalonia.Controls
{
    /// <summary>
    /// A panel at the left of a window that is a column of icons while it is closed and shows its content while it is
    /// open. The width of the open panel can be changed by dragging its right edge.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The control provides the menu button at the top of the panel and the frame; the owner fills
    /// <see cref="PaneContent"/> and decides what is visible while the panel is closed or open, usually by handling
    /// <see cref="IsOpenChanged"/>. The panel lies inside the window rather than over it.
    /// </para>
    /// <para>
    /// Opening the panel widens the window by the width it takes, and closing it narrows the window again, so that the
    /// main content keeps its size. A maximized window keeps its size.
    /// </para>
    /// </remarks>
    public class CompactSidePane : UserControl
    {
        /// <summary>The default width of the closed panel.</summary>
        public const double DefaultRailWidth = 32;

        /// <summary>The default width of the open panel.</summary>
        public const double DefaultOpenWidth = 232;

        private const double ItemHeight = 28;
        private const double ResizeHandleWidth = 4;

        private readonly SplitView _split;
        private readonly Button _menuButton;
        private readonly Border _paneBorder;
        private readonly Border _contentHost = new();
        private readonly Border _resizeHandle;
        private double _openWidth = DefaultOpenWidth;
        private double _railWidth = DefaultRailWidth;
        private bool _resizing;

        /// <summary>Creates a closed panel.</summary>
        public CompactSidePane()
        {
            _menuButton = new Button
            {
                Content = "\u2630",
                Width = DefaultRailWidth,
                Height = ItemHeight,
                MinHeight = 0,
                FontSize = 14,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(_menuButton, "Show / hide the panel");
            _menuButton.Click += (_, _) => IsOpen = !IsOpen;

            _resizeHandle = new Border
            {
                Width = ResizeHandleWidth,
                Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.SizeWestEast),
                IsVisible = false,
            };
            WireResizeHandle();

            var items = new StackPanel { Children = { _menuButton, _contentHost } };
            var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var scroller = new ScrollViewer
            {
                Content = items,
                HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            };
            Grid.SetColumn(_resizeHandle, 1);
            body.Children.Add(scroller);
            body.Children.Add(_resizeHandle);

            _paneBorder = new Border
            {
                Child = body,
                BorderBrush = new SolidColorBrush(Color.FromArgb(70, 128, 128, 128)),
                BorderThickness = new Thickness(0, 0, 1, 0),
            };

            _split = new SplitView
            {
                DisplayMode = SplitViewDisplayMode.CompactInline,
                CompactPaneLength = DefaultRailWidth,
                OpenPaneLength = DefaultOpenWidth,
                PaneBackground = Brushes.Transparent,
                IsPaneOpen = false,
                Pane = _paneBorder,
            };
            Content = _split;
        }

        /// <summary>Raised after the panel was opened or closed.</summary>
        public event EventHandler? IsOpenChanged;

        /// <summary>Raised after the width of the open panel changed.</summary>
        public event EventHandler? OpenWidthChanged;

        /// <summary>What is beside the panel.</summary>
        public Control? Main
        {
            get => _split.Content as Control;
            set => _split.Content = value;
        }

        /// <summary>What is below the menu button, in the panel.</summary>
        public Control? PaneContent
        {
            get => _contentHost.Child;
            set => _contentHost.Child = value;
        }

        /// <summary>The button at the top of the panel that opens and closes it.</summary>
        public Button MenuButton => _menuButton;

        /// <summary>The background of the panel. Transparent by default.</summary>
        public IBrush? PaneBackground
        {
            get => _paneBorder.Background;
            set => _paneBorder.Background = value;
        }

        /// <summary>
        /// Whether the content of the panel can be used. The menu button belongs to the panel and is disabled with it.
        /// </summary>
        public bool IsPaneEnabled
        {
            get => _paneBorder.IsEnabled;
            set => _paneBorder.IsEnabled = value;
        }

        /// <summary>The width of the closed panel, which is the width of its icons.</summary>
        public double RailWidth
        {
            get => _railWidth;
            set
            {
                _railWidth = value;
                _split.CompactPaneLength = value;
                _menuButton.Width = value;
            }
        }

        /// <summary>The width of the open panel. Setting it keeps it between <see cref="MinOpenWidth"/> and the space the main content leaves.</summary>
        public double OpenWidth
        {
            get => _openWidth;
            set
            {
                double limit = Bounds.Width > 0 ? Math.Max(MinOpenWidth, Bounds.Width - MinMainWidth) : double.MaxValue;
                double width = Math.Clamp(value, MinOpenWidth, limit);
                if (width.Equals(_openWidth)) return;
                _openWidth = width;
                _split.OpenPaneLength = width;
                OpenWidthChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>The smallest width of the open panel when it is resized. 150 by default.</summary>
        public double MinOpenWidth { get; set; } = 150;

        /// <summary>The width that is left for the main content when the open panel is resized. 200 by default.</summary>
        public double MinMainWidth { get; set; } = 200;

        /// <summary>
        /// Whether the window is widened and narrowed with the panel. <see langword="true"/> by default.
        /// </summary>
        public bool AdjustsWindow { get; set; } = true;

        /// <summary>Whether the panel is open.</summary>
        public bool IsOpen
        {
            get => _split.IsPaneOpen;
            set
            {
                if (_split.IsPaneOpen == value) return;
                if (AdjustsWindow && TopLevel.GetTopLevel(this) is Window window && window.WindowState == WindowState.Normal)
                {
                    // Width follows the size the user gives the window as well as the size set by code.
                    double current = double.IsNaN(window.Width) ? window.ClientSize.Width : window.Width;
                    double change = _openWidth - _railWidth;
                    window.Width = Math.Max(_openWidth, current + (value ? change : -change));
                }
                _split.IsPaneOpen = value;
                _resizeHandle.IsVisible = value;
                IsOpenChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Creates a button for the closed panel: an icon that does something when it is pressed.
        /// </summary>
        /// <param name="icon">The icon, centered in the button.</param>
        /// <param name="toolTip">What the button does.</param>
        /// <param name="onClick">Called when the button is pressed.</param>
        /// <param name="railWidth">The width of the button, which is the width of the closed panel.</param>
        public static Button MakeRailButton(Control icon, string toolTip, Action onClick,
            double railWidth = DefaultRailWidth)
        {
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            var button = new Button
            {
                Content = icon,
                Width = railWidth,
                Height = ItemHeight,
                MinHeight = 0,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            button.Classes.Add("menuitem");
            ToolTip.SetTip(button, toolTip);
            button.Click += (_, _) => onClick();
            return button;
        }

        /// <inheritdoc/>
        protected override Type StyleKeyOverride => typeof(UserControl);

        private void WireResizeHandle()
        {
            _resizeHandle.PointerPressed += (_, e) =>
            {
                _resizing = true;
                e.Pointer.Capture(_resizeHandle);
                e.Handled = true;
            };
            _resizeHandle.PointerMoved += (_, e) =>
            {
                if (!_resizing) return;
                OpenWidth = e.GetPosition(this).X;
                e.Handled = true;
            };
            _resizeHandle.PointerReleased += (_, e) =>
            {
                _resizing = false;
                e.Pointer.Capture(null);
                e.Handled = true;
            };
        }
    }
}
