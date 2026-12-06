using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using MxPlot.UI.Avalonia.Formula;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>
    /// A formula text box that checks its text on every edit: an invalid formula tints the box and shows
    /// the error in <see cref="ErrorText"/>, which the owner places where it fits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The text may have several lines (a formula's definitions are written one to a line). Enter raises
    /// <see cref="Submitted"/> and Shift+Enter breaks the line; without a subscriber Enter breaks the line too.
    /// The box scrolls vertically. Its height can be changed with the grip under it (<see cref="HeightChanged"/>), or, when
    /// it was made not resizable, it takes the height of the row its owner puts it in.
    /// </para>
    /// <para>
    /// With a <see cref="FormulaHistory"/>, Ctrl+Down opens the list on the newest formula and Ctrl+Up on the
    /// oldest, so that Up and Down keep moving the caret. In the open list Up and Down move the selection,
    /// wrapping at the ends, Enter takes the selected formula and Escape closes the list. The list offers
    /// only the formulas that are valid here, each on one line.
    /// </para>
    /// </remarks>
    internal sealed class FormulaInput
    {
        private const double GripHeight = 7;
        private const double MaxBoxHeight = 360;

        private static readonly string[] BackgroundKeys =
            ["TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused"];

        private static readonly FontFamily Monospace = new("Cascadia Code, Consolas, monospace");

        private Func<string, FormulaException?> _check;
        private readonly FormulaHistory? _history;
        private readonly Border _border;
        private readonly Popup? _popup;
        private readonly ListBox? _list;
        private bool _takingFromHistory;
        private readonly double _baseHeight;
        private Border? _grip;
        private bool _dragging;
        private double _dragStartY;
        private double _dragStartHeight;

        /// <summary>
        /// Raised after the height of the box changed, with the change in device-independent pixels, so that a
        /// host that has a fixed size can make room.
        /// </summary>
        public event Action<double>? HeightChanged;

        /// <summary>The text box, inside its border.</summary>
        public Control View => _border;

        /// <summary>The text box itself.</summary>
        public TextBox Box { get; }

        /// <summary>The line that shows the current error; hidden while the formula is valid.</summary>
        public TextBlock ErrorText { get; }

        /// <summary>Raised after the text changed and was checked.</summary>
        public event Action? Changed;

        /// <summary>
        /// Raised when Enter is pressed in the box while the history list is closed; with the list open,
        /// Enter takes the selected formula instead. Nothing happens on Enter when no one subscribes.
        /// </summary>
        public event Action? Submitted;

        /// <param name="text">The initial formula.</param>
        /// <param name="check">Returns the error of a formula text, or <see langword="null"/> when it is valid.</param>
        /// <param name="height">The least height of the box; the text wraps inside it and scrolls when it is longer.</param>
        /// <param name="history">The formulas offered by the Ctrl+Up and Ctrl+Down keys, or <see langword="null"/> for none.</param>
        /// <param name="resizable">
        /// <see langword="true"/> for a box of its own height, which a grip under it changes. <see langword="false"/> for a
        /// box that fills the space its owner gives it, at least <paramref name="height"/> tall, with no grip.
        /// </param>
        public FormulaInput(string text, Func<string, FormulaException?> check, double height = 52,
            FormulaHistory? history = null, bool resizable = true)
        {
            _check = check;
            _history = history;
            Box = new TextBox
            {
                Text = text,
                FontFamily = Monospace,
                FontSize = 12,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(Box, ScrollBarVisibility.Auto);

            var layout = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                RowDefinitions = new RowDefinitions("*,Auto"),
            };
            layout.Children.Add(Box);

            _border = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(100, 160, 160, 160)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Child = layout,
            };

            if (resizable)
            {
                // The grip is under the box; the box keeps the height that was asked for.
                _baseHeight = height + GripHeight;
                _border.Height = _baseHeight;
                _grip = new Border
                {
                    Height = GripHeight,
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
                    Child = new Border
                    {
                        Width = 28,
                        Height = 2,
                        CornerRadius = new CornerRadius(1),
                        Background = new SolidColorBrush(Color.FromArgb(110, 160, 160, 160)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                ToolTip.SetTip(_grip, "Drag to change the height; double-click to reset");
                _grip.PointerPressed += OnGripPressed;
                _grip.PointerMoved += OnGripMoved;
                _grip.PointerReleased += OnGripReleased;
                Grid.SetRow(_grip, 1);
                Grid.SetColumnSpan(_grip, 2);
                layout.Children.Add(_grip);
            }
            else
            {
                _baseHeight = height;
                _border.MinHeight = height;
            }

            if (history != null)
            {
                var historyBtn = new Button
                {
                    Content = "▾",
                    FontSize = 11,
                    Width = 20,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    Focusable = false,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Background = Brushes.Transparent,
                };
                ToolTip.SetTip(historyBtn, "Recent formulas (Ctrl+Up / Ctrl+Down)");
                historyBtn.Click += (_, _) =>
                {
                    if (_popup!.IsOpen) CloseHistory();
                    else OpenHistory(fromOldest: false);
                    Box.Focus();
                };
                Grid.SetColumn(historyBtn, 1);
                layout.Children.Add(historyBtn);

                _list = new ListBox
                {
                    MaxHeight = 190,
                    FontFamily = Monospace,
                    FontSize = 11.5,
                    // A formula of several lines is shown on one; the item keeps its text as it is.
                    ItemTemplate = new FuncDataTemplate<string>(
                        (formula, _) => new TextBlock { Text = OneLine(formula), TextTrimming = TextTrimming.CharacterEllipsis }),
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
                _list.Styles.Add(new Style(s => s.OfType<ListBoxItem>())
                {
                    Setters =
                    {
                        new Setter(TemplatedControl.PaddingProperty, new Thickness(6, 2)),
                        new Setter(Layoutable.MinHeightProperty, 0.0),
                    },
                });
                _list.Tapped += (_, _) => TakeSelected();

                _popup = new Popup
                {
                    PlacementTarget = _border,
                    Placement = PlacementMode.Bottom,
                    IsLightDismissEnabled = true,
                    Child = new Border
                    {
                        BorderBrush = new SolidColorBrush(Color.FromArgb(160, 130, 130, 130)),
                        BorderThickness = new Thickness(1),
                        Child = _list,
                    },
                };
                layout.Children.Add(_popup);

            }

            // Tunnel: the text box would otherwise take Enter for a line break first.
            Box.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);

            ErrorText = new TextBlock
            {
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(200, 50, 50)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsVisible = false,
            };
            Box.TextChanged += (_, _) =>
            {
                // Typing takes over from the list.
                if (!_takingFromHistory) CloseHistory();
                Validate();
                Changed?.Invoke();
            };
            Validate();
        }

        /// <summary>The formula text.</summary>
        public string Text
        {
            get => Box.Text ?? "";
            set
            {
                Box.Text = value;
                Validate();
            }
        }

        /// <summary>The error of the current text, or <see langword="null"/> when it is valid.</summary>
        public FormulaException? Error { get; private set; }

        /// <summary>Replaces the check (the names a formula may use changed) and checks the text again.</summary>
        public void SetCheck(Func<string, FormulaException?> check)
        {
            _check = check;
            Validate();
        }

        /// <summary>Checks the text and shows or clears the error. Returns whether the formula is valid.</summary>
        public bool Validate()
        {
            Error = _check(Text);
            ErrorText.Text = Error?.Message;
            ErrorText.IsVisible = Error != null;
            ToolTip.SetTip(ErrorText, Error?.Message);

            foreach (var key in BackgroundKeys)
            {
                if (Error != null) Box.Resources[key] = new SolidColorBrush(Color.FromArgb(70, 255, 80, 80));
                else Box.Resources.Remove(key);
            }
            return Error == null;
        }

        // ── History ───────────────────────────────────────────────────────────

        /// <summary>The formulas of the history that are valid here, newest first.</summary>
        internal IReadOnlyList<string> HistoryChoices()
            => _history == null ? [] : _history.Items.Where(f => _check(f) == null).ToArray();

        /// <summary>Whether the history list is showing.</summary>
        internal bool IsHistoryOpen => _popup?.IsOpen == true;

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            // Shift+Enter is left to the box, which breaks the line.
            if (e.Key == Key.Enter && !IsHistoryOpen && Submitted != null && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                Submitted();
                e.Handled = true;
                return;
            }

            if (_popup == null || _list == null) return;

            if (_popup.IsOpen)
            {
                switch (e.Key)
                {
                    case Key.Down: MoveSelection(+1); break;
                    case Key.Up: MoveSelection(-1); break;
                    case Key.Enter: TakeSelected(); break;
                    case Key.Escape: CloseHistory(); break;
                    default: return;
                }
                e.Handled = true;
            }
            else if ((e.Key is Key.Down or Key.Up) && e.KeyModifiers == KeyModifiers.Control)
            {
                OpenHistory(fromOldest: e.Key == Key.Up);
                e.Handled = true;
            }
        }

        /// <summary>The text of a formula on one line: each line break and the indentation after it become one space.</summary>
        internal static string OneLine(string formula)
            => Regex.Replace(formula.Trim(), @"\s*[\r\n]+\s*", " ");

        // ── Height ────────────────────────────────────────────────────────────

        /// <summary>
        /// The height of the text area. With a grip, changing it is limited to the least height given at construction
        /// and a largest height, and raises <see cref="HeightChanged"/>; a box that fills its owner's space cannot be set.
        /// </summary>
        public double BoxHeight
        {
            get => _grip == null ? _border.Bounds.Height : _border.Height - GripHeight;
            set => SetTotalHeight(value + GripHeight);
        }

        /// <summary>Returns the box to the height given at construction.</summary>
        public void ResetHeight() => SetTotalHeight(_baseHeight);

        private void SetTotalHeight(double total)
        {
            if (_grip == null) return;
            total = Math.Clamp(total, _baseHeight, Math.Max(_baseHeight, MaxBoxHeight + GripHeight));
            double change = total - _border.Height;
            if (change == 0) return;
            _border.Height = total;
            HeightChanged?.Invoke(change);
        }

        private void OnGripPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(_grip).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2)
            {
                ResetHeight();
                e.Handled = true;
                return;
            }
            var top = TopLevel.GetTopLevel(_grip);
            if (top == null) return;

            // The position is measured in the window, which a host may resize meanwhile; the height is set from
            // where the drag began, not from the last step.
            _dragStartY = e.GetPosition(top).Y;
            _dragStartHeight = _border.Height;
            _dragging = true;
            e.Pointer.Capture(_grip);
            e.Handled = true;
        }

        private void OnGripMoved(object? sender, PointerEventArgs e)
        {
            if (!_dragging) return;
            var top = TopLevel.GetTopLevel(_grip);
            if (top == null) return;
            SetTotalHeight(_dragStartHeight + e.GetPosition(top).Y - _dragStartY);
        }

        private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            e.Pointer.Capture(null);
        }

        /// <summary>Shows the list with the newest formula selected, or the oldest. Does nothing when there is no formula to offer.</summary>
        internal void OpenHistory(bool fromOldest)
        {
            if (_popup == null || _list == null) return;
            var choices = HistoryChoices();
            if (choices.Count == 0) return;

            _list.ItemsSource = choices;
            _list.SelectedIndex = fromOldest ? choices.Count - 1 : 0;
            _list.Width = Math.Max(160, _border.Bounds.Width);
            _popup.IsOpen = true;
            _list.ScrollIntoView(_list.SelectedIndex);
        }

        private void MoveSelection(int step)
        {
            int count = _list!.ItemCount;
            if (count == 0) return;
            // Wraps at both ends.
            _list.SelectedIndex = ((_list.SelectedIndex + step) % count + count) % count;
            _list.ScrollIntoView(_list.SelectedIndex);
        }

        /// <summary>Puts the selected formula into the box and closes the list.</summary>
        internal void TakeSelected()
        {
            if (_list?.SelectedItem is not string formula) return;

            _takingFromHistory = true;
            try { Text = formula; }
            finally { _takingFromHistory = false; }
            CloseHistory();
            Box.CaretIndex = formula.Length;
            Box.Focus();
        }

        private void CloseHistory()
        {
            if (_popup != null) _popup.IsOpen = false;
        }
    }
}
