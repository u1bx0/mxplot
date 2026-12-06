using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MxPlot.Core;
using MxPlot.UI.Avalonia.Commands;
using MxPlot.UI.Avalonia.Formula;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>
    /// Asks for the formula of the Calculator command: new values computed from the window's own data
    /// (<c>m1</c>), the pixel coordinates and the position along the data's axes. Returns the formula and
    /// the dialog's checkboxes on OK, or <c>null</c> on cancel.
    /// </summary>
    /// <remarks>
    /// Below the formula the dialog names only what depends on the window: how its data is read and which
    /// variables it has. Operators and functions are in the guide the "?" button opens at the right. The
    /// Ctrl+Up and Ctrl+Down keys offer the formulas applied before (<see cref="FormulaHistory.Calculator"/>).
    /// </remarks>
    internal sealed class CalculatorDialog : ProcessingDialogBase
    {
        internal sealed record CalculatorParameters(string Formula);

        /// <summary>The formula the dialog starts on when none was applied before: the data unchanged.</summary>
        internal const string DefaultFormula = "m1";

        /// <summary>The references a Calculator formula can read: the window's own data.</summary>
        internal static IReadOnlyList<string> References { get; } = ["m1"];

        private const double BaseWidth = 440;

        /// <summary>The least height the guide gets, so that it stays usable beside a short dialog.</summary>
        private const double MinGuideHeight = 240;

        /// <param name="isMultiFrame">Whether "This frame only" is a real choice for the data.</param>
        /// <param name="isReplaceBlocked">
        /// Whether "Replace data" is disabled: the window is updated from a source window, so its content
        /// would be overwritten again, or its host does not allow the data to be replaced.
        /// </param>
        /// <param name="src">Source data, used only to decide whether to show the materialization warning.</param>
        /// <param name="axes">The axes of the data the formula is written for; each gives the formula two variables.</param>
        /// <param name="formula">The formula the dialog starts on.</param>
        /// <param name="sourceIsComplex">
        /// Whether the data is complex, so that <c>m1</c> is a complex value and the dialog says what type the result has.
        /// </param>
        internal static Task<DialogAnswer<CalculatorParameters>?> ShowAsync(
            Window owner, bool isMultiFrame, bool isReplaceBlocked, IMatrixData? src, IReadOnlyList<Axis> axes,
            string formula = DefaultFormula, bool sourceIsComplex = false)
            => new CalculatorDialog(isMultiFrame, isReplaceBlocked, src, axes, formula, sourceIsComplex, onUpdate: null)
                .ShowDialog<DialogAnswer<CalculatorParameters>?>(owner);

        /// <summary>
        /// Changes the formula of an existing result in a modal dialog that asks for the formula only. Each
        /// click on Update passes the formula to <paramref name="onUpdate"/> and leaves the dialog open, so
        /// that the result can be watched while the formula is adjusted; the task completes on Close.
        /// </summary>
        /// <param name="axes">The axes of the data the formula is written for; each gives the formula two variables.</param>
        /// <param name="formula">The formula the dialog starts on.</param>
        /// <param name="sourceIsComplex">Whether the data is complex, so that <c>m1</c> is a complex value.</param>
        /// <param name="onUpdate">Called with the formula, already checked, each time Update is clicked.</param>
        internal static Task EditAsync(
            Window owner, IReadOnlyList<Axis> axes, string formula, bool sourceIsComplex, Action<CalculatorParameters> onUpdate)
            => new CalculatorDialog(false, false, null, axes, formula, sourceIsComplex, onUpdate)
                .ShowDialog<DialogAnswer<CalculatorParameters>?>(owner);

        private CalculatorDialog(bool isMultiFrame, bool isReplaceBlocked, IMatrixData? src, IReadOnlyList<Axis> axes,
            string formula, bool sourceIsComplex, Action<CalculatorParameters>? onUpdate)
            : base(onUpdate != null ? "Edit Formula" : "Calculator", width: BaseWidth, isReplaceBlocked: isReplaceBlocked, canResize: true,
                   src: onUpdate != null ? null : src,
                   thisFrameOnlyDefault: onUpdate == null && isMultiFrame ? false : (bool?)null,
                   showReplaceData: onUpdate == null, showLiveUpdate: onUpdate == null)
        {
            var variables = FormulaEvaluator.VariableNames(axes);
            IReadOnlyList<IReadOnlyList<string>> referenceAxes = [axes.Select(a => a.Name).ToArray()];
            IReadOnlyList<bool> complexReferences = [sourceIsComplex];
            var input = new FormulaInput(formula,
                text => CompiledFormula.Check(text, variables, References, referenceAxes, complexReferences),
                history: FormulaHistory.Calculator);

            var guide = new FormulaGuide();
            guide.View.Margin = new Thickness(0, 14, 16, 14);
            // The dialog takes its height from its content, and the guide's text is long: left alone it
            // would be measured in full and stretch the dialog beyond the screen. The guide is therefore
            // given the height the rest of the dialog has, and scrolls inside it.
            Control? main = null;
            var guideBtn = guide.CreateToggleButton(shown =>
            {
                if (shown && main != null) guide.View.Height = Math.Max(MinGuideHeight, main.Bounds.Height);
                // Added to the width the user may have chosen, rather than setting a fixed one.
                double delta = shown ? FormulaGuide.PanelWidth : -FormulaGuide.PanelWidth;
                MinWidth += delta;
                Width += delta;
            });
            // Widening is what resizing is for here: a long formula wraps less.
            MinWidth = 320;

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(new TextBlock
            {
                Text = "Result =",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            Grid.SetColumn(guideBtn, 1);
            header.Children.Add(guideBtn);

            string hint = "ix iy : pixel index    x y : physical coordinates    r = sqrt(x*x + y*y)";
            if (axes.Count > 0)
            {
                // The variables come in pairs after the pixel variables: index, then coordinate.
                int first = FormulaEvaluator.PixelVariables.Count;
                hint += "\n" + string.Join("    ", axes.Select((a, i) =>
                    $"{variables[first + 2 * i]} {variables[first + 1 + 2 * i]} : {a.Name} index, value"));
            }
            hint += "\nm1 (m1[ix, iy] or m1(x, y)) : this data";
            if (sourceIsComplex)
                hint += "\nm1 is complex: real(m1)  imag(m1)  abs(m1)  arg(m1)    i : imaginary unit";

            // The type of the result follows from the formula; it is said only when it is not simply real.
            var resultType = new TextBlock { FontSize = 10.5, FontWeight = FontWeight.SemiBold, Opacity = 0.85 };
            void ShowResultType()
            {
                var error = CompiledFormula.TypeOf(input.Text, variables, References, out var type, referenceAxes, complexReferences);
                bool complex = type == FormulaType.Complex;
                resultType.IsVisible = error == null && (sourceIsComplex || complex);
                resultType.Text = complex ? "Result type: Complex" : "Result type: Real";
            }
            input.Changed += ShowResultType;
            ShowResultType();

            var content = new StackPanel { Spacing = 3 };
            content.Children.Add(header);
            content.Children.Add(input.View);
            content.Children.Add(input.ErrorText);
            content.Children.Add(resultType);
            content.Children.Add(new TextBlock
            {
                FontSize = 10.5,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                Text = hint,
            });
            var frameOptions = BuildFrameOptions();
            if (frameOptions != null) content.Children.Add(frameOptions);

            void Commit()
            {
                if (!input.Validate()) return;
                var parameters = new CalculatorParameters(input.Text.Trim());
                if (onUpdate != null) onUpdate(parameters);
                else Close(Answer(parameters));
            }

            // Enter in the box commits as the button does; with the history list open it takes the selected formula.
            input.Submitted += Commit;
            FinalizeContent(content, onOk: Commit,
                okLabel: onUpdate != null ? "Update" : "Apply", cancelLabel: onUpdate != null ? "Close" : "Cancel");

            // The guide sits to the right of everything the base class laid out.
            main = Content as Control;
            if (main != null)
            {
                Content = null;
                var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                layout.Children.Add(main);
                guide.View.VerticalAlignment = VerticalAlignment.Top;
                // The guide is as tall as the rest of the dialog, so its bottom edge stays level with the buttons.
                main.SizeChanged += (_, e) =>
                {
                    if (guide.View.IsVisible) guide.View.Height = Math.Max(MinGuideHeight, e.NewSize.Height);
                };
                Grid.SetColumn(guide.View, 1);
                layout.Children.Add(guide.View);
                Content = layout;
            }

            Opened += (_, _) =>
            {
                input.Box.Focus();
                input.Box.SelectAll();
            };
        }
    }
}
