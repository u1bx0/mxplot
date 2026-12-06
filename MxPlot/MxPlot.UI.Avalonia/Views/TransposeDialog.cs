using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MxPlot.Core;
using MxPlot.UI.Avalonia.Commands;
using MxPlot.UI.Avalonia.Helpers;
using System.Threading.Tasks;

namespace MxPlot.UI.Avalonia.Views
{
    /// <summary>
    /// Modal dialog for confirming a Transpose (swap X/Y) operation.
    /// Returns the dialog's checkboxes on OK, or <c>null</c> on cancel.
    /// </summary>
    internal sealed class TransposeDialog : ProcessingDialogBase
    {
        /// <param name="isMultiFrame">Whether the source data has more than one frame.</param>
        /// <param name="isReplaceBlocked">
        /// Whether "Replace data" is disabled: the window is updated from a source window, so its content
        /// would be overwritten again, or its host does not allow the data to be replaced.
        /// </param>
        /// <param name="src">Source data, used only to decide whether to show the materialization warning.</param>
        internal static Task<RunChoices?> ShowAsync(
            Window owner, bool isMultiFrame, bool isReplaceBlocked = false, IMatrixData? src = null)
        {
            var dlg = new TransposeDialog(isMultiFrame, isReplaceBlocked, src);
            return dlg.ShowDialog<RunChoices?>(owner);
        }

        private TransposeDialog(bool isMultiFrame, bool isReplaceBlocked, IMatrixData? src)
            : base("Transpose", width: 260, isReplaceBlocked: isReplaceBlocked, src: src,
                   thisFrameOnlyDefault: isMultiFrame ? false : (bool?)null, showLiveUpdate: true)
        {
            var mainContent = new StackPanel { Spacing = 4 };
            mainContent.Children.Add(new TextBlock
            {
                Text = "Swaps X and Y about the origin [0,0] (the bottom-left corner).",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            });
            var frameOptions = BuildFrameOptions();
            if (frameOptions != null)
                mainContent.Children.Add(frameOptions);

            FinalizeContent(mainContent, onOk: () => Close(ReadChoices()), okLabel: "Apply");
        }
    }
}
