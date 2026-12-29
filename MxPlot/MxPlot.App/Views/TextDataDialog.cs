using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using MxPlot.Core.IO.Formats;
using MxPlot.UI.Avalonia.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MxPlot.App.Views
{
    /// <summary>
    /// Modal dialog for a file of unknown type whose content is a table of numbers in text form.
    /// Shows the first lines with the header dimmed; the separator and the header size can be corrected.
    /// </summary>
    internal class TextDataDialog : Window
    {
        private const int PreviewLines = 12;
        private const int PreviewHeaderLines = 5; // header lines kept in view above the first data row
        private const int PreviewChars = 88;

        private static readonly (string Separator, string Name)[] Separators =
            [(",", "Comma"), ("\t", "Tab"), (";", "Semicolon"), (" ", "Space")];

        private readonly IReadOnlyList<string> _lines;
        private readonly ComboBox _separatorBox;
        private readonly NumericUpDown _headerBox;
        private readonly TextBlock _preview;
        private readonly TextBlock _columnsLabel;
        private readonly Button _openBtn;
        private CsvLayout _layout;
        private bool _updating;

        private TextDataDialog(string fileName, IReadOnlyList<string> lines, CsvLayout detected)
        {
            _lines = lines;
            _layout = detected;

            Title = "Open as Text Data";
            CanResize = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var nameLabel = new TextBlock
            {
                Text = fileName,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 560,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var infoLabel = new TextBlock
            {
                Text = "This file type is not registered, but the content looks like a table of numbers. Open it as text data?",
                FontSize = 11,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 560,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            _preview = new TextBlock
            {
                FontFamily = new FontFamily("Consolas, Menlo, DejaVu Sans Mono, monospace"),
                FontSize = 11,
                TextWrapping = TextWrapping.NoWrap
            };
            var previewFrame = new Border
            {
                BorderBrush = new SolidColorBrush(Colors.Gray, 0.5),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(8, 6),
                Width = 560,
                Height = 172,
                ClipToBounds = true,
                Child = _preview
            };

            _separatorBox = new ComboBox
            {
                ItemsSource = Separators.Select(s => s.Name).ToList(),
                SelectedIndex = Array.FindIndex(Separators, s => s.Separator == detected.Separator),
                FontSize = 11,
                Width = 90,
                Height = 20,
                MinHeight = 0,
                Padding = new Thickness(4, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _separatorBox.Classes.Add("compact");
            _headerBox = ControlFactory.MakeNumericUpDown(
                detected.HeaderLines, 0, Math.Max(0, lines.Count - 1), 1, width: 60);
            _headerBox.FormatString = "0";
            _columnsLabel = MakeLabel("");

            _openBtn = MakeButton("Open");
            _openBtn.IsDefault = true;
            var cancelBtn = MakeButton("Cancel");
            cancelBtn.IsCancel = true;

            _separatorBox.SelectionChanged += (_, _) => OnSeparatorChanged();
            _headerBox.ValueChanged += (_, _) => OnHeaderLinesChanged();
            _openBtn.Click += (_, _) => Close(_layout);
            cancelBtn.Click += (_, _) => Close();

            Content = new StackPanel
            {
                Margin = new Thickness(16, 14),
                Spacing = 8,
                Children =
                {
                    nameLabel,
                    infoLabel,
                    previewFrame,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            MakeLabel("Separator:"), _separatorBox,
                            MakeLabel("Header lines:"), _headerBox,
                            _columnsLabel
                        }
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Margin = new Thickness(0, 4, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Children = { _openBtn, cancelBtn }
                    }
                }
            };
            UpdatePreview();
        }

        private void OnSeparatorChanged()
        {
            if (_separatorBox.SelectedIndex < 0) return;
            var separator = Separators[_separatorBox.SelectedIndex].Separator;
            _layout = CsvLayout.Detect(_lines, separator)
                ?? CsvLayout.FromHeaderLines(_lines, separator, _layout.HeaderLines);
            _updating = true;
            _headerBox.Value = _layout.HeaderLines;
            _updating = false;
            UpdatePreview();
        }

        private void OnHeaderLinesChanged()
        {
            // Value is null while the text box is empty.
            if (_updating || _headerBox.Value is not { } value) return;
            _layout = CsvLayout.FromHeaderLines(_lines, _layout.Separator, (int)value);
            UpdatePreview();
        }

        private void UpdatePreview()
        {
            _columnsLabel.Text = _layout.ColumnCount == 1 ? "1 column" : $"{_layout.ColumnCount} columns";
            _openBtn.IsEnabled = _layout.ColumnCount > 0;

            var inlines = new InlineCollection();
            int first = Math.Max(0, _layout.HeaderLines - PreviewHeaderLines);
            int last = Math.Min(_lines.Count, first + PreviewLines);
            var headerBrush = new SolidColorBrush(Colors.Gray, 0.8);
            for (int i = first; i < last; i++)
            {
                var line = _lines[i].Length > PreviewChars * 2 ? _lines[i][..(PreviewChars * 2)] : _lines[i];
                line = line.Replace("\t", "    ");
                if (line.Length > PreviewChars)
                    line = line[..PreviewChars] + "…";
                var run = new Run($"{i + 1,4}  {line}");
                if (i < _layout.HeaderLines)
                    run.Foreground = headerBrush;
                if (i > first)
                    inlines.Add(new LineBreak());
                inlines.Add(run);
            }
            _preview.Inlines = inlines;
        }

        private static TextBlock MakeLabel(string text) => new()
        {
            Text = text,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };

        private static Button MakeButton(string text) => new()
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(8, 0),
            Height = 24,
            MinHeight = 0,
            Width = 80,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };

        /// <summary>
        /// Shows the dialog as a modal child of <paramref name="owner"/>. Returns the layout to read the
        /// file with, or <c>null</c> if cancelled.
        /// </summary>
        public static async Task<CsvLayout?> ShowAsync(
            Window owner, string fileName, IReadOnlyList<string> lines, CsvLayout detected)
        {
            var dlg = new TextDataDialog(fileName, lines, detected);
            return await dlg.ShowDialog<CsvLayout?>(owner);
        }
    }
}
